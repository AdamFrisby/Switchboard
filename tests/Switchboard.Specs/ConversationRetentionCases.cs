using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class ConversationRetentionCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "conversation retention: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var f = new Fixture(root, "capacity", new(MaxStoredMessages: 3));
        var first = f.Queue.Send("a", new("b", "root", "old root", TtlSeconds: 1));
        f.Queue.Send("b", new("a", "reply", "old reply", first.MessageId, TtlSeconds: 1));
        var separate = f.Queue.Send("a", new("b", "separate", "separate source", TtlSeconds: 1));
        f.Queue.CloseSession("a"); f.Queue.CloseSession("b"); f.Clock.Advance(TimeSpan.FromDays(2));
        var preview = f.Queue.PruneRetiredConversations(retainDays: 1, limit: 1);
        Check(!preview.Applied && preview.EligibleConversations == 2 && preview.Selected.Single().ConversationId == separate.ConversationId && preview.RemovedMessages == 0,
            "preview skips a conversation larger than the row budget and selects a complete smaller one");
        Check(f.Count("messages") == 3 && f.Raw("SELECT count(*) FROM messages WHERE state='pending'") == 3,
            "preview does not delete data or persist incidental expiry");
        var batch = f.Queue.PruneRetiredConversations(retainDays: 1, limit: 1, apply: true);
        Check(batch.RemovedMessages == 1 && batch.Storage.RemainingRecordCapacity == 1 && batch.SessionTombstonesRetained && !batch.PhysicalErasure,
            "explicit apply frees retained capacity while preserving identity tombstones");
        Check(f.Raw("SELECT count(*) FROM messages WHERE conversation_id='" + first.ConversationId + "'") == 2,
            "bounded deletion never splits parent and child conversation records");
        Check(f.Raw("SELECT count(*) FROM messages WHERE state='pending'") == 2,
            "bounded maintenance does not expire unselected conversations as a side effect");
        var fresh = f.Queue.Send("c", new("d", "fresh", "accepted after capacity cleanup"));
        Check(f.Queue.ReadInbox("d").Single().MessageId == fresh.MessageId, "fresh authorized sessions can use reclaimed message capacity");
        var last = f.Queue.PruneRetiredConversations(retainDays: 1, limit: 2, apply: true);
        Check(last.RemovedMessages == 2 && last.Storage.RetainedMessages == 1 && f.Count("sessions") == 4 && f.ForeignKeysValid(),
            "second complete batch removes remaining retired messages without orphaned foreign keys");
        f.Reopen();
        Check(f.Queue.PruneRetiredConversations(retainDays: 1, apply: true).RemovedMessages == 0 && f.Queue.ReadInbox("d").Count == 0,
            "restart and repeated maintenance preserve current work and its live lease");
        Denied(() => f.Queue.Authenticate(Fixture.Token("a")), "unauthorized", "retired sender credential remains rejected after message records are removed");
        Denied(() => f.Queue.Send("a", new("b", "root", "old root", TtlSeconds: 1)), "unauthorized", "old dedupe key cannot be accepted again by a closed sender");
        Denied(() => f.Queue.RegisterSession(f.Bindings["a"] with { ExpiresAt = f.Clock.GetUtcNow().AddDays(50).ToUnixTimeSeconds() }), "immutable_binding", "retained session tombstone prevents rebinding or renewal");
        Denied(() => f.Queue.RegisterSession(new("reuse", "synthetic", "retention", "/synthetic", QueueStore.HashToken(Fixture.Token("a")), f.Clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds())),
            "credential_reused", "retained credential hash cannot be reused for a new session");
        f.Clock.Advance(TimeSpan.FromDays(-2));
        Denied(() => f.Queue.Authenticate(Fixture.Token("a")), "unauthorized", "clock rollback cannot reactivate a pruned conversation's closed identity");
        Check(f.Queue.Handover("a", "c") == 0, "successor handover cannot recover removed terminal messages");

        var expired = new Fixture(root, "expired-is-not-closed");
        var source = expired.Queue.Send("a", new("b", "dedupe", "original", TtlSeconds: 1));
        expired.Clock.Advance(TimeSpan.FromDays(41));
        Check(expired.Queue.PruneRetiredConversations(retainDays: 1, apply: true).Selected.Count == 0 && expired.Count("messages") == 1,
            "credential expiry alone never permits irreversible dedupe removal");
        expired.Clock.Advance(TimeSpan.FromDays(-41));
        Check(expired.Queue.Send("a", new("b", "dedupe", "original", TtlSeconds: 1)).MessageId == source.MessageId,
            "clock recovery for an unclosed session still sees its original dedupe receipt");
        Denied(() => expired.Queue.Send("a", new("b", "dedupe", "changed", TtlSeconds: 1)), "dedupe_conflict", "unclosed-session fingerprint conflict remains enforced");

        var receipt = new Fixture(root, "live-ack"); var processed = receipt.Queue.Send("a", new("b", "processed", "keep receipt", TtlSeconds: 1));
        var acknowledged = receipt.Queue.ReadInbox("b").Single(); receipt.Queue.Acknowledge("b", processed.MessageId, acknowledged.LeaseReceipt);
        receipt.Queue.CloseSession("a"); receipt.Clock.Advance(TimeSpan.FromDays(2));
        Check(receipt.Queue.PruneRetiredConversations(retainDays: 1, apply: true).Selected.Count == 0, "live recipient retains successful ACK evidence after sender closure");
        receipt.Queue.Acknowledge("b", processed.MessageId, acknowledged.LeaseReceipt);
        Check(receipt.Raw("SELECT count(*) FROM messages WHERE state='processed'") == 1, "authorized processed ACK replay remains idempotent after maintenance");
        var age = new Fixture(root, "original-deadline"); age.Queue.Send("a", new("b", "one-day", "hold", TtlSeconds: 86400));
        age.Queue.CloseSession("a"); age.Queue.CloseSession("b"); age.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        Check(age.Queue.PruneRetiredConversations(retainDays: 1, apply: true).Selected.Count == 0, "row retention begins after original expiry, not send time or session close");
        age.Clock.Advance(TimeSpan.FromDays(1));
        Check(age.Queue.PruneRetiredConversations(retainDays: 1, apply: true).RemovedMessages == 1, "complete post-expiry horizon permits retired record removal");

        var live = new Fixture(root, "live-conversation", new(ConversationBudget: 2));
        var parent = live.Queue.Send("a", new("b", "root", "root", TtlSeconds: 1));
        var child = live.Queue.Send("b", new("c", "child", "child", parent.MessageId, TtlSeconds: 1));
        live.Queue.CloseSession("a"); live.Queue.CloseSession("b"); live.Clock.Advance(TimeSpan.FromDays(2));
        Check(live.Queue.PruneRetiredConversations(retainDays: 1, apply: true).Selected.Count == 0 && live.Count("messages") == 2,
            "one live participant retains the entire expired conversation");
        Denied(() => live.Queue.Send("c", new("d", "over-budget", "no", child.MessageId)), "loop_budget", "active participant cannot reset conversation budget through maintenance");

        var moved = new Fixture(root, "handover");
        var transfer = moved.Queue.Send("a", new("b", "transfer", "content", TtlSeconds: 1));
        moved.Queue.Handover("b", "c"); moved.Queue.CloseSession("a"); moved.Clock.Advance(TimeSpan.FromDays(2));
        Check(moved.Queue.PruneRetiredConversations(retainDays: 1, apply: true).Selected.Count == 0,
            "active successor recipient prevents removal despite closed original participants");
        moved.Queue.Revoke("c");
        Check(moved.Queue.PruneRetiredConversations(retainDays: 1, apply: true).RemovedMessages == 1,
            "retired successor permits removal after original deadline without restoring authority");

        var eventFixture = new Fixture(root, "events");
        var protector = new SecretProtector(new byte[32]);
        eventFixture.Queue.SaveVerifiedSubscription("b", "https://callbacks.example.com/retired", "whsec_" + Convert.ToBase64String(new byte[32]),
            eventFixture.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
        eventFixture.Queue.Send("a", new("b", "event", "retired callback", TtlSeconds: 1)); var eventLease = eventFixture.Queue.ClaimEvent(protector)!;
        eventFixture.Queue.CloseSession("a"); eventFixture.Queue.Revoke("b"); eventFixture.Clock.Advance(TimeSpan.FromDays(2));
        var removed = eventFixture.Queue.PruneRetiredConversations(retainDays: 1, apply: true);
        Check(removed.RemovedMessages == 1 && removed.RemovedEvents == 1 && eventFixture.ForeignKeysValid(), "dependent inbox outbox rows are removed atomically before their message rows");
        eventFixture.Queue.CompleteEvent(eventLease, new(true, false, 202));
        Check(!eventFixture.Queue.RevalidateEvent(eventLease) && eventFixture.Queue.EventState(eventLease.Id) == "missing", "stale event completion cannot recreate pruned state");

        var rollback = new Fixture(root, "rollback");
        rollback.Queue.SaveVerifiedSubscription("b", "https://callbacks.example.com/rollback", "whsec_" + Convert.ToBase64String(new byte[32]),
            rollback.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
        rollback.Queue.Send("a", new("b", "failure", "keep", TtlSeconds: 1));
        rollback.Queue.Revoke("a"); rollback.Queue.Revoke("b"); rollback.Clock.Advance(TimeSpan.FromDays(2));
        rollback.Sql("CREATE TRIGGER fail_remove BEFORE DELETE ON messages BEGIN SELECT RAISE(ABORT,'synthetic'); END");
        try { rollback.Queue.PruneRetiredConversations(retainDays: 1, apply: true); throw new Exception("Expected synthetic deletion failure"); } catch (SqliteException) { }
        Check(rollback.Count("messages") == 1 && rollback.Count("outbox") == 1, "message deletion failure rolls back its already-attempted dependent outbox deletion");
        rollback.Sql("DROP TRIGGER fail_remove");
        Check(rollback.Queue.PruneRetiredConversations(retainDays: 1, apply: true).RemovedMessages == 1, "retry after storage recovery has one terminal result");
        Denied(() => rollback.Queue.PruneRetiredConversations(retainDays: 0), "invalid_argument", "zero record retention is refused");
        Denied(() => rollback.Queue.PruneRetiredConversations(limit: 1001), "invalid_argument", "oversized compaction batch is refused");
        var output = new StringWriter(); var errorOutput = new StringWriter();
        Check(OperatorCli.Run([rollback.Path, "retired-conversations", "--retain-days", "1"], output, errorOutput, clock: rollback.Clock) == 0 &&
            !JsonDocument.Parse(output.ToString()).RootElement.GetProperty("applied").GetBoolean(), "operator compaction requires an explicit apply flag");

        var large = new Fixture(root, "large-preview"); large.Queue.CloseSession("a"); large.Queue.CloseSession("b");
        var oldDeadline = large.Clock.GetUtcNow().ToUnixTimeSeconds() - 2 * 86400;
        large.Sql("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<10000) INSERT INTO messages(id,sender,recipient,original_recipient,dedupe_key,fingerprint,body,conversation_id,created_at,expires_at,state,hop) SELECT 'bulk-'||x,'a','b','b','bulk-'||x,'synthetic','retired','bulk-'||x,0," + oldDeadline + ",'expired',0 FROM n");
        var timer = System.Diagnostics.Stopwatch.StartNew(); var largePreview = large.Queue.PruneRetiredConversations(retainDays: 1, limit: 1); timer.Stop();
        Check(largePreview.EligibleConversations == 10000 && largePreview.Selected.Count == 1 && large.Count("messages") == 10000,
            "ten-thousand-conversation preview keeps a one-row selection and leaves data untouched");
        Console.WriteLine($"INFO indexed retired-conversation preview: 10000 conversations in {timer.Elapsed.TotalMilliseconds:F0}ms");
        var oversized = new Fixture(root, "large-event-history"); var longHistory = oversized.Queue.Send("a", new("b", "history", "retired", TtlSeconds: 1));
        oversized.Queue.CloseSession("a"); oversized.Queue.CloseSession("b"); oversized.Clock.Advance(TimeSpan.FromDays(2));
        // A synthetic legacy/corrupt retained history still cannot make maintenance exceed its write bound.
        oversized.Sql("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<10001) INSERT INTO subscriptions(id,owner,callback_url,secret,expires_at,active) SELECT 'retained-sub-'||x,'b','https://callbacks.example.com/retired','unused',0,0 FROM n");
        oversized.Sql("INSERT INTO outbox(id,subscription_id,message_id,body,next_attempt,state) SELECT 'evt-'||id,id,'" + longHistory.MessageId + "','{}',0,'cancelled' FROM subscriptions");
        var tooMany = oversized.Queue.PruneRetiredConversations(retainDays: 1, apply: true);
        Check(tooMany.EligibleConversations == 1 && tooMany.Selected.Count == 0 && tooMany.RemovedEvents == 0 && oversized.Count("outbox") == 10001,
            "oversized callback history cannot exceed the separate event-row write budget");

        for (var i = 0; i < 3; i++)
        {
            var race = new Fixture(root, "race-" + i); var original = race.Queue.Send("a", new("c", "old", "old", TtlSeconds: 1));
            race.Queue.CloseSession("a"); race.Clock.Advance(TimeSpan.FromDays(2));
            SendReceipt? newReply = null;
            await Task.WhenAll(Task.Run(() => race.Queue.PruneRetiredConversations(retainDays: 1, apply: true)),
                Task.Run(() => race.Queue.CloseSession("c")), Task.Run(() =>
                {
                    try { newReply = race.Queue.Send("c", new("d", "new", "new reply", original.MessageId)); }
                    catch (SwitchboardException e) when (e.Code == "unauthorized") { }
                }));
            race.Queue.PruneRetiredConversations(retainDays: 1, apply: true);
            Check(newReply is null ? race.Count("messages") == 0 : race.Count("messages") == 2,
                "concurrent close/reply/prune preserves whole live conversation or retires it without new authority: " + i);
        }
    }

    private sealed class Fixture
    {
        internal readonly string Path;
        internal readonly FakeClock Clock = new(DateTimeOffset.UtcNow);
        internal readonly Dictionary<string, SessionBinding> Bindings = new();
        private readonly QueueLimits? _limits;
        internal QueueStore Queue;
        internal static string Token(string id) => "synthetic-retired-conversation-token-" + id;
        internal Fixture(string root, string name, QueueLimits? limits = null)
        {
            Path = System.IO.Path.Combine(root, "conversation-retention-" + name + ".db"); _limits = limits; Queue = new(Path, Clock, limits);
            foreach (var id in new[] { "a", "b", "c", "d" })
            {
                var binding = new SessionBinding(id, "synthetic", "retention", "/synthetic", QueueStore.HashToken(Token(id)), Clock.GetUtcNow().AddDays(40).ToUnixTimeSeconds());
                Bindings.Add(id, binding); Queue.RegisterSession(binding);
            }
            foreach (var route in new[] { ("a", "b"), ("a", "c"), ("b", "a"), ("b", "c"), ("c", "d") }) Queue.SetRoute(route.Item1, route.Item2, true);
        }
        internal void Reopen() => Queue = new(Path, Clock, _limits);
        internal long Count(string table) => Raw("SELECT count(*) FROM " + table);
        internal long Raw(string sql) { using var db = new SqliteConnection("Data Source=" + Path); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
        internal void Sql(string sql) { using var db = new SqliteConnection("Data Source=" + Path); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        internal bool ForeignKeysValid() { using var db = new SqliteConnection("Data Source=" + Path); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA foreign_key_check"; using var reader = cmd.ExecuteReader(); return !reader.Read(); }
    }
}
