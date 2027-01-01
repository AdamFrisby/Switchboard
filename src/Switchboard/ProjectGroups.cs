using Microsoft.Data.Sqlite;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;

namespace Switchboard;

public sealed record ProjectMember(string Name, string Session, string Role, string Harness, string Project, string? FriendlyName);
public sealed partial class QueueStore
{
    internal void InitializeProjectGroups()
    {
        using var db=Open(); using var tx=db.BeginTransaction(deferred:false);
        Run(db,tx,"""
            CREATE TABLE IF NOT EXISTS project_members(
              project_group TEXT NOT NULL,alias TEXT NOT NULL,session_id TEXT NOT NULL REFERENCES sessions(id),
              role TEXT NOT NULL CHECK(role IN ('orchestrator','member')),
              PRIMARY KEY(project_group,alias), UNIQUE(project_group,session_id));
            CREATE TABLE IF NOT EXISTS project_edges(
              project_group TEXT NOT NULL,sender TEXT NOT NULL,recipient TEXT NOT NULL,
              PRIMARY KEY(project_group,sender,recipient));
            CREATE TABLE IF NOT EXISTS project_sends(
              sender TEXT NOT NULL,request_key TEXT NOT NULL,fingerprint TEXT NOT NULL,
              PRIMARY KEY(sender,request_key));
            """);
        tx.Commit();
    }

    internal object MyGroups(string caller)
    {
        using var db=Open(); using var tx=db.BeginTransaction(deferred:true);
        Active(db,tx,caller);
        using var cmd=Command(db,tx,"SELECT project_group,role FROM project_members WHERE session_id=$s ORDER BY project_group",("$s",caller));
        using var reader=cmd.ExecuteReader();
        var result=new List<object>();
        while(reader.Read()) result.Add(new { group=reader.GetString(0),role=reader.GetString(1) });
        return result;
    }

    private List<ProjectMember> Members(SqliteConnection db, SqliteTransaction tx, string caller, string group)
    {
        Active(db,tx,caller);
        using var cmd=Command(db,tx,"""
            SELECT m.alias,m.session_id,m.role,s.harness,s.project,n.name FROM project_members m LEFT JOIN friendly_names n ON n.session_id=m.session_id
            JOIN sessions s ON s.id=m.session_id JOIN sessions c ON c.id=$c AND c.project=s.project
            WHERE m.project_group=$g AND s.revoked=0 AND s.closed=0 AND s.expires_at=$persistent
            ORDER BY m.alias
            """,("$c",caller),("$g",group),("$persistent",OperatorPersistent));
        using var reader=cmd.ExecuteReader();
        var result=new List<ProjectMember>();
        while(reader.Read()) result.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5)));
        if (!result.Any(m=>m.Session==caller)) throw new SwitchboardException("group_denied","No membership");
        return result;
    }

    internal List<ProjectMember> ProjectMembers(string caller,string group)
    {
        using var db=Open(); using var tx=db.BeginTransaction(deferred:true);
        return Members(db,tx,caller,group);
    }

    internal object ProjectSend(string caller,string group,string to,string dedupeKey,string body,int ttl)
    {
        ValidId(dedupeKey,"dedupe key");
        using var db=Open(); using var tx=db.BeginTransaction(deferred:false);
        var targets=Members(db,tx,caller,group).Where(m=>m.Session!=caller && (to=="*" || m.Name==to)).ToList();
        if (targets.Count==0 || targets.Count>32) throw new SwitchboardException("group_denied","Recipient unavailable");
        // Freeze fan-out on first acceptance. A retry can never reach newly added members.
        var key=Hash(dedupeKey);
        var fingerprint=Hash(JsonSerializer.Serialize(new { group,to,body,ttl,targets=targets.Select(m=>new {m.Name,m.Session}) }));
        var old=Scalar<string>(db,tx,"SELECT fingerprint FROM project_sends WHERE sender=$s AND request_key=$k",("$s",caller),("$k",key));
        if (old!=null && old!=fingerprint) throw new SwitchboardException("dedupe_conflict","Send or membership changed");
        if (old==null)
        {
            if (Scalar<long>(db,tx,"SELECT count(*) FROM project_sends")>=_limits.MaxStoredMessages)
                throw new SwitchboardException("backpressure","Group receipt limit reached");
            Run(db,tx,"INSERT INTO project_sends VALUES($s,$k,$f)",("$s",caller),("$k",key),("$f",fingerprint));
        }
        var deliveries=new List<object>();
        foreach(var member in targets)
        {
            // Reserved prefix contains a control character forbidden by public Send's ValidId.
            var dk="\u001f"+Hash(group)+":"+Hash(key+":"+member.Session);
            var receipt=SendCore(db,tx,caller,new SendRequest(member.Session,dk,body,TtlSeconds:ttl),true);
            if (receipt.Duplicate!=(old!=null)) throw new SwitchboardException("dedupe_conflict","Retired receipt");
            deliveries.Add(new { to=member.Name,receipt.MessageId,receipt.Duplicate });
        }
        tx.Commit();
        return new { group,to,deliveries };
    }
}

