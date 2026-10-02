using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record ExpiredSessionSelection(SessionView Session, int EstimatedLogicalRows);
public sealed record ExpiredSessionRetirement(bool Applied, int ExpiredForHours, long ExpiresAtOrBefore,
    int SessionLimit, int ScanLimit, int LogicalRowBudget, int ScannedSessions, int BlockedByWork,
    int SkippedByBudget, IReadOnlyList<ExpiredSessionSelection> Selected, int RetiredSessions,
    string? NextCursor, bool MessagesUnchanged = true, bool IdentityTombstonesRetained = true);

public sealed partial class QueueStore
{
    /// <summary>Explicit local maintenance, never a manager tool. Preview is read-only. Only expired,
    /// still-open identities with no unprocessed direct or delegated work can become terminal.</summary>
    public ExpiredSessionRetirement RetireExpiredSessions(int expiredForHours = 24, int limit = 50, bool apply = false, string? afterSessionId = null)
    {
        const int scanLimit = 1000, rowBudget = 1000, workScanLimit = 100000;
        if (expiredForHours is < 1 or > 8760 || limit is < 1 or > 100)
            throw new SwitchboardException("invalid_argument", "Choose 1..8760 expired hours and 1..100 sessions");
        if (afterSessionId is not null) ValidId(afterSessionId, "session cursor");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: !apply);
        var cutoff = Now - expiredForHours * 3600L; long afterExpiry = 0;
        if (afterSessionId is not null)
        {
            if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id", ("$id", afterSessionId)) != 1)
                throw new SwitchboardException("invalid_argument", "Unknown session cursor");
            afterExpiry = Scalar<long>(db, tx, "SELECT expires_at FROM sessions WHERE id=$id", ("$id", afterSessionId));
        }
        var protectedSessions = new HashSet<string>(StringComparer.Ordinal); var workRows = 0;
        using (var command = Command(db, tx, """
            SELECT m.sender,m.recipient,m.original_recipient,g.session_id FROM messages m
            LEFT JOIN connection_requests r ON r.id=m.authority_request_id LEFT JOIN manager_scopes g ON g.id=r.scope_id
            WHERE m.state IN ('pending','leased','dead') LIMIT $limit
            """, ("$limit", workScanLimit + 1)))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        {
            if (++workRows > workScanLimit)
                throw new SwitchboardException("retirement_capacity", "Unprocessed work exceeds the bounded inspection limit; complete existing expiry/retention processing first");
            for (var i = 0; i < 4; i++) if (!reader.IsDBNull(i)) protectedSessions.Add(reader.GetString(i));
        }
        var candidates = new List<SessionView>();
        using (var command = Command(db, tx, """
            SELECT id,harness,project,workspace,expires_at FROM sessions
            WHERE revoked=0 AND closed=0 AND expires_at<=$cutoff
              AND ($after IS NULL OR expires_at>$expiry OR (expires_at=$expiry AND id>$after))
            ORDER BY expires_at,id LIMIT $limit
            """, ("$cutoff", cutoff), ("$after", afterSessionId), ("$expiry", afterExpiry), ("$limit", scanLimit)))
        using (var reader = command.ExecuteReader()) while (reader.Read())
            candidates.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), "expired"));
        var selected = new List<ExpiredSessionSelection>(); var scanned = 0; var blocked = 0; var skipped = 0; var rows = 0;
        SessionView? last = null;
        foreach (var candidate in candidates)
        {
            scanned++; last = candidate;
            if (protectedSessions.Contains(candidate.Id)) { blocked++; continue; }
            var footprint = RetirementFootprint(db, tx, candidate.Id, rowBudget + 1);
            if (rows + footprint > rowBudget) { skipped++; continue; }
            selected.Add(new(candidate, footprint)); rows += footprint;
            if (selected.Count == limit) break;
        }
        string? next = last is not null && Scalar<long>(db, tx, """
            SELECT EXISTS(SELECT 1 FROM sessions WHERE revoked=0 AND closed=0 AND expires_at<=$cutoff
              AND (expires_at>$expiry OR (expires_at=$expiry AND id>$id)))
            """, ("$cutoff", cutoff), ("$expiry", last.ExpiresAt), ("$id", last.Id)) == 1 ? last.Id : null;
        if (apply)
            foreach (var entry in selected)
            {
                RevokeCore(db, tx, entry.Session.Id);
                Audit(db, tx, "operator.expired_session_retired", entry.Session.Id,
                    $"credential_expiry={entry.Session.ExpiresAt}; expired_hours={expiredForHours}; no unprocessed work; identity tombstone retained");
            }
        tx.Commit();
        return new(apply, expiredForHours, cutoff, limit, scanLimit, rowBudget, scanned, blocked, skipped,
            selected, apply ? selected.Count : 0, next);
    }

    private static int RetirementFootprint(SqliteConnection db, SqliteTransaction tx, string session, int cap)
    {
        int Count(string table, string filter) => (int)Scalar<long>(db, tx,
            "SELECT count(*) FROM (SELECT 1 FROM " + table + " WHERE " + filter + " LIMIT $cap)", ("$id", session), ("$cap", cap));
        // Conservative logical-row estimate; duplicate roles overcount. Each subcount stops above
        // the whole budget. Internal SQLite/index writes are not represented as physical IO limits.
        var scopeRoutes = Count("managed_routes", "scope_id IN (SELECT id FROM manager_scopes WHERE session_id=$id)");
        return 2 + Count("manager_scopes", "session_id=$id") + Count("subscriptions", "owner=$id")
            + Count("routes", "sender=$id") + Count("routes", "recipient=$id")
            + Count("managed_routes", "sender=$id") + Count("managed_routes", "recipient=$id") + 2 * scopeRoutes;
    }
}
