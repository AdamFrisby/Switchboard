using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record SessionView(string Id, string Harness, string Project, string Workspace, long ExpiresAt, string Status, string? SuccessorId = null, long? ClosedAt = null);
public sealed record RouteView(string Sender, string Recipient);
public sealed record MessageView(string MessageId, string Sender, string Recipient, string OriginalRecipient,
    string State, int DeliveryAttempts, int CurrentBudgetAttempts, long CreatedAt, long ExpiresAt,
    string ConversationId, string? BlockedBy, string? Body,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? PayloadScrubbedAt = null);
public sealed record OperatorOverview(int ActiveSessions, int ExpiredSessions, int RevokedSessions,
    IReadOnlyDictionary<string, long> Messages, IReadOnlyDictionary<string, long> EventDeliveries, int ActiveSubscriptions, int ClosedSessions = 0);

/// <summary>Trusted local operator surface. Never exposed as MCP tools or HTTP administration.</summary>
public sealed partial class QueueStore
{
    public bool HasSessions()
    { using var db = Open(); return Scalar<long>(db, null, "SELECT count(*) FROM sessions") > 0; }

    public bool Bootstrap(OperatorPolicy policy)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (RegistryConfigured(db, tx)) return false;
        if (policy.Sessions is null || policy.Sessions.Length == 0 || policy.Routes is null)
            throw new SwitchboardException("invalid_policy", "Bootstrap requires sessions and an explicit routes array");
        foreach (var binding in policy.Sessions) RegisterSessionCore(db, tx, binding);
        foreach (var route in policy.Routes)
        {
            if (route is null) throw new SwitchboardException("invalid_policy", "Missing route binding");
            ValidId(route.Sender, "route sender"); ValidId(route.Recipient, "route recipient");
            Active(db, tx, route.Sender); Active(db, tx, route.Recipient);
            Run(db, tx, "INSERT OR IGNORE INTO routes VALUES($s,$r)", ("$s", route.Sender), ("$r", route.Recipient));
            Audit(db, tx, "route.allowed", route.Sender, route.Recipient);
        }
        foreach (var revoked in policy.Revoke ?? []) { ValidId(revoked, "revoked session"); if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id", ("$id", revoked)) != 1) throw new SwitchboardException("invalid_policy", "Revocation references an unknown session"); if (RevokeCore(db, tx, revoked)) Audit(db, tx, "session.revoked", revoked, "bootstrap"); }
        Audit(db, tx, "operator.bootstrap", "database", $"sessions={policy.Sessions.Length}; routes={policy.Routes.Length}");
        tx.Commit(); return true;
    }