[McpServerToolType]
public sealed class ProjectGroupTools(QueueStore store, IHttpContextAccessor http, IServiceProvider services)
{
    private string Caller => (string)http.HttpContext!.Items["switchboard.session"]!;
    private static CallToolResult Result(Func<object> work)
    {
        try { return new() { Content=[new TextContentBlock { Text=JsonSerializer.Serialize(work(),JsonSerializerOptions.Web) }] }; }
        catch(SwitchboardException e) { return new() { IsError=true,Content=[new TextContentBlock { Text=JsonSerializer.Serialize(new {code=e.Code}) }] }; }
    }
    [McpServerTool(Name="switchboard_groups",ReadOnly=true)]
    public CallToolResult Groups()=>Result(()=>store.MyGroups(Caller));

    // A trusted runner may publish short-lived availability and public labels.
    // The directory is never used to grant access or choose recipients.
    private sealed record Profile(string? Machine, string[]? Capabilities, string? State, long Until);

    private Dictionary<string, Profile> Profiles()
    {
        var path = services.GetRequiredService<IConfiguration>()["Switchboard:AgentDirectoryFile"];
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return [];
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 262144) return [];
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return JsonSerializer.Deserialize<Dictionary<string, Profile>>(bytes, JsonSerializerOptions.Web) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static bool Label(string? value) => value is {Length: > 0 and <= 64} &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    [McpServerTool(Name="switchboard_members",ReadOnly=true)]
    public async Task<CallToolResult> Members(string group,CancellationToken ct)
    {
        var relay = services.GetService<IWebhookTransport>() as LocalEventsTransport;
        var connected = relay == null ? null : await relay.Connected(ct);
        return Result(() =>
        {
            var members = store.ProjectMembers(Caller, group);
            var profiles = Profiles();
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
            return members.Select(m =>
            {
                var profile = profiles.GetValueOrDefault(m.Session);
                var machine = Label(profile?.Machine) ? profile?.Machine : null;
                var capabilities = profile?.Capabilities?.Where(Label).Distinct().Take(32).ToArray() ?? [];
                var state = profile is { State: "online" or "busy" or "offline" } &&
                    profile.Until > now && profile.Until <= now + 300 ? profile.State : "unknown";
                return new { m.Name, m.Session, m.Role, m.Harness, m.Project, m.FriendlyName,
                    machine, capabilities, state, available = connected?.Contains(m.Session) };
            });
        });
    }

    [McpServerTool(Name="switchboard_group_send")]
    public CallToolResult Send(string group,string to,string dedupe_key,string body,int ttl_seconds=3600)
        =>Result(()=>store.ProjectSend(Caller,group,to,dedupe_key,body,ttl_seconds));
}
