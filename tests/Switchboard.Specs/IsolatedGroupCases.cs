using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class IsolatedGroupCases
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        void Check(bool value, string label) => check(value, "isolated group: " + label);
        void Denied(Action action, string code)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, "rejects " + code); return; } throw new Exception("Expected " + code); }
        var n = 0;
        Fixture Fresh() => new(Path.Combine(root, "isolated-" + n++ + ".db"));
        var f = Fresh();
        var old = f.Snapshot();
        var wrongBase = f.Base with { Sessions = f.Base.Sessions.Select(x => x.Id == "gateway" ? x with { TokenHash = QueueStore.HashToken("wrong-synthetic-capability") } : x).ToArray() };
        Denied(() => f.Q.AddIsolatedGroup(f.Group, wrongBase), "isolated_group_binding_mismatch");
        Check(f.Count("sessions") == 2 && f.Count("routes") == 2 && f.Snapshot() == old, "wrong base capability leaves zero additions and unchanged old rows");
        var created = f.Q.AddIsolatedGroup(f.Group, f.Base);
        Check(created.Created && created.Sessions == 2 && created.Routes == 2 && f.Count("sessions") == 4 && f.Count("routes") == 4,
            "explicit pair and two directions are inserted together into existing registry");
        Check(f.Snapshot() == old && f.Q.ListSessions().All(x => x.ExpiresAt == Fixture.Expiry),
            "original messages callbacks clocks schema and exact far-future deadlines survive additive setup");
        var audit = f.Count("audit"); f.Q = new(f.Path, f.Clock);
        Check(!f.Q.AddIsolatedGroup(f.Group, f.Base).Created && f.Count("audit") == audit,
            "reopen and exact replay are verify-only with no new audit or routes");
        var groupFile = Path.Combine(root, "isolated-group.json"); var baseFile = Path.Combine(root, "isolated-base.json");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(groupFile, JsonSerializer.Serialize(f.Group, json)); File.WriteAllText(baseFile, JsonSerializer.Serialize(f.Base, json));
        var output = new StringWriter(); var error = new StringWriter();
        Check(OperatorCli.Run([f.Path, "add-isolated-group", groupFile, "--require-existing", baseFile], output, error, clock: f.Clock) == 0
            && output.ToString().Contains("\"created\": false", StringComparison.Ordinal)
            && !output.ToString().Contains("tokenHash", StringComparison.Ordinal), "CLI verifies existing group without exposing hashes");
        Check(OperatorCli.Run([f.Path, "add-isolated-group", groupFile], output, error, clock: f.Clock) == 1,
            "CLI requires base policy rather than assuming current capability");
        foreach (var mutation in new[] { "closed", "revoked", "withdrawn", "extra-route", "binding", "partial", "base-route", "base-revoked", "expired" })
        {
            var x = Fresh();
            if (mutation != "partial") x.Q.AddIsolatedGroup(x.Group, x.Base);
            var requested = x.Group;
            switch (mutation)
            {
                case "closed": x.Q.CloseSession("tally-diagnostics"); break;
                case "revoked": x.Q.Revoke("sig-diagnostics"); break;
                case "withdrawn": x.Q.SetRoute("tally-diagnostics", "sig-diagnostics", false); break;
                case "extra-route": x.Q.SetRoute("tally-diagnostics", "gateway", true); break;
                case "binding": requested = requested with { Sessions = requested.Sessions.Select(s => s with { Workspace = "/different" }).ToArray() }; break;
                case "partial": x.Q.RegisterSession(x.Group.Sessions[0]); break;
                case "base-route": x.Q.SetRoute("gateway", "agent", false); break;
                case "base-revoked": x.Q.Revoke("gateway"); break;
                case "expired": x.Sql("UPDATE sessions SET expires_at=1 WHERE id='tally-diagnostics'"); break;
            }
            var before = x.AllState();
            try { x.Q.AddIsolatedGroup(requested, x.Base); throw new Exception("Unexpected repair of " + mutation); }
            catch (SwitchboardException e) when (e.Code.StartsWith("isolated_group_", StringComparison.Ordinal))
            { Check(x.AllState() == before, mutation + " state fails without repairing or reviving any authority"); }
        }
        var rollback = Fresh();
        rollback.Sql("CREATE TRIGGER synthetic_fail_route BEFORE INSERT ON routes WHEN NEW.sender='sig-diagnostics' BEGIN SELECT RAISE(ABORT,'synthetic'); END");
        var beforeRollback = rollback.AllState();
        try { rollback.Q.AddIsolatedGroup(rollback.Group, rollback.Base); throw new Exception("Expected controlled SQL rollback"); }
        catch (SqliteException) { Check(rollback.AllState() == beforeRollback, "second-route failure rolls back both sessions routes and every new audit row"); }
        rollback.Sql("DROP TRIGGER synthetic_fail_route");
        Check(rollback.Q.AddIsolatedGroup(rollback.Group, rollback.Base).Created, "retry after rolled-back addition succeeds once");
        var race = Fresh();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => new QueueStore(race.Path, race.Clock).AddIsolatedGroup(race.Group, race.Base))));
        Check(outcomes.Count(x => x.Created) == 1 && race.Count("sessions") == 4 && race.Count("routes") == 4,
            "concurrent exact operators yield one creator and one read-only replay");
        var limited = Fresh();
        var capacity = new CapacityPolicy(1, 3, 100, 100, 100, 100, 100, 100, 100, 1000, 1000, 4, 64, 8, 4,
            1024 * 1024, 1024 * 1024, 1024 * 1024, 16 * 1024 * 1024, 32 * 1024 * 1024);
        limited.Q.ApplyCapacityPolicy(capacity, 0);
        var beforeCapacity = limited.AllState();
        Denied(() => limited.Q.AddIsolatedGroup(limited.Group, limited.Base), "backpressure");
        Check(limited.AllState() == beforeCapacity && limited.Count("sessions") == 2,
            "current capacity denial rolls back group rows audit and every accounting counter");
        limited.Q.ApplyCapacityPolicy(capacity with { RetainedSessions = 4 }, 1);
        Check(limited.Q.AddIsolatedGroup(limited.Group, limited.Base).Created
            && limited.Q.CapacityStatus().Usage.Single(x => x.Name == "sessions").Used == 4,
            "explicit capacity change permits exactly the already requested group");
        var acceptedCapacity = limited.AllState();
        Check(!limited.Q.AddIsolatedGroup(limited.Group, limited.Base).Created && limited.AllState() == acceptedCapacity,
            "verify-only replay at full session capacity has no accounting or audit growth");
        var backup = limited.Q.CreateBackup(Path.Combine(root, "isolated-snapshot.db"));
        var recoveredPath = Path.Combine(root, "isolated-recovered.db");
        QueueStore.RestoreQuarantined(backup.Path, recoveredPath, backup.Sha256, limited.Clock);
        var recovered = new QueueStore(recoveredPath, limited.Clock);
        Denied(() => recovered.AddIsolatedGroup(limited.Group, limited.Base), "isolated_group_binding_mismatch");
        Check(recovered.ListRoutes().Count == 0 && recovered.ListSessions().All(x => x.Status == "revoked"),
            "quarantined recovery cannot regain old group authority through a matching policy file");
        Check(!recovered.Bootstrap(limited.Base), "additive command leaves the recovered bootstrap fence intact");
        foreach (var malformed in new[]
        {
            JsonSerializer.Serialize(f.Group, json).Replace("\"sessions\":", "\"unexpected\":true,\"sessions\":", StringComparison.Ordinal),
            JsonSerializer.Serialize(f.Group, json).Replace("\"id\":\"tally-diagnostics\"", "\"id\":\"tally-diagnostics\",\"id\":\"tally-diagnostics\"", StringComparison.Ordinal),
            JsonSerializer.Serialize(f.Group with { Revoke = ["gateway"] }, json),
            JsonSerializer.Serialize(f.Group with { Routes = [new("tally-diagnostics", "gateway")] }, json),
            new string(' ', 262145)
        })
        {
            File.WriteAllText(groupFile, malformed); var before = f.AllState(); output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
            Check(OperatorCli.Run([f.Path, "add-isolated-group", groupFile, "--require-existing", baseFile], output, error, clock: f.Clock) == 1
                && f.AllState() == before, "malformed duplicate cross-group revocation or oversized policy rejects before writes");
        }
        File.WriteAllText(groupFile, JsonSerializer.Serialize(f.Group, json));
        var missing = Path.Combine(root, "isolated-missing.db");
        Check(OperatorCli.Run([missing, "add-isolated-group", groupFile, "--require-existing", baseFile], output, error, clock: f.Clock) == 1
            && !File.Exists(missing), "additive command cannot bootstrap a missing database");
    }
    private sealed class Fixture
    {
        internal const long Expiry = 253402300799;
        internal readonly string Path;
        internal readonly FakeClock Clock = new(DateTimeOffset.UtcNow);
        internal QueueStore Q;
        internal readonly OperatorPolicy Base;
        internal readonly OperatorPolicy Group;
        internal Fixture(string path)
        {
            Path = path; Q = new(path, Clock);
            SessionBinding Binding(string id) => new(id, "synthetic", "diagnostics-test", "/synthetic/diagnostics-test", QueueStore.HashToken("synthetic-group-credential-" + id), Expiry);
            Base = new([Binding("gateway"), Binding("agent")], [new("gateway", "agent"), new("agent", "gateway")], []);
            Group = new([Binding("tally-diagnostics"), Binding("sig-diagnostics")], [new("tally-diagnostics", "sig-diagnostics"), new("sig-diagnostics", "tally-diagnostics")], []);
            Q.Bootstrap(Base);
            Q.SaveVerifiedSubscription("agent", "https://synthetic.invalid/retained", "whsec_" + Convert.ToBase64String(new byte[32]),
                Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), new SecretProtector(new byte[32]));
            Q.Send("gateway", new("agent", "prior", "synthetic retained original body", TtlSeconds: 1));
            Clock.Advance(TimeSpan.FromSeconds(2)); // Existing expiry must not be rewritten during setup.
        }
        internal long Count(string table)
        { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT count(*) FROM " + table; return (long)c.ExecuteScalar()!; }
        internal void Sql(string sql)
        { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        internal string Snapshot() => Rows("SELECT * FROM sessions WHERE id IN ('gateway','agent') ORDER BY id")
            + Rows("SELECT * FROM routes WHERE sender IN ('gateway','agent') ORDER BY sender,recipient")
            + string.Concat(new[] { "messages", "subscriptions", "outbox", "policy_control", "worker_profiles", "manager_scopes", "connection_requests" }
                .Select(t => Rows("SELECT * FROM " + t + " ORDER BY rowid")))
            + Rows("SELECT type,name,sql FROM sqlite_schema ORDER BY type,name");
        internal string AllState() => Snapshot() + string.Concat(new[] { "sessions", "routes", "audit", "capacity_control", "capacity_usage" }.Select(t => Rows("SELECT * FROM " + t + " ORDER BY rowid")));
        private string Rows(string sql)
        {
            using var db = Open(); using var c = db.CreateCommand(); c.CommandText = sql; using var r = c.ExecuteReader(); var rows = new List<object?[]>();
            while (r.Read()) { var values = new object[r.FieldCount]; r.GetValues(values); rows.Add(values); }
            return JsonSerializer.Serialize(rows);
        }
        private SqliteConnection Open() { var db = new SqliteConnection("Data Source=" + Path + ";Mode=ReadWrite;Pooling=False"); db.Open(); return db; }
    }
}