    public IReadOnlyList<SessionView> ListSessions()
    {
        using var db = Open(); using var command = Command(db, null, "SELECT id,harness,project,workspace,expires_at,revoked,closed,successor_id,closed_at FROM sessions ORDER BY project,id");
        using var reader = command.ExecuteReader(); var sessions = new List<SessionView>();
        while (reader.Read()) sessions.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
            reader.GetInt32(5) == 1 ? "revoked" : reader.GetInt32(6) == 1 ? "closed" : reader.GetInt64(4) <= Now ? "expired" : "active",
            reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt64(8)));
        return sessions;
    }
    public IReadOnlyList<RouteView> ListRoutes()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); ExpireManagedRoutes(db, tx);
        using var command = Command(db, tx, "SELECT sender,recipient FROM routes ORDER BY sender,recipient");
        using var reader = command.ExecuteReader(); var routes = new List<RouteView>();
        while (reader.Read()) routes.Add(new(reader.GetString(0), reader.GetString(1)));
        reader.Close(); tx.Commit(); return routes;
    }
    public IReadOnlyList<MessageView> InspectMessages(string? recipient = null, string? state = null, int limit = 20, bool includeBody = false, string? messageId = null, string? beforeMessageId = null)
    {
        if (limit is < 1 or > 100) throw new SwitchboardException("invalid_argument", "Inspection limit must be 1..100");
        if (state is not null && state is not ("pending" or "leased" or "processed" or "expired" or "dead" or "revoked"))
            throw new SwitchboardException("invalid_argument", "Unknown message state");
        if (messageId is not null && beforeMessageId is not null) throw new SwitchboardException("invalid_argument", "Choose exact message ID or pagination cursor, not both");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        long beforeCreatedAt = 0;
        if (beforeMessageId is not null)
        {
            if (Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE id=$id", ("$id", beforeMessageId)) != 1)
                throw new SwitchboardException("invalid_argument", "Unknown message cursor");
            beforeCreatedAt = Scalar<long>(db, tx, "SELECT created_at FROM messages WHERE id=$id", ("$id", beforeMessageId));
        }
        using var command = Command(db, tx, """
            SELECT m.id,m.sender,m.recipient,m.original_recipient,m.state,m.delivery_attempts,m.attempts,m.created_at,m.expires_at,m.conversation_id,
              CASE WHEN m.state NOT IN ('pending','leased','dead') THEN NULL
                WHEN s.revoked=1 OR (s.closed=0 AND s.expires_at<=$now) OR (s.closed=1 AND (s.closed_at IS NULL OR s.closed_at>=s.expires_at)) THEN 'sender_unavailable'
                WHEN d.revoked=1 OR d.closed=1 OR d.expires_at<=$now THEN 'recipient_unavailable'
                WHEN r.sender IS NULL THEN 'route_denied' ELSE NULL END,
              CASE WHEN $body=1 AND m.payload_scrubbed_at IS NULL THEN m.body ELSE NULL END,m.payload_scrubbed_at
            FROM messages m JOIN sessions s ON s.id=m.sender JOIN sessions d ON d.id=m.recipient
            LEFT JOIN routes r ON r.sender=m.sender AND r.recipient=m.recipient
            WHERE ($recipient IS NULL OR m.recipient=$recipient) AND ($state IS NULL OR m.state=$state)
              AND ($message IS NULL OR m.id=$message)
              AND ($before IS NULL OR m.created_at<$before_created OR (m.created_at=$before_created AND m.id<$before))
            ORDER BY m.created_at DESC,m.id DESC LIMIT $limit
            """, ("$now", Now), ("$body", includeBody ? 1 : 0), ("$recipient", recipient), ("$state", state), ("$limit", limit), ("$message", messageId), ("$before", beforeMessageId), ("$before_created", beforeCreatedAt));
        using var reader = command.ExecuteReader(); var messages = new List<MessageView>();
        while (reader.Read()) messages.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
            reader.GetInt32(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetInt64(12)));
        reader.Close(); tx.Commit(); return messages;
    }
    public OperatorOverview Overview()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        var messages = Counts(db, tx, "SELECT state,count(*) FROM messages GROUP BY state");
        var events = Counts(db, tx, "SELECT state,count(*) FROM outbox GROUP BY state");
        var overview = new OperatorOverview(
            (int)Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE revoked=0 AND closed=0 AND expires_at>$now", ("$now", Now)),
            (int)Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE revoked=0 AND closed=0 AND expires_at<=$now", ("$now", Now)),
            (int)Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE revoked=1"), messages, events,
            ActiveSubscriptionCount(db, tx),
            (int)Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE revoked=0 AND closed=1"));
        tx.Commit(); return overview;
    }
    private int ActiveSubscriptionCount(SqliteConnection db, SqliteTransaction tx)
    {
        var candidates = new List<(string Owner, string Event, string? Scope)>();
        using (var command = Command(db, tx, """
            SELECT u.owner,u.event_name,u.scope_id FROM subscriptions u JOIN sessions s ON s.id=u.owner
            WHERE u.active=1 AND u.expires_at>$now AND s.revoked=0 AND s.closed=0 AND s.expires_at>$now
            """, ("$now", Now)))
        using (var reader = command.ExecuteReader()) while (reader.Read())
            candidates.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        var scopes = new Dictionary<(string Owner, string Scope), bool>(); var count = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.Event == EventsEndpoint.EventName && candidate.Scope is null) { count++; continue; }
            if (candidate.Event != EventsEndpoint.ApprovalEventName || candidate.Scope is null) continue;
            var key = (candidate.Owner, candidate.Scope);
            if (!scopes.TryGetValue(key, out var available))
            {
                // Same write transaction and authority checker as the Events path. Cache only
                // within this snapshot so multiple URLs do not repeat identical scope validation.
                try { _ = RequireManager(db, tx, candidate.Owner, candidate.Scope); available = true; }
                catch (SwitchboardException error) when (error.Code is "management_denied" or "unauthorized") { available = false; }
                scopes.Add(key, available);
            }
            if (available) count++;
        }
        return count;
    }
    private static Dictionary<string, long> Counts(SqliteConnection db, SqliteTransaction tx, string sql)
    {
        using var command = Command(db, tx, sql); using var reader = command.ExecuteReader(); var result = new Dictionary<string, long>();
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetInt64(1));
        return result;
    }
    public void RequeueDeadLetter(string messageId)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Expire(db, tx);
        string sender, recipient; int budget;
        using (var command = Command(db, tx, "SELECT sender,recipient,attempts FROM messages WHERE id=$id AND state='dead' AND expires_at>$now", ("$id", messageId), ("$now", Now)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new SwitchboardException("not_retryable", "Only unexpired dead letters may be requeued; expired/revoked work needs a new authorized request");
            sender = reader.GetString(0); recipient = reader.GetString(1); budget = reader.GetInt32(2);
        }
        Route(db, tx, sender, recipient, accepted: true);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE recipient=$recipient AND state IN ('pending','leased')", ("$recipient", recipient)) >= _limits.InboxCapacity ||
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE state IN ('pending','leased')") >= _limits.GlobalCapacity)
            throw new SwitchboardException("backpressure", "Queue capacity reached");
        Run(db, tx, "UPDATE messages SET state='pending',attempts=0,lease_receipt=NULL,lease_until=NULL WHERE id=$id", ("$id", messageId));
        EnqueueEvents(db, tx, messageId, recipient, Now, reissue: true);
        Audit(db, tx, "operator.deadletter_requeued", messageId, $"prior_budget_attempts={budget}; original message ID, expiry and cumulative attempts preserved");
        tx.Commit();
    }
}

