using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record Subscription(string Id, string Owner, string CallbackUrl, string Secret,
    string? PreviousSecret, long RotationUntil, long ExpiresAt);
public sealed record EventDelivery(string Id, string SubscriptionId, string Owner, string MessageId,
    string CallbackUrl, string Secret, string? PreviousSecret, long RotationUntil, string Body,
    string LeaseReceipt, int Attempts, long SubscriptionRevision);

public sealed partial class QueueStore
{
    private static void InitializeEvents(SqliteConnection db)
    {
        Run(db, null, """
        CREATE TABLE IF NOT EXISTS subscriptions(
          id TEXT PRIMARY KEY, owner TEXT NOT NULL REFERENCES sessions(id), callback_url TEXT NOT NULL,
          secret TEXT NOT NULL, previous_secret TEXT, rotation_until INTEGER NOT NULL DEFAULT 0,
          expires_at INTEGER NOT NULL, active INTEGER NOT NULL DEFAULT 1, revision INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE IF NOT EXISTS outbox(
          id TEXT PRIMARY KEY, subscription_id TEXT NOT NULL REFERENCES subscriptions(id),
          message_id TEXT NOT NULL REFERENCES messages(id), body TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'pending',
          attempts INTEGER NOT NULL DEFAULT 0, next_attempt INTEGER NOT NULL, lease_receipt TEXT,
          lease_until INTEGER, last_status INTEGER, UNIQUE(subscription_id,message_id));
        CREATE INDEX IF NOT EXISTS due_events ON outbox(state,next_attempt);
        """);
        // Additive migration from the first prototype, serialized across simultaneous process starts.
        using var tx = db.BeginTransaction(deferred: false);
        var hasRevision = false;
        using (var cmd = Command(db, tx, "PRAGMA table_info(subscriptions)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) hasRevision |= reader.GetString(1) == "revision";
        if (!hasRevision) Run(db, tx, "ALTER TABLE subscriptions ADD COLUMN revision INTEGER NOT NULL DEFAULT 1");
        tx.Commit();
    }
    public static string SubscriptionId(string owner, string callbackUrl) =>
        "sub_" + Hash(JsonSerializer.Serialize(new { owner, callbackUrl, name = "inbox.message_available" }));
    public string SaveVerifiedSubscription(string owner, string url, string secret, long expiresAt, SecretProtector protector)
    {
        var id = SubscriptionId(owner, url);
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, owner);
        if (expiresAt <= Now || expiresAt > Now + 86400) throw new SwitchboardException("invalid_argument", "Subscription expiry out of bounds");
        var count = Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND active=1 AND expires_at>$now AND id<>$id", ("$o", owner), ("$now", Now), ("$id", id));
        if (Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND id<>$id", ("$o", owner), ("$id", id)) >= 64)
            throw new SwitchboardException("backpressure", "Maximum 64 retained callback identities per session");
        if (count >= 4) throw new SwitchboardException("backpressure", "Maximum four callbacks per session");
        string? previous = null; long rotationUntil = 0;
        using (var cmd = Command(db, tx, "SELECT secret,previous_secret,rotation_until FROM subscriptions WHERE id=$id AND active=1 AND expires_at>$now", ("$id", id), ("$now", Now)))
        {
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                var old = reader.GetString(0);
                if (protector.Unprotect(old, id) != secret) { previous = old; rotationUntil = Now + 300; }
                else if (!reader.IsDBNull(1) && reader.GetInt64(2) > Now) { previous = reader.GetString(1); rotationUntil = reader.GetInt64(2); }
            }
        }
        Run(db, tx, """
            INSERT INTO subscriptions(id,owner,callback_url,secret,previous_secret,rotation_until,expires_at)
            VALUES($id,$o,$url,$secret,$previous,$rotation,$expires)
            ON CONFLICT(id) DO UPDATE SET secret=excluded.secret,previous_secret=excluded.previous_secret,
            rotation_until=excluded.rotation_until,expires_at=excluded.expires_at,active=1,revision=subscriptions.revision+1
            """, ("$id", id), ("$o", owner), ("$url", url), ("$secret", protector.Protect(secret, id)), ("$previous", previous), ("$rotation", rotationUntil), ("$expires", expiresAt));
        Audit(db, tx, "subscription.verified", id, owner); tx.Commit(); return id;
    }
    public void Unsubscribe(string owner, string url)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, owner);
        var id = SubscriptionId(owner, url);
        Run(db, tx, "UPDATE subscriptions SET active=0 WHERE id=$id AND owner=$o; UPDATE outbox SET state='cancelled',lease_receipt=NULL WHERE subscription_id=$id AND state IN ('pending','leased')", ("$id", id), ("$o", owner));
        Audit(db, tx, "subscription.stopped", id, owner); tx.Commit();
    }
    private void EnqueueEvents(SqliteConnection db, SqliteTransaction tx, string messageId, string recipient, long timestamp, bool reissue = false)
    {
        var subscriptions = new List<string>();
        using (var cmd = Command(db, tx, "SELECT id FROM subscriptions WHERE owner=$o AND active=1 AND expires_at>$now", ("$o", recipient), ("$now", Now)))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) subscriptions.Add(reader.GetString(0));
        foreach (var subscription in subscriptions)
        {
            var id = "evt_" + (reissue ? Guid.NewGuid().ToString("N") : Hash(messageId + ":" + subscription));
            if (reissue)
            {
                var previous = Scalar<string>(db, tx, "SELECT id FROM outbox WHERE subscription_id=$sub AND message_id=$msg", ("$sub", subscription), ("$msg", messageId));
                if (previous is not null) Audit(db, tx, "event.superseded", previous, $"new_event={id}; message={messageId}");
            }
            var body = JsonSerializer.Serialize(new { eventId = id, name = "inbox.message_available",
                timestamp = DateTimeOffset.FromUnixTimeSeconds(timestamp).ToString("O"),
                data = new { message_id = messageId, session_id = recipient }, cursor = (string?)null });
            Run(db, tx, "INSERT INTO outbox(id,subscription_id,message_id,body,next_attempt) VALUES($id,$sub,$msg,$body,$now)" +
                (reissue ? " ON CONFLICT(subscription_id,message_id) DO UPDATE SET id=excluded.id,body=excluded.body,state='pending',attempts=0,next_attempt=excluded.next_attempt,lease_receipt=NULL,lease_until=NULL,last_status=NULL" : ""),
                ("$id", id), ("$sub", subscription), ("$msg", messageId), ("$body", body), ("$now", Now));
            if (reissue) Audit(db, tx, "event.reissued", id, messageId);
        }
    }
    public EventDelivery? ClaimEvent(SecretProtector protector)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        Run(db, tx, """
            UPDATE outbox SET state='cancelled',lease_receipt=NULL WHERE state IN ('pending','leased') AND (
              NOT EXISTS(SELECT 1 FROM subscriptions s JOIN sessions a ON a.id=s.owner
                WHERE s.id=outbox.subscription_id AND s.active=1 AND s.expires_at>$now AND a.revoked=0 AND a.closed=0 AND a.expires_at>$now)
              OR NOT EXISTS(SELECT 1 FROM messages m JOIN routes r ON r.sender=m.sender AND r.recipient=m.recipient
                JOIN sessions a ON a.id=m.sender WHERE m.id=outbox.message_id AND m.state IN ('pending','leased')
                AND a.revoked=0 AND ((a.closed=1 AND a.closed_at<a.expires_at) OR (a.closed=0 AND a.expires_at>$now)) AND m.recipient=(SELECT owner FROM subscriptions WHERE id=outbox.subscription_id)));
            UPDATE outbox SET state='dead' WHERE state='leased' AND lease_until<=$now AND attempts>=8;
            """, ("$now", Now));
        EventDelivery? delivery = null;
        using (var cmd = Command(db, tx, """
            SELECT o.id,s.id,s.owner,o.message_id,s.callback_url,s.secret,s.previous_secret,s.rotation_until,o.body,o.attempts,s.revision
            FROM outbox o JOIN subscriptions s ON s.id=o.subscription_id JOIN messages m ON m.id=o.message_id
            WHERE ((o.state='pending' AND o.next_attempt<=$now) OR (o.state='leased' AND o.lease_until<=$now))
            AND o.attempts<8 AND m.recipient=s.owner ORDER BY o.next_attempt,o.id LIMIT 1
            """, ("$now", Now)))
        using (var reader = cmd.ExecuteReader()) if (reader.Read())
        {
            var sub = reader.GetString(1);
            delivery = new(reader.GetString(0), sub, reader.GetString(2), reader.GetString(3), reader.GetString(4),
                protector.Unprotect(reader.GetString(5), sub), reader.IsDBNull(6) ? null : protector.Unprotect(reader.GetString(6), sub),
                reader.GetInt64(7), reader.GetString(8), Guid.NewGuid().ToString("N"), reader.GetInt32(9) + 1, reader.GetInt64(10));
        }
        if (delivery is not null) Run(db, tx, "UPDATE outbox SET state='leased',attempts=attempts+1,lease_receipt=$lease,lease_until=$until WHERE id=$id", ("$lease", delivery.LeaseReceipt), ("$until", Now + 30), ("$id", delivery.Id));
        tx.Commit(); return delivery;
    }
    public void CompleteEvent(EventDelivery delivery, WebhookOutcome outcome)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var current = Scalar<long>(db, tx, "SELECT count(*) FROM outbox WHERE id=$id AND state='leased' AND lease_receipt=$lease", ("$id", delivery.Id), ("$lease", delivery.LeaseReceipt));
        if (current == 0) return;
        var state = outcome.Accepted ? "received" : outcome.Retryable && delivery.Attempts < 8 ? "pending" : "dead";
        Run(db, tx, "UPDATE outbox SET state=$state,next_attempt=$next,last_status=$status,lease_receipt=NULL WHERE id=$id", ("$state", state),
            ("$next", Now + Math.Min(300, 1 << delivery.Attempts)), ("$status", outcome.Status), ("$id", delivery.Id));
        if (outcome.Status == 410) Run(db, tx, "UPDATE subscriptions SET active=0 WHERE id=$id AND revision=$revision", ("$id", delivery.SubscriptionId), ("$revision", delivery.SubscriptionRevision));
        Audit(db, tx, "event." + state, delivery.Id, $"status={outcome.Status}; attempt={delivery.Attempts}"); tx.Commit();
    }
    public string EventState(string eventId)
    { using var db = Open(); return Scalar<string>(db, null, "SELECT state FROM outbox WHERE id=$id", ("$id", eventId)) ?? "missing"; }
}
