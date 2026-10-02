using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class ApprovalEventCases
{
    internal static void Run(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "approval wake: " + label);
        var status = new Fixture(root, "subscription-status"); status.Subscribe();
        status.Queue.SaveVerifiedSubscription("manager", Fixture.Url + "/inbox", Fixture.Secret, status.Deadline, status.Protector);
        Check(status.Queue.Overview().ActiveSubscriptions == 2, "operator status counts valid inbox and approval subscriptions separately");
        status.Queue.RevokeManagerScope("scope");
        Check(status.Queue.Overview().ActiveSubscriptions == 1, "revoked scope is excluded from active subscription count without hiding the valid inbox subscription");
        status.Reopen();
        Check(status.Queue.Overview().ActiveSubscriptions == 1, "restart cannot count retained revoked-scope configuration as active wake authority");
        status.Queue.CreateManagerScope(new("replacement-scope", "manager", "manager-principal", "writers", ["readers"], status.Deadline, 600), status.Revision);
        status.Queue.SaveVerifiedSubscription("manager", Fixture.Url + "/replacement", Fixture.Secret, status.Deadline, status.Protector, "replacement-scope");
        Check(status.Queue.Overview().ActiveSubscriptions == 2, "fresh explicitly delegated scope can count its own independently verified subscription");
        status.Queue.PutWorkerProfile(new("readers", "synthetic", "p", "/changed"), status.Revision);
        Check(status.Queue.Overview().ActiveSubscriptions == 1, "profile invalidation removes approval wake authority from operator counts");
        status.Queue.CloseSession("manager");
        Check(status.Queue.Overview().ActiveSubscriptions == 0, "manager Close removes all of its active callbacks");
        var f = new Fixture(root, "durable");
        var first = f.Request("first");
        var id = f.Subscribe();
        var delivery = f.Queue.ClaimEvent(f.Protector)!;
        using (var body = JsonDocument.Parse(delivery.Body))
            Check(delivery.ApprovalRequestId == first.Id && delivery.MessageId is null && delivery.ScopeId == "scope" &&
                body.RootElement.GetProperty("data").EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "request_id", "scope_id", "session_id" }),
                "subscription seeds current pending work with only request/scope/session IDs");
        Check(f.Queue.ListRoutes().Count == 0 && f.Queue.Overview().Messages.Count == 0 && f.Queue.RevalidateEvent(delivery),
            "notification creates no synthetic message or permission route");
        f.Queue.CompleteEvent(delivery, new(false, true, 503)); f.Clock.Advance(TimeSpan.FromSeconds(3)); f.Reopen();
        var retry = f.Queue.ClaimEvent(f.Protector)!;
        Check(retry.Id == delivery.Id && retry.Body == delivery.Body && retry.Attempts == 2, "restart retries immutable notification with stable event identity");
        f.Queue.CompleteEvent(retry, new(true, false, 202));
        Check(f.Queue.EventState(retry.Id) == "received" && f.Queue.ListConnectionRequests().Single().State == "pending", "callback receipt never means approval");
        Check(f.Subscribe() == id && f.Queue.ClaimEvent(f.Protector) is null, "duplicate subscription refresh does not replay a received wake");
        var second = f.Request("after-subscribe");
        var rotating = f.Queue.ClaimEvent(f.Protector)!;
        Check(rotating.ApprovalRequestId == second.Id, "trusted request and wake are committed in the same admission");
        var secret2 = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        f.Subscribe(secret2);
        Check(!f.Queue.RevalidateEvent(rotating) && f.Queue.EventState(rotating.Id) == "pending", "refresh between claim and send releases the stale-secret lease");
        var rotated = f.Queue.ClaimEvent(f.Protector)!;
        Check(rotated.Id == rotating.Id && rotated.Body == rotating.Body && rotated.Secret == secret2 && rotated.Attempts == rotating.Attempts + 1,
            "refresh retry preserves notification and attempt budget while using current secret");
        f.Queue.CompleteEvent(rotating, new(false, false, 410));
        Check(f.Queue.RevalidateEvent(rotated), "late old-lease 410 cannot disable refreshed approval callback");
        f.Queue.CompleteEvent(rotated, new(true, false, 202));

        foreach (var cause in new[] { "approve", "deny", "scope", "manager", "close", "profile", "policy", "sender", "recipient", "expiry" })
        {
            var x = new Fixture(root, cause); x.Subscribe(); var request = x.Request("request"); var claimed = x.Queue.ClaimEvent(x.Protector)!;
            switch (cause)
            {
                case "approve": case "deny": x.Queue.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, cause == "approve", "manager", "scope"); break;
                case "scope": x.Queue.RevokeManagerScope("scope"); break;
                case "manager": x.Queue.Revoke("manager"); break;
                case "close": x.Queue.CloseSession("manager"); break;
                case "profile": x.Queue.PutWorkerProfile(new("readers", "synthetic", "p", "/changed"), x.Revision); break;
                case "policy": x.Queue.SetProfileCeiling("writers", "readers", false, x.Revision); break;
                case "sender": x.Queue.CloseSession("writer"); break;
                case "recipient": x.Queue.CloseSession("reader"); break;
                case "expiry": x.Clock.Advance(TimeSpan.FromMinutes(6)); break;
            }
            Check(!x.Queue.RevalidateEvent(claimed) && x.Queue.ClaimEvent(x.Protector) is null, cause + " prevents stale claimed approval dispatch");
        }
        var foreign = new Fixture(root, "foreign"); foreign.Subscribe();
        foreign.Queue.PutWorkerProfile(new("foreign", "synthetic", "elsewhere", "/foreign"), foreign.Revision);
        foreign.Queue.RegisterSession(new("alien", "synthetic", "elsewhere", "/foreign", QueueStore.HashToken("synthetic-foreign-token-0000000000000"), foreign.Deadline));
        foreign.Queue.BindWorkerSession("alien", "foreign", foreign.Revision);
        foreign.Queue.SetProfileCeiling("writers", "foreign", true, foreign.Revision);
        foreign.Queue.RequestConnections(new("foreign-request", "writer", ["alien"], foreign.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), foreign.Revision));
        Check(foreign.Queue.ClaimEvent(foreign.Protector) is null, "cross-profile request cannot disclose even its ID through a manager wake");
        var self = new Fixture(root, "self"); self.Subscribe();
        self.Queue.CreateManagerScope(new("sibling", "reader", "manager-principal", "writers", ["readers"], self.Deadline, 600), self.Revision);
        self.Request("self-request");
        Check(self.Queue.ClaimEvent(self.Protector) is null, "same-principal sibling self-expansion is excluded from approval notifications");

        var rollback = new Fixture(root, "rollback"); rollback.Subscribe();
        rollback.Sql("CREATE TRIGGER fail_approval_outbox BEFORE INSERT ON outbox BEGIN SELECT RAISE(ABORT,'synthetic'); END");
        try { rollback.Request("atomic"); throw new Exception("Expected synthetic SQLite failure"); } catch (SqliteException) { }
        Check(rollback.Queue.ListConnectionRequests().Count == 0, "outbox failure rolls back the complete request admission");
        rollback.Sql("DROP TRIGGER fail_approval_outbox"); rollback.Request("atomic");
        Check(rollback.Queue.ClaimEvent(rollback.Protector) is not null, "retry after failed atomic admission creates the one expected wake");

        var old = new Fixture(root, "old-schema");
        old.Queue.SetRoute("writer", "reader", true);
        old.Queue.SaveVerifiedSubscription("reader", Fixture.Url, Fixture.Secret, old.Deadline, old.Protector);
        old.Queue.Send("writer", new("reader", "old", "synthetic inbox")); var leased = old.Queue.ClaimEvent(old.Protector)!;
        LegacyCapacityFixture.Remove(old.Path);
        old.Sql("""
            ALTER TABLE outbox RENAME TO newer_outbox;
            CREATE TABLE outbox(id TEXT PRIMARY KEY,subscription_id TEXT NOT NULL REFERENCES subscriptions(id),message_id TEXT NOT NULL REFERENCES messages(id),
              body TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'pending',attempts INTEGER NOT NULL DEFAULT 0,next_attempt INTEGER NOT NULL,
              lease_receipt TEXT,lease_until INTEGER,last_status INTEGER,UNIQUE(subscription_id,message_id));
            INSERT INTO outbox SELECT id,subscription_id,message_id,body,state,attempts,next_attempt,lease_receipt,lease_until,last_status FROM newer_outbox;
            DROP TABLE newer_outbox;
            ALTER TABLE subscriptions DROP COLUMN event_name;
            ALTER TABLE subscriptions DROP COLUMN scope_id;
            """);
        old.Reopen();
        Check(old.Queue.RevalidateEvent(leased) && old.Queue.EventState(leased.Id) == "leased", "old mandatory-message schema migrates without replacing live inbox leases");
        old.Queue.CompleteEvent(leased, new(true, false, 202));
        Check(old.Queue.EventState(leased.Id) == "received" && old.ForeignKeysValid(), "migrated inbox receipt and foreign keys remain valid");

        var purge = new Fixture(root, "prune"); purge.Subscribe(); purge.Request("prune-me"); var retained = purge.Queue.ClaimEvent(purge.Protector)!;
        purge.Clock.Advance(TimeSpan.FromDays(8)); purge.Queue.PruneConnectionRequests();
        Check(purge.Queue.EventState(retained.Id) == "missing" && !purge.Queue.RevalidateEvent(retained), "original request retention also bounds its approval notifications and stale leases");
        var pause = new Fixture(root, "clock-pause"); pause.Subscribe(); pause.Request("clock-request");
        pause.Clock.Advance(TimeSpan.FromSeconds(2)); pause.Queue.ManagementScopes("manager");
        pause.Clock.Advance(TimeSpan.FromSeconds(-1));
        try { pause.Queue.ClaimEvent(pause.Protector); throw new Exception("Expected clock pause"); }
        catch (SwitchboardException error) when (error.Code == "policy_clock_rollback") { }
        pause.Clock.Advance(TimeSpan.FromSeconds(1)); var pausedLease = pause.Queue.ClaimEvent(pause.Protector)!;
        Check(pausedLease.Attempts == 1, "clock rollback pauses claim without cancelling pending wake or spending attempts");
        pause.Clock.Advance(TimeSpan.FromSeconds(-1));
        try { pause.Queue.RevalidateEvent(pausedLease); throw new Exception("Expected final fence clock pause"); }
        catch (SwitchboardException error) when (error.Code == "policy_clock_rollback") { }
        pause.Clock.Advance(TimeSpan.FromSeconds(1));
        Check(pause.Queue.EventState(pausedLease.Id) == "leased" && pause.Queue.RevalidateEvent(pausedLease),
            "final fence clock rollback preserves the same recoverable lease after time catches up");
        var backlog = new Fixture(root, "backlog"); var backlogSub = backlog.Subscribe();
        backlog.Sql("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<101) INSERT INTO outbox(id,subscription_id,approval_request_id,body,next_attempt) SELECT 'stale-'||x,'" + backlogSub + "','missing-'||x,'{}',0 FROM n");
        var current = backlog.Request("eligible");
        Check(backlog.Queue.ClaimEvent(backlog.Protector, out var more) is null && more,
            "bounded stale-event batch explicitly reports remaining work instead of causing an idle delay");
        Check(backlog.Queue.ClaimEvent(backlog.Protector, out _)?.ApprovalRequestId == current.Id,
            "eligible approval behind stale backlog can dispatch on the next cooperative batch");
        var capacity = new Fixture(root, "capacity"); var capacitySub = capacity.Subscribe();
        capacity.Sql("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<65536) INSERT INTO outbox(id,subscription_id,approval_request_id,body,next_attempt,state) SELECT 'cap-'||x,'" + capacitySub + "','retained-'||x,'{}',0,'received' FROM n");
        try { capacity.Request("full"); throw new Exception("Expected event capacity"); }
        catch (SwitchboardException error) when (error.Code == "backpressure")
        { Check(capacity.Queue.ListConnectionRequests().Count == 0, "retained approval notification bound refuses admission without a partial request"); }
    }

    private sealed class Fixture
    {
        internal const string Url = "https://callbacks.example.com/approval";
        internal static readonly string Secret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());
        internal readonly FakeClock Clock = new(DateTimeOffset.UtcNow);
        internal readonly SecretProtector Protector = new(new byte[32]);
        internal readonly string Path;
        internal QueueStore Queue;
        internal long Revision => Queue.PolicyStatus().Revision;
        internal long Deadline => Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds();
        internal Fixture(string root, string name)
        {
            Path = System.IO.Path.Combine(root, "approval-events-" + name + ".db"); Queue = new(Path, Clock);
            Queue.PutWorkerProfile(new("writers", "synthetic", "p", "/writer", 600), Revision);
            Queue.PutWorkerProfile(new("readers", "synthetic", "p", "/reader", 600), Revision);
            foreach (var id in new[] { "writer", "reader", "manager" })
            {
                Queue.RegisterSession(new(id, "synthetic", "p", id == "writer" ? "/writer" : "/reader", QueueStore.HashToken("synthetic-event-credential-000000" + id), Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()));
                Queue.BindWorkerSession(id, id == "writer" ? "writers" : "readers", Revision);
            }
            Queue.SetProfileCeiling("writers", "readers", true, Revision);
            Queue.CreateManagerScope(new("scope", "manager", "manager-principal", "writers", ["readers"], Deadline, 600), Revision);
        }
        internal ConnectionApproval Request(string id) => Queue.RequestConnections(new(id, "writer", ["reader"], Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), Revision));
        internal string Subscribe(string? secret = null) => Queue.SaveVerifiedSubscription("manager", Url, secret ?? Secret, Queue.ApprovalSubscriptionCeiling("manager", "scope"), Protector, "scope");
        internal void Reopen() => Queue = new(Path, Clock);
        internal void Sql(string sql) { using var db = new SqliteConnection("Data Source=" + Path); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        internal bool ForeignKeysValid() { using var db = new SqliteConnection("Data Source=" + Path); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA foreign_key_check"; using var reader = cmd.ExecuteReader(); return !reader.Read(); }
    }
}