public sealed record RecipientView(string Id, string Harness, string Project);
public sealed record SessionInfo(SessionView Session, IReadOnlyList<RecipientView> Recipients)
{
    public Dictionary<string,string> FriendlyNames { get; init; } = new(StringComparer.Ordinal);
}
public sealed partial class QueueStore
{
    public SessionInfo DescribeSession(string session)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, session);
        ExpireManagedRoutes(db, tx);
        SessionView current;
        using (var command = Command(db, tx, "SELECT id,harness,project,workspace,expires_at FROM sessions WHERE id=$id", ("$id", session)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new SwitchboardException("unauthorized", "Session unavailable");
            current = new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), "active");
        }
        var recipients = new List<RecipientView>();
        using (var command = Command(db, tx, "SELECT s.id,s.harness,s.project FROM routes r JOIN sessions s ON s.id=r.recipient WHERE r.sender=$id AND s.revoked=0 AND s.closed=0 AND s.expires_at>$now ORDER BY s.id", ("$id", session), ("$now", Now)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) recipients.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        var info = new SessionInfo(current, recipients);
        using (var cmd = Command(db, tx, """
            SELECT n.session_id,n.name FROM friendly_names n JOIN sessions s ON s.id=n.session_id
            WHERE s.revoked=0 AND s.closed=0 AND s.expires_at>$now
            AND (s.id=$id OR s.id IN (SELECT recipient FROM routes WHERE sender=$id))
            """, ("$id", session), ("$now", Now)))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) info.FriendlyNames.Add(reader.GetString(0), reader.GetString(1));
        tx.Commit(); return info;
    }

    public object SetFriendlyName(string session, string name)
    {
        if (name is null || name.Length > 256 || name.Any(char.IsControl))
            throw new SwitchboardException("invalid_argument", "Invalid display name");
        var value = name.Normalize().Trim();
        if ((name.Length != 0 && value.Length == 0) || value.EnumerateRunes().Count() > 64 ||
            value.EnumerateRunes().Any(r => !(System.Text.Rune.IsLetterOrDigit(r) ||
                System.Text.Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.NonSpacingMark
                    or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.OtherSymbol ||
                " ._-/:()+#&'–—".Contains(r.ToString(), StringComparison.Ordinal))))
            throw new SwitchboardException("invalid_argument", "Use up to 64 visible characters or an empty string to clear");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        Active(db, tx, session);
        var old = Scalar<string>(db, tx, "SELECT name FROM friendly_names WHERE session_id=$id", ("$id", session));
        if ((old ?? "") != value)
        {
            if (value.Length == 0) Run(db, tx, "DELETE FROM friendly_names WHERE session_id=$id", ("$id", session));
            else Run(db, tx, "INSERT INTO friendly_names VALUES($id,$name) ON CONFLICT(session_id) DO UPDATE SET name=excluded.name", ("$id",session), ("$name",value));
            Audit(db,tx,"session.display_name",session,value.Length == 0 ? "cleared" : "updated");
        }
        tx.Commit(); return new { session, friendlyName = value.Length == 0 ? null : value };
    }
}
