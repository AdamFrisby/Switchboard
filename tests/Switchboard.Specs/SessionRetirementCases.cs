using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class SessionRetirementCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool value, string label) => check(value, "expired session retirement: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var f = new Fixture(root, "basic"); var q = f.Store;
        var gone = f.Register("gone", 60); f.Register("active", 3 * 86400); f.Register("closed", 60); f.Register("revoked", 60);
        q.CloseSession("closed"); q.Revoke("revoked"); f.Clock.Advance(TimeSpan.FromHours(25));
        var before = Hash(f.Path); var auditBefore = f.Scalar("SELECT count(*) FROM audit"); var clockBefore = f.Scalar("SELECT last_seen FROM policy_control");
        var preview = q.RetireExpiredSessions();
        Check(!preview.Applied && preview.RetiredSessions == 0 && preview.Selected.Single().Session.Id == "gone" && Hash(f.Path) == before,
            "preview changes no bytes and selects only expired still-open identity beyond grace");
        Check(f.Scalar("SELECT count(*) FROM audit") == auditBefore && f.Scalar("SELECT last_seen FROM policy_control") == clockBefore,
            "preview writes neither audit nor authority clock state");
        var applied = q.RetireExpiredSessions(apply: true);
        Check(applied.RetiredSessions == 1 && applied.MessagesUnchanged && applied.IdentityTombstonesRetained &&
            q.ListSessions().Single(x => x.Id == "gone").Status == "revoked", "apply makes selected expiry terminal without removing identity");
        Check(q.ListSessions().Single(x => x.Id == "closed").Status == "closed" && q.ListSessions().Single(x => x.Id == "active").Status == "active",
            "normal Close and active identities remain unchanged");
        Check(q.RetireExpiredSessions(apply: true).RetiredSessions == 0, "repeated apply is inert");
        f.Clock.Advance(TimeSpan.FromHours(-25));
        Denied(() => q.Authenticate(Fixture.Token("gone")), "unauthorized", "clock rollback cannot reactivate retired credential");
        q.RegisterSession(gone);
        Denied(() => q.Authenticate(Fixture.Token("gone")), "unauthorized", "exact registration retry cannot undo retirement");
        Denied(() => q.RegisterSession(gone with { Id = "new-id" }), "credential_reused", "retained hash blocks old credential under a new ID");

        var reclaim = new Fixture(root, "reclaim"); reclaim.Register("sender", 60); reclaim.Register("receiver", 60);
        reclaim.Store.SetRoute("sender", "receiver", true); var completed = reclaim.Store.Send("sender", new("receiver", "completed", "synthetic", TtlSeconds: 1));
        var receipt = reclaim.Store.ReadInbox("receiver").Single(); reclaim.Store.Acknowledge("receiver", completed.MessageId, receipt.LeaseReceipt);
        reclaim.Clock.Advance(TimeSpan.FromDays(2));
        Check(reclaim.Store.PruneRetiredConversations(1).Selected.Count == 0, "credential expiry alone does not permit removal of conversation history");
        Check(reclaim.Store.RetireExpiredSessions(apply: true).RetiredSessions == 2 && reclaim.Store.PruneRetiredConversations(1, apply: true).RemovedMessages == 1,
            "explicit safe retirement unblocks bounded conversation capacity reclamation");
        Check(reclaim.Store.ListSessions().Count == 2 && reclaim.Store.ListSessions().All(x => x.Status == "revoked"), "capacity reclamation retains both irreversible identity tombstones");

        var held = new Fixture(root, "recoverable"); held.Register("sender", 3 * 86400); held.Register("receiver", 60);
        held.Store.SetRoute("sender", "receiver", true); var message = held.Store.Send("sender", new("receiver", "recoverable", "synthetic preserved body", TtlSeconds: 7200));
        held.Clock.Advance(TimeSpan.FromMinutes(70));
        var heldResult = held.Store.RetireExpiredSessions(1, apply: true);
        Check(heldResult.RetiredSessions == 0 && heldResult.BlockedByWork == 1, "unexpired recoverable inbox prevents irreversible retirement");
        held.Register("successor", 3 * 86400); held.Store.Handover("receiver", "successor"); held.Store.SetRoute("sender", "successor", true);
        Check(held.Store.ReadInbox("successor").Single().MessageId == message.MessageId, "protected expired predecessor still supports explicit eligible inbox handover");

        var pending = new Fixture(root, "expired-work"); pending.Register("sender", 3 * 86400); pending.Register("receiver", 60);
        pending.Store.SetRoute("sender", "receiver", true); var old = pending.Store.Send("sender", new("receiver", "old", "unchanged body", TtlSeconds: 1));
        pending.Clock.Advance(TimeSpan.FromHours(2));
        Check(pending.Store.RetireExpiredSessions(1).BlockedByWork == 1 && pending.Scalar("SELECT state FROM messages") == "pending",
            "preview never globally expires even already-overdue pending work");
        pending.Store.Overview(); // Existing expiry processing, separately from retirement.
        pending.Register("other", 3 * 86400); pending.Store.SetRoute("sender", "other", true);
        pending.Store.Send("sender", new("other", "unrelated", "unrelated body", TtlSeconds: 1)); pending.Clock.Advance(TimeSpan.FromSeconds(2));
        pending.Sql("CREATE TRIGGER protect_messages BEFORE UPDATE ON messages BEGIN SELECT RAISE(ABORT,'message mutation forbidden'); END");
        Check(pending.Store.RetireExpiredSessions(1, apply: true).RetiredSessions == 1 &&
            pending.Scalar("SELECT state FROM messages WHERE dedupe_key='old'") == "expired" && pending.Scalar("SELECT body FROM messages WHERE dedupe_key='old'") == "unchanged body" &&
            pending.Scalar("SELECT state FROM messages WHERE dedupe_key='unrelated'") == "pending", "apply changes no message, payload or unrelated expiry state");
        pending.Sql("DROP TRIGGER protect_messages");

        var managed = new Fixture(root, "manager-work"); managed.Register("a", 3 * 86400); managed.Register("b", 3 * 86400); managed.Register("manager", 60);
        foreach (var id in new[] { "a", "b" })
        { managed.Store.PutWorkerProfile(new(id, "synthetic", "p", "/synthetic"), managed.Revision); managed.Store.BindWorkerSession(id, id, managed.Revision); }
        managed.Store.SetProfileCeiling("a", "b", true, managed.Revision);
        managed.Store.CreateManagerScope(new("scope", "manager", "synthetic-manager", "a", ["b"], managed.Clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds()), managed.Revision);
        var request = managed.Store.RequestConnections(new("request", "a", ["b"], managed.Clock.GetUtcNow().AddSeconds(30).ToUnixTimeSeconds(), managed.Revision));
        managed.Store.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, "manager", "scope");
        managed.Store.Send("a", new("b", "derived", "derived pending work"));
        managed.Store.SetRoute("a", "b", true); // Independent owner replacement must not hide admission provenance.
        managed.Clock.Advance(TimeSpan.FromHours(2));
        var originalWork = managed.Scalar("SELECT state||':'||body||':'||authority_request_id FROM messages");
        var managerClock = managed.Scalar("SELECT last_seen FROM policy_control"); var managerAudit = managed.Scalar("SELECT count(*) FROM audit");
        Check(managed.Store.RetireExpiredSessions(1).BlockedByWork == 1 && managed.Scalar("SELECT last_seen FROM policy_control") == managerClock &&
            managed.Scalar("SELECT count(*) FROM audit") == managerAudit, "manager preview protects derived work without audit or clock writes");
        Check(managed.Store.RetireExpiredSessions(1, apply: true).RetiredSessions == 0 &&
            managed.Scalar("SELECT state||':'||body||':'||authority_request_id FROM messages") == originalWork &&
            managed.Scalar("SELECT count(*) FROM managed_routes") == "0" && managed.Scalar("SELECT count(*) FROM routes") == "1",
            "owner route replacement cannot hide original manager-derived work or permit retirement to cancel it");
        managed.Store.Overview();
        Check(managed.Store.RetireExpiredSessions(1, apply: true).RetiredSessions == 1 && managed.Scalar("SELECT revoked FROM manager_scopes") == "1",
            "terminalized derived work permits bounded retirement of expired manager authority");

        var budget = new Fixture(root, "budget"); budget.Register("bulk", 60);
        var expiry = budget.Clock.GetUtcNow().AddDays(3).ToUnixTimeSeconds();
        budget.Sql($"WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<1001) INSERT INTO sessions(id,harness,project,workspace,token_hash,expires_at) SELECT 'target-'||x,'synthetic','p','/synthetic',printf('%064X',x),{expiry} FROM n");
        budget.Sql("INSERT INTO routes SELECT 'bulk',id FROM sessions WHERE id LIKE 'target-%'"); budget.Clock.Advance(TimeSpan.FromHours(2));
        var big = budget.Store.RetireExpiredSessions(1, apply: true);
        Check(big.RetiredSessions == 0 && big.SkippedByBudget == 1 && budget.Scalar("SELECT count(*) FROM routes") == "1001",
            "oversized authority footprint is reported and left for explicit operator work");

        var page = new Fixture(root, "pagination"); page.Register("target", 3 * 86400);
        var expires = page.Clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds(); var created = page.Clock.GetUtcNow().ToUnixTimeSeconds();
        page.Sql($"WITH RECURSIVE n(x) AS (VALUES(0) UNION ALL SELECT x+1 FROM n WHERE x<1000) INSERT INTO sessions(id,harness,project,workspace,token_hash,expires_at) SELECT printf('expired-%04d',x),'synthetic','p','/synthetic',printf('%064X',x+1),{expires} FROM n");
        page.Sql($"INSERT INTO messages(id,sender,recipient,original_recipient,dedupe_key,fingerprint,body,conversation_id,hop,created_at,expires_at) SELECT 'msg-'||id,id,'target','target','held',printf('%064X',1),'synthetic','conversation-'||id,0,{created},{created + 14400} FROM sessions WHERE id LIKE 'expired-%' AND id<>'expired-1000'");
        page.Clock.Advance(TimeSpan.FromHours(2)); var first = page.Store.RetireExpiredSessions(1);
        Check(first.ScannedSessions == 1000 && first.BlockedByWork == 1000 && first.Selected.Count == 0 && first.NextCursor == "expired-0999",
            "bounded blocked prefix returns a stable pagination cursor");
        var second = page.Store.RetireExpiredSessions(1, apply: true, afterSessionId: first.NextCursor);
        Check(second.RetiredSessions == 1 && second.Selected.Single().Session.Id == "expired-1000" && second.NextCursor is null,
            "later eligible work is not hidden by the first scan window");
        Denied(() => page.Store.RetireExpiredSessions(afterSessionId: "missing"), "invalid_argument", "unknown cursor fails closed");

        var over = new Fixture(root, "work-capacity"); over.Register("old", 60); over.Register("target", 3 * 86400);
        var overCreated = over.Clock.GetUtcNow().ToUnixTimeSeconds();
        over.Sql($"WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<100001) INSERT INTO messages(id,sender,recipient,original_recipient,dedupe_key,fingerprint,body,conversation_id,hop,created_at,expires_at) SELECT 'msg-'||x,'old','target','target','key-'||x,printf('%064X',x),'synthetic','conversation-'||x,0,{overCreated},{overCreated + 14400} FROM n");
        over.Clock.Advance(TimeSpan.FromHours(2));
        Denied(() => over.Store.RetireExpiredSessions(1, apply: true), "retirement_capacity", "oversized legacy work cannot silently truncate the protection scan");
        Check(over.Scalar("SELECT revoked FROM sessions WHERE id='old'") == "0", "inspection-capacity failure changes no identity");

        var rollback = new Fixture(root, "rollback"); rollback.Register("expired", 60); rollback.Clock.Advance(TimeSpan.FromHours(2));
        rollback.Sql("CREATE TRIGGER fail_retirement BEFORE UPDATE OF revoked ON sessions BEGIN SELECT RAISE(ABORT,'synthetic fault'); END");
        var priorAudit = rollback.Scalar("SELECT count(*) FROM audit");
        try { rollback.Store.RetireExpiredSessions(1, apply: true); throw new Exception("Expected synthetic storage fault"); } catch (SqliteException) { }
        Check(rollback.Scalar("SELECT revoked FROM sessions") == "0" && rollback.Scalar("SELECT count(*) FROM audit") == priorAudit, "failed apply rolls back authority and audit together");
        rollback.Sql("DROP TRIGGER fail_retirement");
        Check(rollback.Store.RetireExpiredSessions(1, apply: true).RetiredSessions == 1, "retry after storage repair retires once");

        for (var i = 0; i < 4; i++)
        {
            var race = new Fixture(root, "race-" + i); race.Register("old", 60); race.Register("successor", 3 * 86400); race.Clock.Advance(TimeSpan.FromHours(2));
            await Task.WhenAll(Task.Run(() => race.Store.RetireExpiredSessions(1, apply: true)), Task.Run(() =>
            { try { race.Store.Handover("old", "successor"); } catch (SwitchboardException error) when (error.Code == "unauthorized") { } }));
            Check(race.Store.ListSessions().Single(x => x.Id == "old").Status is "closed" or "revoked" && race.Store.ListSessions().Single(x => x.Id == "successor").Status == "active",
                "handover/retirement race cannot restore old authority or retire the successor: " + i);
        }
        var cli = new Fixture(root, "cli"); cli.Register("old", 60); cli.Clock.Advance(TimeSpan.FromHours(2));
        var output = new StringWriter(); var errorOutput = new StringWriter();
        Check(OperatorCli.Run([cli.Path, "expired-sessions", "--expired-for-hours", "1"], output, errorOutput, clock: cli.Clock) == 0 &&
            !JsonDocument.Parse(output.ToString()).RootElement.GetProperty("applied").GetBoolean() && cli.Scalar("SELECT revoked FROM sessions") == "0", "CLI defaults to non-mutating preview");
        output.GetStringBuilder().Clear(); errorOutput.GetStringBuilder().Clear();
        Check(OperatorCli.Run([cli.Path, "expired-sessions", "--expired-for-hours", "1", "--apply"], output, errorOutput, clock: cli.Clock) == 0 &&
            JsonDocument.Parse(output.ToString()).RootElement.GetProperty("retiredSessions").GetInt32() == 1, "explicit CLI apply returns terminal result");
    }

    private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    private sealed class Fixture
    {
        internal readonly FakeClock Clock = new(DateTimeOffset.UtcNow);
        internal string Path { get; }
        internal QueueStore Store { get; }
        internal long Revision => Store.PolicyStatus().Revision;
        internal static string Token(string id) => "synthetic-retirement-credential-000000-" + id;
        internal Fixture(string root, string name) { Path = System.IO.Path.Combine(root, "session-retirement-" + name + ".db"); Store = new(Path, Clock); }
        internal SessionBinding Register(string id, int seconds)
        { var binding = new SessionBinding(id, "synthetic", "p", "/synthetic", QueueStore.HashToken(Token(id)), Clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds()); Store.RegisterSession(binding); return binding; }
        internal void Sql(string sql) { using var db = Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
        internal string? Scalar(string sql) { using var db = Open(); using var command = db.CreateCommand(); command.CommandText = sql; return Convert.ToString(command.ExecuteScalar()); }
        private SqliteConnection Open() { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString()); db.Open(); return db; }
    }
}
