using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record RetentionOverview(long RetainedMessages, int RetainedRecordLimit, long RemainingRecordCapacity,
    long ActiveMessages, long RecoverableDeadLetters, long TerminalPayloads, long ScrubbedMessages);
public sealed record PayloadMaintenanceResult(bool Applied, int RetainDays, long ExpiresBefore, int BatchLimit,
    long EligibleMessages, int SelectedMessages, long SelectedPayloadBytes, int ScrubbedMessages,
    RetentionOverview Storage, bool PhysicalErasure = false);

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
        return new(total, _limits.MaxStoredMessages, Math.Max(0, _limits.MaxStoredMessages - total),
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
}
