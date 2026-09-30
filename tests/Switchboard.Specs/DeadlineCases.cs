using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class DeadlineCases
{
    public static void Run(Action<bool, string> check, string root)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow); var path = Path.Combine(root, "absolute-deadlines.db");
        var store = new QueueStore(path, clock);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        foreach (var id in new[] { "a", "b" }) store.RegisterSession(new(id, "synthetic", "deadlines", "/synthetic/deadlines", QueueStore.HashToken("synthetic-deadline-" + id), now + 7200));
        store.SetRoute("a", "b", true);
        void Check(bool condition, string label) => check(condition, "deadline: " + label);
        void Denied(SendRequest request, string code, string label)
        {
            try { store.Send("a", request); } catch (SwitchboardException e) when (e.Code == code) { Check(true, label); return; }
            throw new Exception("Expected " + code + ": " + label);
        }
        var legacy = new SendRequest("b", "legacy", "unchanged fingerprint");
        var oldShape = JsonSerializer.Serialize(new { legacy.Recipient, legacy.DedupeKey, legacy.Body, legacy.ParentMessageId, legacy.TtlSeconds });
        Check(JsonSerializer.Serialize(legacy) == oldShape, "omitted absolute deadline preserves exact legacy request serialization");
        var oldReceipt = store.Send("a", legacy);
        using (var db = new SqliteConnection($"Data Source={path}"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE messages SET fingerprint=$hash WHERE id=$id";
            cmd.Parameters.AddWithValue("$hash", QueueStore.HashToken(oldShape)); cmd.Parameters.AddWithValue("$id", oldReceipt.MessageId); cmd.ExecuteNonQuery();
        }
        store = new(path, clock);
        Check(store.Send("a", legacy with { ExpiresAt = null }).MessageId == oldReceipt.MessageId, "pre-upgrade retained fingerprint accepts omitted or explicit null after restart");
        var early = store.Send("a", new("b", "early", "early deadline", TtlSeconds: 3600, ExpiresAt: now + 100));
        Check(store.InspectMessages(messageId: early.MessageId).Single().ExpiresAt == now + 100, "absolute deadline clamps the relative TTL");
        var relative = store.Send("a", new("b", "relative", "shorter relative TTL", TtlSeconds: 50, ExpiresAt: now + 1000));
        Check(store.InspectMessages(messageId: relative.MessageId).Single().ExpiresAt == now + 50, "relative TTL still caps a later absolute deadline");
        var frozen = new SendRequest("b", "prepared", "prepared but never sent", TtlSeconds: 600, ExpiresAt: now + 120);
        clock.Advance(TimeSpan.FromSeconds(90));
        var delayed = store.Send("a", frozen);
        Check(store.InspectMessages(messageId: delayed.MessageId).Single().ExpiresAt == now + 120, "delayed first send cannot extend a durable producer deadline");
        Denied(frozen with { ExpiresAt = now + 121 }, "dedupe_conflict", "changing the deadline under a reused key conflicts");
        clock.Advance(TimeSpan.FromSeconds(31)); store = new(path, clock);
        Check(store.Send("a", frozen).Duplicate && store.Send("a", frozen).MessageId == delayed.MessageId, "accepted duplicate receipt remains recoverable after its deadline and restart");
        Check(store.Status("a", delayed.MessageId).State == "expired" && store.ReadInbox("b").All(m => m.MessageId != delayed.MessageId), "expired absolute deadline prevents later inbox delivery");
        Denied(frozen with { DedupeKey = "never-accepted" }, "deadline_exceeded", "a never-accepted prepared send fails after its deadline");
        Check(store.InspectMessages(limit: 100).Count == 4, "late first send creates no retained message or dedupe record");
        Denied(frozen with { DedupeKey = "zero", ExpiresAt = 0 }, "invalid_argument", "nonpositive absolute timestamps are invalid");
        store.SetRoute("a", "b", false);
        Denied(frozen, "route_denied", "expired duplicate receipt still checks current authorization");
    }
}
