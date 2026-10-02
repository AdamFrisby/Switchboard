using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed partial class QueueStore
{
    public long ApprovalSubscriptionCeiling(string session, string scopeId)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var expires = RequireManager(db, tx, session, scopeId).ExpiresAt; tx.Commit(); return expires;
    }

    private bool ApprovalEventEligible(SqliteConnection db, SqliteTransaction tx, string owner, string scopeId, string requestId)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM connection_requests WHERE id=$id AND state='pending' AND expires_at>$now AND policy_revision=$revision",
            ("$id", requestId), ("$now", Now), ("$revision", Revision(db, tx))) != 1) return false;
        try
        {
            var scope = RequireManager(db, tx, owner, scopeId);
            var frozen = Frozen(db, tx, requestId);
            RequireConnectionScope(db, tx, frozen, scope);
            return frozen.Request.ExpiresAt <= scope.ExpiresAt && frozen.Request.ExpiresAt <= Now + scope.MaxRouteSeconds;
        }
        catch (SwitchboardException error) when (error.Code is not ("policy_clock_rollback" or "backpressure" or "capacity_accounting_invalid")) { return false; }
        // A temporary clock rollback pauses delivery. It must not permanently cancel a wake that
        // remains valid after recovery. SQLite/storage failures also propagate without retirement.
    }

    private void AddApprovalEvent(SqliteConnection db, SqliteTransaction tx, string subscription, string owner, string scopeId, string requestId)
    {
        if (!ApprovalEventEligible(db, tx, owner, scopeId, requestId)) return;
        var id = "evt_" + Hash("approval:" + requestId + ":" + subscription);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM outbox WHERE id=$id", ("$id", id)) != 0) return;
        // A retained notification cap is independent of message capacity. Full storage refuses the
        // atomic request/subscription admission; no accepted request silently loses its wake.
        if (Scalar<long>(db, tx, "SELECT count(*) FROM outbox WHERE approval_request_id IS NOT NULL") >= CapacityBound(db,tx,"retainedApprovalEvents",65536))
            throw new SwitchboardException("backpressure", "Approval notification retention capacity reached");
        var body = JsonSerializer.Serialize(new { eventId = id, name = EventsEndpoint.ApprovalEventName,
            timestamp = DateTimeOffset.FromUnixTimeSeconds(Now).ToString("O"),
            data = new { request_id = requestId, scope_id = scopeId, session_id = owner }, cursor = (string?)null });
        Run(db, tx, "INSERT INTO outbox(id,subscription_id,approval_request_id,body,next_attempt) VALUES($id,$sub,$request,$body,$now)",
            ("$id", id), ("$sub", subscription), ("$request", requestId), ("$body", body), ("$now", Now));
    }

    private void SeedApprovalEvents(SqliteConnection db, SqliteTransaction tx, string subscription, string owner, string scopeId)
    {
        var requests = new List<string>();
        using (var command = Command(db, tx, "SELECT id FROM connection_requests WHERE state='pending' AND expires_at>$now ORDER BY id", ("$now", Now)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) requests.Add(reader.GetString(0));
        foreach (var request in requests) AddApprovalEvent(db, tx, subscription, owner, scopeId, request);
    }

    private void EnqueueApprovalEvents(SqliteConnection db, SqliteTransaction tx, string requestId)
    {
        var subscriptions = new List<(string Id, string Owner, string Scope)>();
        using (var command = Command(db, tx, "SELECT id,owner,scope_id FROM subscriptions WHERE event_name='approval.request_available' AND active=1 AND expires_at>$now", ("$now", Now)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) subscriptions.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        foreach (var subscription in subscriptions) AddApprovalEvent(db, tx, subscription.Id, subscription.Owner, subscription.Scope, requestId);
    }

    private bool EventEligible(SqliteConnection db, SqliteTransaction tx, string eventId)
    {
        string owner, name; string? scope, message, approval;
        using (var command = Command(db, tx, """
            SELECT s.owner,s.event_name,s.scope_id,o.message_id,o.approval_request_id FROM outbox o
            JOIN subscriptions s ON s.id=o.subscription_id JOIN sessions a ON a.id=s.owner
            WHERE o.id=$id AND s.active=1 AND s.expires_at>$now AND a.revoked=0 AND a.closed=0 AND a.expires_at>$now
            """, ("$id", eventId), ("$now", Now)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return false;
            owner = reader.GetString(0); name = reader.GetString(1); scope = reader.IsDBNull(2) ? null : reader.GetString(2);
            message = reader.IsDBNull(3) ? null : reader.GetString(3); approval = reader.IsDBNull(4) ? null : reader.GetString(4);
        }
        if (name == EventsEndpoint.ApprovalEventName)
            return message is null && approval is not null && scope is not null && ApprovalEventEligible(db, tx, owner, scope, approval);
        return name == EventsEndpoint.EventName && approval is null && message is not null && scope is null &&
            Scalar<long>(db, tx, """
                SELECT count(*) FROM messages m JOIN routes r ON r.sender=m.sender AND r.recipient=m.recipient
                JOIN sessions a ON a.id=m.sender WHERE m.id=$id AND m.recipient=$owner AND m.state IN ('pending','leased') AND m.expires_at>$now
                AND a.revoked=0 AND ((a.closed=1 AND a.closed_at<a.expires_at) OR (a.closed=0 AND a.expires_at>$now))
                """, ("$id", message), ("$owner", owner), ("$now", Now)) == 1;
    }

    /// <summary>Final local authority/lease fence before worker dispatch. It cannot make an external HTTP send atomic with a later revocation.</summary>
    public bool RevalidateEvent(EventDelivery delivery)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM outbox WHERE id=$id AND state='leased' AND lease_receipt=$receipt AND lease_until>$now",
            ("$id", delivery.Id), ("$receipt", delivery.LeaseReceipt), ("$now", Now)) != 1) { tx.Commit(); return false; }
        if (!EventEligible(db, tx, delivery.Id))
        {
            Run(db, tx, "UPDATE outbox SET state='cancelled',lease_receipt=NULL,lease_until=NULL WHERE id=$id", ("$id", delivery.Id));
            tx.Commit(); return false;
        }
        if (Scalar<long>(db, tx, "SELECT revision FROM subscriptions WHERE id=$id", ("$id", delivery.SubscriptionId)) != delivery.SubscriptionRevision)
        {
            Run(db, tx, "UPDATE outbox SET state='pending',next_attempt=$now,lease_receipt=NULL,lease_until=NULL WHERE id=$id", ("$id", delivery.Id), ("$now", Now));
            tx.Commit(); return false; // Reclaim current callback secret/revision without resetting attempts or event ID.
        }
        tx.Commit(); return true;
    }
}
