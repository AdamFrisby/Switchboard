using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record IsolatedGroupResult(bool Created, int Sessions, int Routes);

/// <summary>Explicit trusted-operator addition. Existing groups only verify; they never repair
/// withdrawn authority. This operation creates no credential and performs no schema migration.</summary>
public sealed partial class QueueStore
{
    public IsolatedGroupResult AddIsolatedGroup(OperatorPolicy group, OperatorPolicy requiredExisting)
    {
        group = SnapshotIsolatedPolicy(group);
        requiredExisting = SnapshotIsolatedPolicy(requiredExisting);
        var groupIds = group.Sessions.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (requiredExisting.Sessions.Any(x => groupIds.Contains(x.Id)))
            throw IsolatedError("isolated_group_overlap");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        // A changed capability must fail before it can reserve new IDs with different hashes.
        foreach (var binding in requiredExisting.Sessions) RequireIsolatedBinding(db, tx, binding);
        foreach (var route in requiredExisting.Routes) RequireIsolatedRoute(db, tx, route);
        var existing = group.Sessions.Count(binding => Scalar<long>(db, tx,
            "SELECT count(*) FROM sessions WHERE id=$id", ("$id", binding.Id)) != 0);
        if (existing != 0 && existing != group.Sessions.Length) throw IsolatedError("isolated_group_partial");
        if (existing != 0)
        {
            foreach (var binding in group.Sessions) RequireIsolatedBinding(db, tx, binding);
            RequireIsolatedRoutes(db, tx, group);
            tx.Commit();
            return new(false, group.Sessions.Length, group.Routes.Length);
        }
        foreach (var binding in group.Sessions) RegisterSessionCore(db, tx, binding);
        foreach (var route in group.Routes)
        {
            Run(db, tx, "INSERT INTO routes(sender,recipient) VALUES($sender,$recipient)",
                ("$sender", route.Sender), ("$recipient", route.Recipient));
            Audit(db, tx, "route.allowed", route.Sender, route.Recipient);
        }
        Audit(db, tx, "operator.isolated_group", "database", $"sessions={group.Sessions.Length}; routes={group.Routes.Length}");
        tx.Commit();
        return new(true, group.Sessions.Length, group.Routes.Length);
    }

    private void RequireIsolatedBinding(SqliteConnection db, SqliteTransaction tx, SessionBinding expected)
    {
        if (Scalar<long>(db, tx, """
            SELECT count(*) FROM sessions WHERE id=$id AND harness=$harness AND project=$project
              AND workspace=$workspace AND token_hash=$hash AND expires_at=$expiry
              AND revoked=0 AND closed=0 AND successor_id IS NULL AND expires_at>$now
            """, ("$id", expected.Id), ("$harness", expected.Harness), ("$project", expected.Project),
            ("$workspace", expected.Workspace), ("$hash", expected.TokenHash.ToUpperInvariant()),
            ("$expiry", expected.ExpiresAt), ("$now", Now)) != 1)
            throw IsolatedError("isolated_group_binding_mismatch");
    }
    private static void RequireIsolatedRoute(SqliteConnection db, SqliteTransaction tx, RouteBinding route)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM routes WHERE sender=$s AND recipient=$r", ("$s", route.Sender), ("$r", route.Recipient)) != 1
            || Scalar<long>(db, tx, "SELECT count(*) FROM managed_routes WHERE sender=$s AND recipient=$r", ("$s", route.Sender), ("$r", route.Recipient)) != 0)
            throw IsolatedError("isolated_group_route_mismatch");
    }
    private static void RequireIsolatedRoutes(SqliteConnection db, SqliteTransaction tx, OperatorPolicy group)
    {
        var ids = group.Sessions.Select((x, i) => (Name: "$g" + i, Value: (object?)x.Id)).ToArray();
        var parameters = string.Join(',', ids.Select(x => x.Name));
        var selection = $"sender IN ({parameters}) OR recipient IN ({parameters})";
        var expected = group.Routes.Select(x => (x.Sender, x.Recipient)).ToHashSet();
        using var command = Command(db, tx, "SELECT sender,recipient FROM routes WHERE " + selection, ids);
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (!expected.Remove((reader.GetString(0), reader.GetString(1)))) throw IsolatedError("isolated_group_route_mismatch");
        if (expected.Count != 0 || Scalar<long>(db, tx, "SELECT count(*) FROM managed_routes WHERE " + selection, ids) != 0)
            throw IsolatedError("isolated_group_route_mismatch");
    }

    private static OperatorPolicy SnapshotIsolatedPolicy(OperatorPolicy policy)
    {
        if (policy is null || policy.Sessions is null || policy.Sessions.Length is < 1 or > 32
            || policy.Routes is null || policy.Routes.Length > 256 || policy.Revoke is { Length: > 0 })
            throw IsolatedError("invalid_isolated_policy");
        var sessions = policy.Sessions.ToArray(); var routes = policy.Routes.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal); var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in sessions)
        {
            if (binding is null) throw IsolatedError("invalid_isolated_policy");
            ValidId(binding.Id, "session ID"); ValidId(binding.Harness, "harness"); ValidId(binding.Project, "project");
            if (!ids.Add(binding.Id) || string.IsNullOrWhiteSpace(binding.Workspace) || binding.Workspace.Length > 4096
                || binding.Workspace.Any(char.IsControl) || binding.TokenHash is null || binding.TokenHash.Length != 64
                || !binding.TokenHash.All(char.IsAsciiHexDigit) || !hashes.Add(binding.TokenHash)
                || binding.ExpiresAt is <= 0 or > 253402300799)
                throw IsolatedError("invalid_isolated_policy");
        }
        var pairs = new HashSet<(string, string)>();
        foreach (var route in routes)
            if (route is null || route.Sender == route.Recipient || !ids.Contains(route.Sender) || !ids.Contains(route.Recipient)
                || !pairs.Add((route.Sender, route.Recipient))) throw IsolatedError("invalid_isolated_policy");
        return new(sessions, routes, []);
    }
    private static SwitchboardException IsolatedError(string code)
        => new(code, "Isolated group requires exact approved policies, active unchanged base bindings and unwithdrawn direct routes");

    internal static OperatorPolicy ReadIsolatedPolicy(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[262145]; var used = 0;
        while (used < bytes.Length) { var count = file.Read(bytes, used, bytes.Length - used); if (count == 0) break; used += count; }
        if (used is < 2 or > 262144) throw IsolatedError("invalid_isolated_policy");
        try
        {
            using var document = JsonDocument.Parse(bytes.AsMemory(0, used), new() { MaxDepth = 6 });
            Unique(document.RootElement);
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
            return SnapshotIsolatedPolicy(document.RootElement.Deserialize<OperatorPolicy>(json)!);
        }
        catch (JsonException) { throw IsolatedError("invalid_isolated_policy"); }
        static void Unique(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in element.EnumerateObject()) { if (!names.Add(item.Name)) throw IsolatedError("invalid_isolated_policy"); Unique(item.Value); }
            }
            else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Unique(item);
        }
    }
}
