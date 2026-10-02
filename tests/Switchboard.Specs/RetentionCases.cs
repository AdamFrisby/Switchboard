using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class RetentionCases
{
    internal static void Run(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "retention: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        string Token(string id) => "synthetic-retention-only-" + id + new string('r', 32);
        void Register(QueueStore queue)
        {
            foreach (var id in new[] { "a", "b", "c" }) queue.RegisterSession(new(id, "synthetic", "retention", "/synthetic/retention",
                QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddDays(40).ToUnixTimeSeconds()));
            queue.SetRoute("a", "b", true); queue.SetRoute("b", "a", true); queue.SetRoute("a", "c", true);
        }
        var path = Path.Combine(root, "payload-retention.db");
        var limits = new QueueLimits(ConversationBudget: 2, MaxProcessingAttempts: 1, LeaseSeconds: 1, MaxStoredMessages: 6);
        var queue = new QueueStore(path, clock, limits); Register(queue);
        const string original = "Synthetic private note: 你好";
        var accepted = queue.Send("a", new("b", "processed", original, TtlSeconds: 5));
        var delivered = queue.ReadInbox("b").Single(); queue.Acknowledge("b", accepted.MessageId, delivered.LeaseReceipt);
        var expired = queue.Send("a", new("b", "expired", "expired body", TtlSeconds: 1));
        clock.Advance(TimeSpan.FromSeconds(2)); queue.Status("a", expired.MessageId);
        queue.Send("a", new("c", "revoked", "revoked body", TtlSeconds: 10)); queue.Revoke("c");
        var dead = queue.Send("a", new("b", "dead", "dead body", TtlSeconds: 10)); queue.ReadInbox("b");
        clock.Advance(TimeSpan.FromSeconds(2)); queue.ReadInbox("b");
        Check(queue.Status("a", dead.MessageId).State == "dead", "fixture includes an unprocessed dead letter");
        clock.Advance(TimeSpan.FromDays(2));
        var preview = queue.MaintainPayloads(retainDays: 1, limit: 2);
        Check(!preview.Applied && preview.EligibleMessages == 4 && preview.SelectedMessages == 2 && preview.ScrubbedMessages == 0,
            "default preview bounds selection without scrubbing data");
        Check(Raw(path, "SELECT count(*) FROM messages WHERE body<>''") == 4
            && Raw(path, "SELECT count(*) FROM messages WHERE state='dead'") == 1,
            "preview persists neither payload nor incidental expiry changes");
        var first = queue.MaintainPayloads(retainDays: 1, limit: 2, apply: true);
        Check(first.ScrubbedMessages == 2 && first.Storage.RetainedMessages == 4 && first.Storage.ScrubbedMessages == 2,
            "application scrubs only the bounded batch and keeps metadata rows");
        Check(!first.PhysicalErasure && first.SelectedPayloadBytes > 0, "maintenance reports logical bytes without claiming physical erasure");
        var second = queue.MaintainPayloads(retainDays: 1, limit: 100, apply: true);
        Check(second.ScrubbedMessages == 2 && second.Storage.ScrubbedMessages == 4
            && first.SelectedPayloadBytes + second.SelectedPayloadBytes == Encoding.UTF8.GetByteCount(original + "expired body" + "revoked body" + "dead body"),
            "remaining terminal payloads are scrubbed with exact UTF8 byte accounting");
        Check(queue.MaintainPayloads(retainDays: 1, apply: true).ScrubbedMessages == 0, "repeated maintenance does not repeat payload work");
        clock.Advance(-TimeSpan.FromDays(2) - TimeSpan.FromSeconds(5));
        Check(queue.ReadInbox("b").Count == 0, "clock rollback cannot redeliver scrubbed terminal messages");
        Denied(() => queue.RequeueDeadLetter(dead.MessageId), "not_retryable", "clock rollback cannot turn scrubbed expired work into a requeueable dead letter");
        clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromSeconds(5));
        var view = queue.InspectMessages(messageId: accepted.MessageId, includeBody: true).Single();
        Check(view.Body is null && view.PayloadScrubbedAt == clock.GetUtcNow().ToUnixTimeSeconds()
            && view.MessageId == accepted.MessageId && view.State == "processed", "operator readback identifies scrubbed payload without losing message identity or status");
        queue = new QueueStore(path, clock, limits);
        Check(queue.InspectMessages(messageId: accepted.MessageId, includeBody: true).Single().PayloadScrubbedAt == view.PayloadScrubbedAt,
            "restart preserves the scrub marker and hides removed payload");
        var duplicate = queue.Send("a", new("b", "processed", original, TtlSeconds: 5));
        Check(duplicate.Duplicate && duplicate.MessageId == accepted.MessageId, "exact send replay still resolves the original receipt after body removal");
        Denied(() => queue.Send("a", new("b", "processed", "changed body", TtlSeconds: 5)), "dedupe_conflict", "scrubbing cannot weaken immutable request fingerprint checks");
        queue.Acknowledge("b", accepted.MessageId, delivered.LeaseReceipt);
        Check(queue.Status("a", accepted.MessageId).Processed, "successful ACK replay remains idempotent after payload retention");
        var reply = queue.Send("b", new("a", "reply", "authorized new reply", accepted.MessageId));
        Denied(() => queue.Send("a", new("b", "over-budget", "no", reply.MessageId)), "loop_budget", "scrubbed parent metadata still enforces conversation budget");
        var fresh = queue.Send("a", new("b", "fresh", "recent active body", TtlSeconds: 86400));
        Check(queue.MaintainPayloads(retainDays: 1, apply: true).ScrubbedMessages == 0
            && queue.InspectMessages(messageId: fresh.MessageId, includeBody: true).Single().Body == "recent active body",
            "recent live payloads remain available");
        var status = queue.RetentionStatus();
        Check(status.RemainingRecordCapacity == 0 && status.ScrubbedMessages == 4 && status.RetainedMessages == 6,
            "diagnostics distinguish source scrubbing from retained-record capacity");
        Denied(() => queue.Send("a", new("b", "full-store", "no")), "backpressure", "payload maintenance never silently bypasses the retained-record cap");
        Denied(() => queue.RequeueDeadLetter(dead.MessageId), "not_retryable", "expired dead work cannot be requeued after retention");

        var recentPath = Path.Combine(root, "payload-retention-recent-dead.db");
        var recent = new QueueStore(recentPath, clock, new(MaxProcessingAttempts: 1, LeaseSeconds: 1)); Register(recent);
        var recoverable = recent.Send("a", new("b", "recoverable", "keep unexpired dead body", TtlSeconds: 86400)); recent.ReadInbox("b");
        clock.Advance(TimeSpan.FromSeconds(2)); recent.ReadInbox("b");
        Check(recent.MaintainPayloads(retainDays: 1, apply: true).SelectedMessages == 0
            && recent.RetentionStatus().RecoverableDeadLetters == 1, "unexpired dead-letter payload remains recoverable");
        recent.RequeueDeadLetter(recoverable.MessageId);
        Check(recent.ReadInbox("b").Single().Body == "keep unexpired dead body", "retention does not damage explicit authorized requeue");
        clock.Advance(TimeSpan.FromDays(1));
        Check(recent.MaintainPayloads(retainDays: 1, apply: true).SelectedMessages == 0
            && recent.InspectMessages(messageId: recoverable.MessageId, includeBody: true).Single().Body is not null,
            "retention age is measured after original expiry rather than message creation");
        using (var db = new SqliteConnection($"Data Source={recentPath}"))
        {
            db.Open(); using var command = db.CreateCommand();
            LegacyCapacityFixture.Remove(db);
            command.CommandText = "DROP INDEX payload_retention; ALTER TABLE messages DROP COLUMN payload_scrubbed_at"; command.ExecuteNonQuery();
        }
        recent = new QueueStore(recentPath, clock);
        Check(recent.InspectMessages(messageId: recoverable.MessageId, includeBody: true).Single().Body == "keep unexpired dead body",
            "additive migration preserves existing payloads without retroactive scrubbing");

        var provenancePath = Path.Combine(root, "payload-retention-provenance.db");
        var provenance = new QueueStore(provenancePath, clock); Register(provenance); provenance.SetRoute("a", "b", false);
        provenance.PutWorkerProfile(new("writers", "synthetic", "retention", "/synthetic/retention", 600), provenance.PolicyStatus().Revision);
        provenance.PutWorkerProfile(new("readers", "synthetic", "retention", "/synthetic/retention", 600), provenance.PolicyStatus().Revision);
        provenance.BindWorkerSession("a", "writers", provenance.PolicyStatus().Revision); provenance.BindWorkerSession("b", "readers", provenance.PolicyStatus().Revision);
        provenance.SetProfileCeiling("writers", "readers", true, provenance.PolicyStatus().Revision);
        var authority = provenance.RequestConnections(new("retained-admission", "a", ["b"], clock.GetUtcNow().AddSeconds(10).ToUnixTimeSeconds(), provenance.PolicyStatus().Revision));
        provenance.DecideConnection(authority.Id, authority.Fingerprint, authority.PolicyRevision, true);
        var admitted = provenance.Send("a", new("b", "retained-proof", "managed source"));
        var admissionLease = provenance.ReadInbox("b").Single(); provenance.Acknowledge("b", admitted.MessageId, admissionLease.LeaseReceipt);
        clock.Advance(TimeSpan.FromDays(2)); provenance.MaintainPayloads(retainDays: 1, apply: true);
        Check(Raw(provenancePath, "SELECT count(*) FROM messages WHERE authority_request_id='retained-admission' AND original_recipient='b' AND body='' AND payload_scrubbed_at IS NOT NULL") == 1,
            "scrubbing retains immutable admission approval and original recipient provenance");
        provenance.RegisterSession(new("successor", "synthetic", "retention", "/synthetic/retention", QueueStore.HashToken(Token("successor")), clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()));
        Check(provenance.Handover("b", "successor") == 0, "handover cannot revive or move scrubbed terminal work");
        provenance.RevokeConnection(authority.Id);
        Check(provenance.Status("a", admitted.MessageId).Processed, "later approval revocation cannot falsify a durable processed receipt after scrubbing");
        Denied(() => queue.MaintainPayloads(retainDays: 0, apply: true), "invalid_argument", "zero retention is rejected");
        Denied(() => queue.MaintainPayloads(limit: 1001, apply: true), "invalid_argument", "oversized maintenance batch is rejected");
        var output = new StringWriter(); var error = new StringWriter();
        Check(OperatorCli.Run([path, "payload-maintenance", "--retain-days", "1", "--limit", "1"], output, error, clock: clock) == 0
            && !JsonDocument.Parse(output.ToString()).RootElement.GetProperty("applied").GetBoolean(), "operator command previews unless apply is explicit");
        output.GetStringBuilder().Clear();
        Check(OperatorCli.Run([path, "retention"], output, error, clock: clock) == 0
            && !output.ToString().Contains(original, StringComparison.Ordinal), "storage diagnostics expose counts rather than source content");
    }

    private static long Raw(string path, string sql)
    {
        using var db = new SqliteConnection($"Data Source={path}"); db.Open(); using var command = db.CreateCommand();
        command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar());
    }
}
