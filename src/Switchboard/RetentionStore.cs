using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record RetentionOverview(long RetainedMessages, int RetainedRecordLimit, long RemainingRecordCapacity,
    long ActiveMessages, long RecoverableDeadLetters, long TerminalPayloads, long ScrubbedMessages);
public sealed record PayloadMaintenanceResult(bool Applied, int RetainDays, long ExpiresBefore, int BatchLimit,
    long EligibleMessages, int SelectedMessages, long SelectedPayloadBytes, int ScrubbedMessages,
    RetentionOverview Storage, bool PhysicalErasure = false);
public sealed record RetiredConversationSelection(string ConversationId, int Messages, long EventRows, long LastExpiresAt);
public sealed record RetiredConversationMaintenanceResult(bool Applied, int RetainDays, long ExpiresBefore, int MessageBatchLimit,
    int EventBatchLimit, long EligibleConversations, IReadOnlyList<RetiredConversationSelection> Selected,
    int RemovedMessages, int RemovedEvents, RetentionOverview Storage, bool SessionTombstonesRetained = true, bool PhysicalErasure = false);

/// <summary>Trusted local retention only. Keeps admission, dedupe, lease and conversation metadata.</summary>
public sealed partial class QueueStore
{
    public RetentionOverview RetentionStatus()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        var result = RetentionStatus(db, tx, Now); tx.Commit(); return result;
    }
    private RetentionOverview RetentionStatus(SqliteConnection db, SqliteTransaction tx, long now)
    {
        var total = Scalar<long>(db, tx, "SELECT count(*) FROM messages");
        var retainedLimit = (int)Math.Min(_limits.MaxStoredMessages, CapacityBound(db,tx,"retainedMessages",_limits.MaxStoredMessages));
        return new(total, retainedLimit, Math.Max(0, retainedLimit - total),
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE state IN ('pending','leased') AND expires_at>$now", ("$now", now)),
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE state='dead' AND expires_at>$now", ("$now", now)),
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE payload_scrubbed_at IS NULL AND (state IN ('processed','expired','revoked') OR expires_at<=$now)", ("$now", now)),
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE payload_scrubbed_at IS NOT NULL"));
    }

    /// <summary>
    /// Preview by default. Apply clears only payloads whose original deadline is at least retainDays
    /// old. Metadata remains, so this saves logical payload storage without freeing retained row slots.
    /// It makes no claim about WAL/free-page/backup copies or recipient-held copies.
    /// </summary>
    public PayloadMaintenanceResult MaintainPayloads(int retainDays = 7, int limit = 100, bool apply = false)
    {
        if (retainDays is < 1 or > 365 || limit is < 1 or > 1000)
            throw new SwitchboardException("invalid_argument", "Retention must be 1..365 days and the batch limit 1..1000");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: !apply);
        var now = Now; var cutoff = checked(now - retainDays * 86400L);
        // Preview does not even persist incidental expiry/route changes. The original deadline alone
        // proves these rows cannot be delivered or newly ACKed; application classifies expiry first.
        if (apply) Expire(db, tx);
        var eligible = Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE payload_scrubbed_at IS NULL AND expires_at<=$cutoff AND state IN ('pending','leased','dead','processed','expired','revoked')", ("$cutoff", cutoff));
        var selected = new List<string>(); long bytes = 0;
        using (var command = Command(db, tx, "SELECT id,length(CAST(body AS BLOB)) FROM messages WHERE payload_scrubbed_at IS NULL AND expires_at<=$cutoff AND state IN ('pending','leased','dead','processed','expired','revoked') ORDER BY expires_at,id LIMIT $limit",
                   ("$cutoff", cutoff), ("$limit", limit)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) { selected.Add(reader.GetString(0)); bytes += reader.GetInt64(1); }
        var scrubbed = 0;
        if (apply)
        {
            foreach (var id in selected)
                scrubbed += Run(db, tx, "UPDATE messages SET body='',payload_scrubbed_at=$now WHERE id=$id AND payload_scrubbed_at IS NULL AND expires_at<=$cutoff AND state IN ('processed','expired','revoked')",
                    ("$id", id), ("$now", now), ("$cutoff", cutoff));
            if (scrubbed != selected.Count) throw new SwitchboardException("retention_state_changed", "Retention selection was not terminal; no payload changes were committed");
            if (scrubbed > 0) Audit(db, tx, "operator.payloads_scrubbed", "database", $"original_expiry_before={cutoff}; messages={scrubbed}; logical_bytes={bytes}; metadata retained");
        }
        var result = new PayloadMaintenanceResult(apply, retainDays, cutoff, limit, eligible, selected.Count, bytes, scrubbed,
            RetentionStatus(db, tx, now));
        tx.Commit(); return result;
    }

    /// <summary>
    /// Preview-first compaction of whole retired conversations only. Every participating session
    /// must be irreversibly closed/revoked, never merely expired. Session/token tombstones remain,
    /// so removed dedupe, parent-budget and ACK records cannot become reachable authority again.
    /// </summary>
    public RetiredConversationMaintenanceResult PruneRetiredConversations(int retainDays = 7, int limit = 100, bool apply = false)
    {
        if (retainDays is < 1 or > 365 || limit is < 1 or > 1000)
            throw new SwitchboardException("invalid_argument", "Retention must be 1..365 days and the message batch limit 1..1000");
        const int eventLimit = 10000;
        using var db = Open(); using var tx = db.BeginTransaction(deferred: !apply);
        var now = Now; var cutoff = checked(now - retainDays * 86400L);
        var selected = new List<RetiredConversationSelection>();
        long eligible = 0; var messages = 0; long events = 0;
        using (var command = Command(db, tx, """
            SELECT m.conversation_id,count(*),max(m.expires_at),
              (SELECT count(*) FROM outbox o JOIN messages e ON e.id=o.message_id WHERE e.conversation_id=m.conversation_id)
            FROM messages m GROUP BY m.conversation_id
            HAVING max(m.expires_at)<=$cutoff
              AND sum(CASE WHEN m.state IN ('pending','leased','dead','processed','expired','revoked') THEN 0 ELSE 1 END)=0
              AND EXISTS(SELECT 1 FROM messages root WHERE root.id=m.conversation_id AND root.conversation_id=m.conversation_id)
              AND NOT EXISTS(
                SELECT 1 FROM messages member
                LEFT JOIN sessions sender ON sender.id=member.sender
                LEFT JOIN sessions recipient ON recipient.id=member.recipient
                LEFT JOIN sessions original ON original.id=member.original_recipient
                WHERE member.conversation_id=m.conversation_id AND
                  (sender.id IS NULL OR (sender.revoked=0 AND sender.closed=0)
                   OR recipient.id IS NULL OR (recipient.revoked=0 AND recipient.closed=0)
                   OR original.id IS NULL OR (original.revoked=0 AND original.closed=0)))
              AND NOT EXISTS(
                SELECT 1 FROM messages outside JOIN messages inside ON outside.parent_id=inside.id
                WHERE inside.conversation_id=m.conversation_id AND outside.conversation_id<>m.conversation_id)
            ORDER BY max(m.expires_at),m.conversation_id
            """, ("$cutoff", cutoff)))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        {
            eligible++;
            var count = reader.GetInt64(1); var eventCount = reader.GetInt64(3);
            // Never split a conversation or turn a large callback history into an unbounded write.
            if (count > limit - messages || eventCount > eventLimit - events) continue;
            selected.Add(new(reader.GetString(0), (int)count, eventCount, reader.GetInt64(2)));
            messages += (int)count; events += eventCount;
        }
        var removedMessages = 0; var removedEvents = 0;
        if (apply)
        {
            foreach (var conversation in selected)
            {
                // This operation does not run global expiry/route maintenance. Only rows already
                // selected under the closed/revoked whole-conversation proof may be changed.
                Run(db, tx, "UPDATE messages SET state='expired',lease_receipt=NULL,lease_until=NULL WHERE conversation_id=$id AND expires_at<=$cutoff AND state IN ('pending','leased','dead')",
                    ("$id", conversation.ConversationId), ("$cutoff", cutoff));
                if (Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE conversation_id=$id AND state NOT IN ('processed','expired','revoked')", ("$id", conversation.ConversationId)) != 0)
                    throw new SwitchboardException("retention_state_changed", "Conversation was not terminal; no records were removed");
                removedEvents += Run(db, tx, "DELETE FROM outbox WHERE message_id IN (SELECT id FROM messages WHERE conversation_id=$id)", ("$id", conversation.ConversationId));
                removedMessages += Run(db, tx, "DELETE FROM messages WHERE conversation_id=$id", ("$id", conversation.ConversationId));
            }
            if (removedMessages != messages || removedEvents != events)
                throw new SwitchboardException("retention_state_changed", "Conversation selection changed; no records were removed");
            if (removedMessages > 0) Audit(db, tx, "operator.retired_conversations_pruned", "database",
                $"original_expiry_before={cutoff}; conversations={selected.Count}; messages={removedMessages}; events={removedEvents}; closed/revoked session and credential tombstones retained");
        }
        var result = new RetiredConversationMaintenanceResult(apply, retainDays, cutoff, limit, eventLimit, eligible,
            selected, removedMessages, removedEvents, RetentionStatus(db, tx, now));
        tx.Commit(); return result;
    }
}
