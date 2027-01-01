using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record Subscription(string Id, string Owner, string CallbackUrl, string Secret,
    string? PreviousSecret, long RotationUntil, long ExpiresAt);
public sealed record EventDelivery(string Id, string SubscriptionId, string Owner, string? MessageId,
    string CallbackUrl, string Secret, string? PreviousSecret, long RotationUntil, string Body,
    string LeaseReceipt, int Attempts, long SubscriptionRevision, string? ApprovalRequestId = null, string? ScopeId = null);

public sealed partial class QueueStore
{
    private static void InitializeEvents(SqliteConnection db, SqliteTransaction tx)
    {
        Run(db, tx, """
        CREATE TABLE IF NOT EXISTS subscriptions(
          id TEXT PRIMARY KEY, owner TEXT NOT NULL REFERENCES sessions(id), callback_url TEXT NOT NULL,
          secret TEXT NOT NULL, previous_secret TEXT, rotation_until INTEGER NOT NULL DEFAULT 0,
          expires_at INTEGER NOT NULL, active INTEGER NOT NULL DEFAULT 1, revision INTEGER NOT NULL DEFAULT 1,
          event_name TEXT NOT NULL DEFAULT 'inbox.message_available', scope_id TEXT);
        CREATE TABLE IF NOT EXISTS outbox(
          id TEXT PRIMARY KEY, subscription_id TEXT NOT NULL REFERENCES subscriptions(id),
          message_id TEXT REFERENCES messages(id), approval_request_id TEXT, body TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'pending',
          attempts INTEGER NOT NULL DEFAULT 0, next_attempt INTEGER NOT NULL, lease_receipt TEXT,
          lease_until INTEGER, last_status INTEGER, UNIQUE(subscription_id,message_id), UNIQUE(subscription_id,approval_request_id),
          CHECK((message_id IS NULL) <> (approval_request_id IS NULL)));
        """);
        // One write transaction preserves old message leases/IDs/receipts while adding a second
        // typed subject to the existing outbox. No synthetic message, route or second queue.
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Command(db, tx, "PRAGMA table_info(subscriptions)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) columns.Add(reader.GetString(1));
        if (!columns.Contains("revision")) Run(db, tx, "ALTER TABLE subscriptions ADD COLUMN revision INTEGER NOT NULL DEFAULT 1");
        if (!columns.Contains("event_name")) Run(db, tx, "ALTER TABLE subscriptions ADD COLUMN event_name TEXT NOT NULL DEFAULT 'inbox.message_available'");
        if (!columns.Contains("scope_id")) Run(db, tx, "ALTER TABLE subscriptions ADD COLUMN scope_id TEXT");
        var hasApproval = false;
        using (var cmd = Command(db, tx, "PRAGMA table_info(outbox)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) hasApproval |= reader.GetString(1) == "approval_request_id";
        if (!hasApproval) Run(db, tx, """
            ALTER TABLE outbox RENAME TO outbox_inbox_legacy;
            CREATE TABLE outbox(
              id TEXT PRIMARY KEY,subscription_id TEXT NOT NULL REFERENCES subscriptions(id),
              message_id TEXT REFERENCES messages(id),approval_request_id TEXT,body TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'pending',
              attempts INTEGER NOT NULL DEFAULT 0,next_attempt INTEGER NOT NULL,lease_receipt TEXT,lease_until INTEGER,last_status INTEGER,
              UNIQUE(subscription_id,message_id),UNIQUE(subscription_id,approval_request_id),
              CHECK((message_id IS NULL) <> (approval_request_id IS NULL)));
            INSERT INTO outbox(id,subscription_id,message_id,body,state,attempts,next_attempt,lease_receipt,lease_until,last_status)
              SELECT id,subscription_id,message_id,body,state,attempts,next_attempt,lease_receipt,lease_until,last_status FROM outbox_inbox_legacy;
            DROP TABLE outbox_inbox_legacy;
            """);
        Run(db, tx, "CREATE INDEX IF NOT EXISTS due_events ON outbox(state,next_attempt)");
        Run(db, tx, "CREATE INDEX IF NOT EXISTS message_events ON outbox(message_id) WHERE message_id IS NOT NULL");
    }
    public static string SubscriptionId(string owner, string callbackUrl) =>
        "sub_" + Hash(JsonSerializer.Serialize(new { owner, callbackUrl, name = "inbox.message_available" }));
    public static string ApprovalSubscriptionId(string owner, string callbackUrl, string scopeId) =>
        "sub_" + Hash(JsonSerializer.Serialize(new { owner, callbackUrl, name = "approval.request_available", scopeId }));
    public string SaveVerifiedSubscription(string owner, string url, string secret, long expiresAt, SecretProtector protector, string? scopeId = null)
    {
        return SaveSubscription(owner,url,secret,expiresAt,protector,scopeId,false);
    }
    internal void InstallLocalInbox(string owner,string directory,string secret)
    {
        var local=new LocalEventsTransport(directory);
        var urls=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(directory,"destinations.json")))!;
        SafeWebhookTransport.DecodeSecret(secret);
        if (!urls.TryGetValue(owner, out var url)) throw new SwitchboardException("callback_denied","Unknown local identity");
        local.Check(owner,EventsEndpoint.EventName,url);
        local.VerifyAsync(SubscriptionId(owner,url),url,secret,CancellationToken.None).GetAwaiter().GetResult();
        SaveSubscription(owner,url,secret,OperatorPersistent,local.Protector,null,true);
    }
    private string SaveSubscription(string owner,string url,string secret,long expiresAt,SecretProtector protector,string? scopeId,bool localOnly)
    {
        var id = scopeId is null ? SubscriptionId(owner, url) : ApprovalSubscriptionId(owner, url, scopeId);
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, owner);
        if (localOnly)
        {
            if (Scalar<long>(db,tx,"SELECT expires_at FROM sessions WHERE id=$s",("$s",owner))!=OperatorPersistent ||
                Scalar<long>(db,tx,"SELECT count(*) FROM subscriptions WHERE owner=$s",("$s",owner))!=0)
                throw new SwitchboardException("callback_denied","Requires a fresh trusted owner with no prior callback");
        }
        else if (expiresAt <= Now || expiresAt > Now + 86400) throw new SwitchboardException("invalid_argument", "Subscription expiry out of bounds");
        if (scopeId is not null && expiresAt > RequireManager(db, tx, owner, scopeId).ExpiresAt)
            throw new SwitchboardException("invalid_argument", "Subscription cannot outlive the delegated manager scope");
        var count = Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND active=1 AND expires_at>$now AND id<>$id", ("$o", owner), ("$now", Now), ("$id", id));
        if (Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND id<>$id", ("$o", owner), ("$id", id)) >= CapacityBound(db,tx,"retainedCallbacksPerSession",64))
            throw new SwitchboardException("backpressure", "Retained callback identities exceed this session's configured bound");
        if (count >= CapacityBound(db,tx,"activeCallbacksPerSession",4)) throw new SwitchboardException("backpressure", "Active callbacks exceed this session's configured bound");
        if (scopeId is null && Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND event_name='inbox.message_available' AND active=1 AND expires_at>$now AND id<>$id", ("$o", owner), ("$now", Now), ("$id", id)) >= CapacityBound(db,tx,"inboxFanout",4))
            throw new SwitchboardException("backpressure", "Inbox callback fan-out exceeds its configured bound");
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
            INSERT INTO subscriptions(id,owner,callback_url,secret,previous_secret,rotation_until,expires_at,event_name,scope_id)
            VALUES($id,$o,$url,$secret,$previous,$rotation,$expires,$event,$scope)
            ON CONFLICT(id) DO UPDATE SET secret=excluded.secret,previous_secret=excluded.previous_secret,
            rotation_until=excluded.rotation_until,expires_at=excluded.expires_at,active=1,revision=subscriptions.revision+1
            """, ("$id", id), ("$o", owner), ("$url", url), ("$secret", protector.Protect(secret, id)), ("$previous", previous), ("$rotation", rotationUntil), ("$expires", expiresAt),
            ("$event", scopeId is null ? EventsEndpoint.EventName : EventsEndpoint.ApprovalEventName), ("$scope", scopeId));
        if (scopeId is not null) SeedApprovalEvents(db, tx, id, owner, scopeId);
        Audit(db, tx, "subscription.verified", id, owner); tx.Commit(); return id;
    }
    public void Unsubscribe(string owner, string url, string? scopeId = null)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, owner);
        var id = scopeId is null ? SubscriptionId(owner, url) : ApprovalSubscriptionId(owner, url, scopeId);
        var changed = Run(db, tx, "UPDATE subscriptions SET active=0 WHERE id=$id AND owner=$o AND active<>0; UPDATE outbox SET state='cancelled',lease_receipt=NULL WHERE subscription_id=$id AND state IN ('pending','leased')", ("$id", id), ("$o", owner));
        if (changed > 0) Audit(db, tx, "subscription.stopped", id, owner); tx.Commit();
    }
    private void EnqueueEvents(SqliteConnection db, SqliteTransaction tx, string messageId, string recipient, long timestamp, bool reissue = false)
    {
        var subscriptions = new List<string>();
        using (var cmd = Command(db, tx, "SELECT id FROM subscriptions WHERE owner=$o AND event_name='inbox.message_available' AND active=1 AND expires_at>$now", ("$o", recipient), ("$now", Now)))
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
        => ClaimEvent(protector, out _);
    internal EventDelivery? ClaimEvent(SecretProtector protector, out bool moreDueWork)
    {
        moreDueWork = false;
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        Run(db, tx, "UPDATE outbox SET state='dead',lease_receipt=NULL WHERE ((state='leased' AND lease_until<=$now) OR state='pending') AND attempts>=8", ("$now", Now));
        var candidates = new List<string>();
        using (var command = Command(db, tx, """
            SELECT id FROM outbox WHERE ((state='pending' AND next_attempt<=$now) OR (state='leased' AND lease_until<=$now))
            AND attempts<8 ORDER BY next_attempt,id LIMIT 100
            """, ("$now", Now)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) candidates.Add(reader.GetString(0));
        foreach (var id in candidates)
        {
            if (!EventEligible(db, tx, id))
            {
                Run(db, tx, "UPDATE outbox SET state='cancelled',lease_receipt=NULL,lease_until=NULL WHERE id=$id", ("$id", id));
                continue;
            }
            EventDelivery delivery;
            using (var command = Command(db, tx, """
                SELECT o.id,s.id,s.owner,o.message_id,s.callback_url,s.secret,s.previous_secret,s.rotation_until,o.body,o.attempts,s.revision,o.approval_request_id,s.scope_id
                FROM outbox o JOIN subscriptions s ON s.id=o.subscription_id WHERE o.id=$id
                """, ("$id", id)))
            using (var reader = command.ExecuteReader())
            {
                reader.Read(); var sub = reader.GetString(1);
                delivery = new(reader.GetString(0), sub, reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
                    protector.Unprotect(reader.GetString(5), sub), reader.IsDBNull(6) ? null : protector.Unprotect(reader.GetString(6), sub),
                    reader.GetInt64(7), reader.GetString(8), Guid.NewGuid().ToString("N"), reader.GetInt32(9) + 1, reader.GetInt64(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetString(12));
            }
            Run(db, tx, "UPDATE outbox SET state='leased',attempts=attempts+1,lease_receipt=$lease,lease_until=$until WHERE id=$id",
                ("$lease", delivery.LeaseReceipt), ("$until", Now + 30), ("$id", delivery.Id));
            tx.Commit(); return delivery;
        }
        moreDueWork = candidates.Count == 100 && Scalar<long>(db, tx, """
            SELECT EXISTS(SELECT 1 FROM outbox WHERE ((state='pending' AND next_attempt<=$now) OR (state='leased' AND lease_until<=$now)) AND attempts<8)
            """, ("$now", Now)) == 1;
        tx.Commit(); return null;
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
