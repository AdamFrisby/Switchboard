using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

/// <summary>One SQLite transaction owns each state transition. No network I/O inside transactions.</summary>
public sealed partial class QueueStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _clock;
    private readonly QueueLimits _limits;
    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();
    public QueueStore(string databasePath, TimeProvider? clock = null, QueueLimits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || databasePath == ":memory:" || databasePath.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new SwitchboardException("invalid_database", "Use an on-disk database path; memory and URI modes are not supported");
        var fullPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullPath))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try { using var created = new FileStream(fullPath, options); }
            catch (IOException) when (File.Exists(fullPath)) { /* Another broker initialized this exact path first. */ }
        }
        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath, Pooling = false,
            ForeignKeys = true, DefaultTimeout = 10 }.ToString();
        _clock = clock ?? TimeProvider.System;
        _limits = limits ?? new();
        using var db = Open();
        RejectSnapshot(db);
        Run(db, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
        Run(db, null, """
            CREATE TABLE IF NOT EXISTS sessions(
              id TEXT PRIMARY KEY, harness TEXT NOT NULL, project TEXT NOT NULL, workspace TEXT NOT NULL,
              token_hash TEXT NOT NULL UNIQUE, expires_at INTEGER NOT NULL, revoked INTEGER NOT NULL DEFAULT 0,
              closed INTEGER NOT NULL DEFAULT 0, successor_id TEXT REFERENCES sessions(id), closed_at INTEGER);
            CREATE TABLE IF NOT EXISTS friendly_names(
              session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS routes(
              sender TEXT NOT NULL REFERENCES sessions(id), recipient TEXT NOT NULL REFERENCES sessions(id),
              PRIMARY KEY(sender,recipient));
            CREATE TABLE IF NOT EXISTS messages(
              id TEXT PRIMARY KEY, sender TEXT NOT NULL REFERENCES sessions(id), recipient TEXT NOT NULL REFERENCES sessions(id),
              original_recipient TEXT NOT NULL, dedupe_key TEXT NOT NULL, fingerprint TEXT NOT NULL, body TEXT NOT NULL,
              conversation_id TEXT NOT NULL, parent_id TEXT, hop INTEGER NOT NULL, created_at INTEGER NOT NULL,
              expires_at INTEGER NOT NULL, state TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0, delivery_attempts INTEGER NOT NULL DEFAULT 0,
              lease_receipt TEXT, lease_until INTEGER, authority_request_id TEXT, payload_scrubbed_at INTEGER, UNIQUE(sender,dedupe_key));
            CREATE INDEX IF NOT EXISTS inbox ON messages(recipient,state,created_at);
            CREATE INDEX IF NOT EXISTS conversations ON messages(conversation_id);
            CREATE TABLE IF NOT EXISTS audit(
              sequence INTEGER PRIMARY KEY AUTOINCREMENT, at INTEGER NOT NULL, action TEXT NOT NULL,
              subject TEXT NOT NULL, detail TEXT NOT NULL);
            """);
        using var migration = db.BeginTransaction(deferred: false);
        var capacityInitialized = ValidateExistingCapacityBeforeMigration(db, migration, Now);
        var hasTotalAttempts = false;
        using (var cmd = Command(db, migration, "PRAGMA table_info(messages)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) hasTotalAttempts |= reader.GetString(1) == "delivery_attempts";
        if (!hasTotalAttempts)
        {
            Run(db, migration, "ALTER TABLE messages ADD COLUMN delivery_attempts INTEGER NOT NULL DEFAULT 0; UPDATE messages SET delivery_attempts=attempts");
        }
        var hasAuthority = false; var hasScrubMarker = false;
        using (var cmd = Command(db, migration, "PRAGMA table_info(messages)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read())
        { hasAuthority |= reader.GetString(1) == "authority_request_id"; hasScrubMarker |= reader.GetString(1) == "payload_scrubbed_at"; }
        if (!hasAuthority) Run(db, migration, "ALTER TABLE messages ADD COLUMN authority_request_id TEXT");
        if (!hasScrubMarker) Run(db, migration, "ALTER TABLE messages ADD COLUMN payload_scrubbed_at INTEGER");
        Run(db, migration, "CREATE INDEX IF NOT EXISTS message_authority ON messages(authority_request_id) WHERE authority_request_id IS NOT NULL");
        Run(db, migration, "CREATE INDEX IF NOT EXISTS payload_retention ON messages(expires_at,id) WHERE payload_scrubbed_at IS NULL");
        Run(db, migration, "CREATE INDEX IF NOT EXISTS message_parents ON messages(parent_id) WHERE parent_id IS NOT NULL");
        var sessionColumns = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Command(db, migration, "PRAGMA table_info(sessions)"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) sessionColumns.Add(reader.GetString(1));
        if (!sessionColumns.Contains("closed")) Run(db, migration, "ALTER TABLE sessions ADD COLUMN closed INTEGER NOT NULL DEFAULT 0");
        if (!sessionColumns.Contains("successor_id")) Run(db, migration, "ALTER TABLE sessions ADD COLUMN successor_id TEXT REFERENCES sessions(id)");
        if (!sessionColumns.Contains("closed_at")) Run(db, migration, "ALTER TABLE sessions ADD COLUMN closed_at INTEGER");
        InitializeApprovals(db, migration);
        InitializeEvents(db, migration);
        InitializeRecovery(db, migration);
        if (!capacityInitialized) InitializeCapacity(db, migration, Now);
        Run(db, migration, """
            CREATE INDEX IF NOT EXISTS unprocessed_participants ON messages(sender,recipient,original_recipient,authority_request_id)
              WHERE state IN ('pending','leased','dead');
            CREATE INDEX IF NOT EXISTS expired_sessions ON sessions(expires_at,id) WHERE revoked=0 AND closed=0;
            CREATE INDEX IF NOT EXISTS route_recipients ON routes(recipient);
            CREATE INDEX IF NOT EXISTS subscription_owners ON subscriptions(owner);
            """);
        migration.Commit();
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        Run(db, null, "PRAGMA synchronous=FULL;");
        return db;
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.Transaction = tx;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    private static int Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    {
        try { using var cmd = Command(db, tx, sql, p); return cmd.ExecuteNonQuery(); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19 && error.Message.Contains("switchboard_capacity_limit", StringComparison.Ordinal))
        { throw new SwitchboardException("backpressure", "Configured operational capacity reached; the transaction was not committed"); }
        catch (SqliteException error) when (error.SqliteErrorCode == 19 && error.Message.Contains("switchboard_capacity_accounting_invalid", StringComparison.Ordinal))
        { throw CapacityInvalid(); }
    }
    private static T? Scalar<T>(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    { using var cmd = Command(db, tx, sql, p); var v = cmd.ExecuteScalar(); return v is null or DBNull ? default : (T)Convert.ChangeType(v, typeof(T)); }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string HashToken(string token) => Hash(token);
    private static void ValidId(string value, string field)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl)) throw new SwitchboardException("invalid_argument", $"Invalid {field}"); }
    private void Audit(SqliteConnection db, SqliteTransaction tx, string action, string subject, string detail) =>
        Run(db, tx, "INSERT INTO audit(at,action,subject,detail) VALUES($now,$action,$subject,$detail)",
            ("$now", Now), ("$action", action), ("$subject", subject), ("$detail", detail));
    private void Active(SqliteConnection db, SqliteTransaction? tx, string session)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id AND revoked=0 AND closed=0 AND expires_at>$now", ("$id", session), ("$now", Now)) != 1)
            throw new SwitchboardException("unauthorized", "Session is unavailable or expired");
    }
    private void AcceptedSender(SqliteConnection db, SqliteTransaction? tx, string sender)
    {
        // Closing disables the credential, not an already accepted message's separate deadline.
        // Explicit security revocation always wins. This is never used to authorize new Send.
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id AND revoked=0 AND ((closed=1 AND closed_at<expires_at) OR (closed=0 AND expires_at>$now))",
            ("$id", sender), ("$now", Now)) != 1)
            throw new SwitchboardException("unauthorized", "Accepted message sender is unavailable or revoked");
    }
    private void Route(SqliteConnection db, SqliteTransaction tx, string sender, string recipient, bool accepted = false)
    {
        ExpireManagedRoutes(db, tx);
        if (accepted) AcceptedSender(db, tx, sender); else Active(db, tx, sender);
        Active(db, tx, recipient);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM routes WHERE sender=$s AND recipient=$r", ("$s", sender), ("$r", recipient)) != 1)
            throw new SwitchboardException("route_denied", "This exact session route is not allowed");
    }
    public string Authenticate(string token)
    {
        if (token.Length is < 24 or > 512) throw new SwitchboardException("unauthorized", "Invalid session credential");
        using var db = Open();
        return Scalar<string>(db, null, "SELECT id FROM sessions WHERE token_hash=$hash AND revoked=0 AND closed=0 AND expires_at>$now",
            ("$hash", HashToken(token)), ("$now", Now)) ?? throw new SwitchboardException("unauthorized", "Invalid session credential");
    }
    internal string? RejectedCredentialState(string token)
    {
        if (token.Length is < 24 or > 512) return null;
        using var db = Open();
        return Scalar<string>(db, null, "SELECT CASE WHEN revoked=1 THEN 'revoked' WHEN closed=1 THEN 'closed' ELSE NULL END FROM sessions WHERE token_hash=$hash",
            ("$hash", HashToken(token)));
    }
    // Trusted operator/runner surface ONLY. Never exposed as model-callable tools.
    public void RegisterSession(SessionBinding binding)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        RegisterSessionCore(db, tx, binding); tx.Commit();
    }
    private void RegisterSessionCore(SqliteConnection db, SqliteTransaction tx, SessionBinding binding, bool persistent = false)
    {
        if (!persistent && binding?.ExpiresAt == OperatorPersistent) throw new SwitchboardException("invalid_binding", "Reserved local operator deadline");
        if (binding is null) throw new SwitchboardException("invalid_binding", "Missing session binding");
        ValidId(binding.Id, "session ID"); ValidId(binding.Harness, "harness"); ValidId(binding.Project, "project");
        if (string.IsNullOrWhiteSpace(binding.Workspace) || binding.Workspace.Length > 4096 || binding.Workspace.Any(char.IsControl))
            throw new SwitchboardException("invalid_binding", "Invalid trusted workspace reference");
        if (string.IsNullOrWhiteSpace(binding.TokenHash) || binding.TokenHash.Length != 64 || !binding.TokenHash.All(Uri.IsHexDigit))
            throw new SwitchboardException("invalid_binding", "Require an existing credential hash");
        using var existing = Command(db, tx, "SELECT harness,project,workspace,token_hash,expires_at FROM sessions WHERE id=$id", ("$id", binding.Id));
        using (var reader = existing.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(0) != binding.Harness || reader.GetString(1) != binding.Project || reader.GetString(2) != binding.Workspace ||
                    reader.GetString(3) != binding.TokenHash.ToUpperInvariant() || reader.GetInt64(4) != binding.ExpiresAt)
                    throw new SwitchboardException("immutable_binding", "Session IDs cannot be rebound or renewed; register a successor");
                return;
            }
        }
        if (binding.ExpiresAt <= Now) throw new SwitchboardException("invalid_binding", "New sessions require a future expiration");
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE token_hash=$hash", ("$hash", binding.TokenHash.ToUpperInvariant())) != 0)
            throw new SwitchboardException("credential_reused", "Each session needs its own credential");
        Run(db, tx, "INSERT INTO sessions(id,harness,project,workspace,token_hash,expires_at) VALUES($id,$h,$p,$w,$t,$e)",
            ("$id", binding.Id), ("$h", binding.Harness), ("$p", binding.Project), ("$w", binding.Workspace), ("$t", binding.TokenHash.ToUpperInvariant()), ("$e", binding.ExpiresAt));
        Audit(db, tx, "session.registered", binding.Id, $"{binding.Harness}/{binding.Project}/{binding.Workspace}");
    }
    public void SetRoute(string sender, string recipient, bool allow)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (allow) { AcceptedSender(db, tx, sender); Active(db, tx, recipient); }
        if (!allow && Scalar<long>(db, tx, "SELECT (SELECT count(*) FROM routes WHERE sender=$s AND recipient=$r) + (SELECT count(*) FROM managed_routes WHERE sender=$s AND recipient=$r)",
            ("$s", sender), ("$r", recipient)) == 0) { tx.Commit(); return; }
        // An explicit owner decision replaces managed ownership; later manager revocation cannot
        // remove an independently owner-approved route. Existing message deadlines stay frozen.
        Run(db, tx, "DELETE FROM managed_routes WHERE sender=$s AND recipient=$r", ("$s", sender), ("$r", recipient));
        Run(db, tx, allow ? "INSERT OR IGNORE INTO routes VALUES($s,$r)" : "DELETE FROM routes WHERE sender=$s AND recipient=$r", ("$s", sender), ("$r", recipient));
        Audit(db, tx, allow ? "route.allowed" : "route.denied", sender, recipient); tx.Commit();
    }
    public void Revoke(string session)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (RevokeCore(db, tx, session)) Audit(db, tx, "session.revoked", session, ""); tx.Commit();
    }
    private bool RevokeCore(SqliteConnection db, SqliteTransaction tx, string session)
    {
        // A terminal identity cannot acquire fresh sessions, scopes or routes. Keep the first
        // containment transition auditable without growing storage on repeated/unknown no-ops.
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id AND revoked=0", ("$id", session)) == 0) return false;
        CancelApprovalMessages(db, tx, "scope_id IN (SELECT id FROM manager_scopes WHERE session_id=$manager)", ("$manager", session));
        RemoveManagedRoutes(db, tx, "scope_id IN (SELECT id FROM manager_scopes WHERE session_id=$manager)", ("$manager", session));
        Run(db, tx, "UPDATE manager_scopes SET revoked=1 WHERE session_id=$id; DELETE FROM managed_routes WHERE sender=$id OR recipient=$id", ("$id", session));
        Run(db, tx, "UPDATE sessions SET revoked=1 WHERE id=$id; DELETE FROM routes WHERE sender=$id OR recipient=$id; UPDATE messages SET state='revoked',lease_receipt=NULL WHERE (sender=$id OR recipient=$id) AND state IN ('pending','leased'); UPDATE subscriptions SET active=0 WHERE owner=$id;", ("$id", session));
        return true;
    }
    public void CloseSession(string session)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        CloseCore(db, tx, session); tx.Commit();
    }
    private void CloseCore(SqliteConnection db, SqliteTransaction tx, string session, bool inboxOnlyRecovery = false)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id", ("$id", session)) != 1)
            throw new SwitchboardException("not_found", "Unknown session");
        // Capture the authority decision once under the write transaction. Closing an already
        // expired active sender must not revive its accepted outgoing messages. Explicit handover
        // may close it for inbox recovery, but that late timestamp never qualifies outgoing work.
        var closedAt = Now;
        if (!inboxOnlyRecovery && Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id AND revoked=0 AND closed=0 AND expires_at<=$now", ("$id", session), ("$now", closedAt)) != 0)
            throw new SwitchboardException("session_expired", "Session expired before normal closure; use explicit handover only to recover its eligible inbox. Outgoing authority cannot be restored.");
        // A late successful process exit cannot clear revocation or restore cancelled rows/routes.
        if (Run(db, tx, "UPDATE sessions SET closed=1,closed_at=$at WHERE id=$id AND revoked=0 AND closed=0", ("$id", session), ("$at", closedAt)) == 0) return;
        Run(db, tx, """
            DELETE FROM routes WHERE recipient=$id;
            UPDATE subscriptions SET active=0 WHERE owner=$id;
            UPDATE outbox SET state='cancelled',lease_receipt=NULL WHERE subscription_id IN (SELECT id FROM subscriptions WHERE owner=$id) AND state IN ('pending','leased');
            UPDATE messages SET state=CASE WHEN attempts>=$max THEN 'dead' ELSE 'pending' END,lease_receipt=NULL,lease_until=NULL
              WHERE recipient=$id AND state='leased';
            """, ("$id", session), ("$max", _limits.MaxProcessingAttempts));
        Audit(db, tx, "session.closed", session, "credential disabled; outgoing remains subject to closure authority, original deadlines and routing checks");
    }
    public int Handover(string previous, string successor)
    {
        if (previous == successor) throw new SwitchboardException("invalid_handover", "Successor must be a different session");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions WHERE id=$id AND revoked=0", ("$id", previous)) != 1)
            throw new SwitchboardException("unauthorized", "A revoked or unknown predecessor cannot be handed over");
        var recorded = Scalar<string>(db, tx, "SELECT successor_id FROM sessions WHERE id=$id", ("$id", previous));
        if (recorded is not null)
        {
            if (recorded != successor) throw new SwitchboardException("handover_conflict", "Predecessor already has a different explicit successor");
            return 0;
        }
        Active(db, tx, successor);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM sessions a JOIN sessions b ON a.project=b.project AND a.workspace=b.workspace WHERE a.id=$a AND b.id=$b", ("$a", previous), ("$b", successor)) != 1)
            throw new SwitchboardException("invalid_handover", "Successor must be explicitly bound to the same project and workspace");
        var moved = Run(db, tx, "UPDATE messages SET recipient=$b,state=CASE WHEN attempts>=$max THEN 'dead' ELSE 'pending' END,lease_receipt=NULL,lease_until=NULL WHERE recipient=$a AND state IN ('pending','leased') AND expires_at>$now", ("$a", previous), ("$b", successor), ("$now", Now), ("$max", _limits.MaxProcessingAttempts));
        CloseCore(db, tx, previous, inboxOnlyRecovery: true);
        Run(db, tx, "UPDATE sessions SET successor_id=$b WHERE id=$a", ("$a", previous), ("$b", successor));
        Audit(db, tx, "session.handover", previous, $"{successor}; moved={moved}; routes not inherited; outgoing remains subject to closure authority and original deadlines"); tx.Commit(); return moved;
    }
    private void Expire(SqliteConnection db, SqliteTransaction tx)
    {
        Run(db, tx, "UPDATE messages SET state='expired',lease_receipt=NULL WHERE expires_at<=$now AND state IN ('pending','leased','dead'); UPDATE messages SET state='dead',lease_receipt=NULL WHERE attempts>=$max AND (state='pending' OR (state='leased' AND lease_until<=$now));", ("$now", Now), ("$max", _limits.MaxProcessingAttempts));
        ExpireManagedRoutes(db, tx);
    }
    public SendReceipt Send(string sender, SendRequest request)
    {
        ValidId(request.DedupeKey, "dedupe key");
        using var db=Open(); using var tx=db.BeginTransaction(deferred:false);
        var result=SendCore(db,tx,sender,request,false);
        tx.Commit();
        return result;
    }
    private SendReceipt SendCore(SqliteConnection db,SqliteTransaction tx,string sender,SendRequest request,bool grouped)
    {
        ValidId(request.Recipient, "recipient");
        if (string.IsNullOrEmpty(request.Body) || Encoding.UTF8.GetByteCount(request.Body) > _limits.MaxBodyBytes || request.TtlSeconds is < 1 or > 86400 || request.ExpiresAt is <= 0)
            throw new SwitchboardException("invalid_argument", "Body, TTL or absolute deadline exceeds bounds");
        Route(db, tx, sender, request.Recipient);
        if (!grouped && Scalar<long>(db,tx,"SELECT count(*) FROM sqlite_schema WHERE name='project_edges'")==1 &&
            Scalar<long>(db,tx,"SELECT count(*) FROM project_edges WHERE sender=$s AND recipient=$r",("$s",sender),("$r",request.Recipient))!=0)
            throw new SwitchboardException("route_denied","Use an explicit group recipient");
        var fingerprint = Hash(JsonSerializer.Serialize(request));
        using (var command = Command(db, tx, "SELECT id,conversation_id,fingerprint FROM messages WHERE sender=$s AND dedupe_key=$d", ("$s", sender), ("$d", request.DedupeKey)))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(2) != fingerprint) throw new SwitchboardException("dedupe_conflict", "Dedupe key reused with a different request");
                return new(reader.GetString(0), reader.GetString(1), true);
            }
        }
        var acceptedAt = Now;
        var authorityRequest = Scalar<string>(db, tx, "SELECT request_id FROM managed_routes WHERE sender=$s AND recipient=$r", ("$s", sender), ("$r", request.Recipient));
        var expiresAt = Math.Min(Math.Min(acceptedAt + request.TtlSeconds, request.ExpiresAt ?? long.MaxValue), ManagedRouteDeadline(db, tx, sender, request.Recipient));
        if (expiresAt <= acceptedAt)
            throw new SwitchboardException("deadline_exceeded", "The absolute message deadline passed before durable acceptance");
        Expire(db, tx);
        var id = "msg_" + Guid.NewGuid().ToString("N"); var conversation = id; var hop = 0;
        if (request.ParentMessageId is not null)
        {
            using var cmd = Command(db, tx, "SELECT conversation_id,hop FROM messages WHERE id=$p AND recipient=$s", ("$p", request.ParentMessageId), ("$s", sender));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new SwitchboardException("invalid_parent", "Parent must be a message addressed to this session");
            conversation = reader.GetString(0); hop = reader.GetInt32(1) + 1;
        }
        if (hop > _limits.MaxHops || Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE conversation_id=$c", ("$c", conversation)) >= _limits.ConversationBudget)
            throw new SwitchboardException("loop_budget", "Conversation budget exhausted");
        if (Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE sender=$s AND created_at>$since", ("$s", sender), ("$since", Now - 60)) >= _limits.MaxSendsPerMinute ||
            Scalar<long>(db, tx, "SELECT count(*) FROM messages") >= _limits.MaxStoredMessages ||
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE recipient=$r AND state IN ('pending','leased')", ("$r", request.Recipient)) >= _limits.InboxCapacity ||
            Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE state IN ('pending','leased')") >= _limits.GlobalCapacity)
            throw new SwitchboardException("backpressure", "Queue capacity reached; retry later with the same dedupe key");
        Run(db, tx, """
            INSERT INTO messages(id,sender,recipient,original_recipient,dedupe_key,fingerprint,body,conversation_id,parent_id,hop,created_at,expires_at,authority_request_id)
            VALUES($id,$s,$r,$r,$d,$f,$b,$c,$p,$hop,$now,$e,$authority)
            """, ("$id", id), ("$s", sender), ("$r", request.Recipient), ("$d", request.DedupeKey), ("$f", fingerprint), ("$b", request.Body),
            ("$c", conversation), ("$p", request.ParentMessageId), ("$hop", hop), ("$now", acceptedAt), ("$e", expiresAt), ("$authority", authorityRequest));
        EnqueueEvents(db, tx, id, request.Recipient, Now);
        Audit(db, tx, "message.accepted", id, $"{sender}->{request.Recipient}; approval={authorityRequest ?? "owner-direct"}");
        return new(id, conversation, false);
    }
    public IReadOnlyList<InboxMessage> ReadInbox(string recipient, int limit = 10) =>
        ClaimInbox(recipient, limit, null);

    public IReadOnlyList<InboxMessage> ReadMessage(string recipient, string messageId)
    {
        if (messageId is not { Length: 36 } || !messageId.StartsWith("msg_", StringComparison.Ordinal)
            || messageId.Skip(4).Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new SwitchboardException("invalid_argument", "Expected a canonical message ID");
        return ClaimInbox(recipient, 1, messageId);
    }

    private IReadOnlyList<InboxMessage> ClaimInbox(string recipient, int limit, string? messageId)
    {
        if (limit is < 1 or > 50) throw new SwitchboardException("invalid_argument", "Limit must be 1..50");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, recipient); Expire(db, tx);
        var messages = new List<InboxMessage>();
        using (var cmd = Command(db, tx, """
            SELECT m.id,m.sender,m.recipient,m.original_recipient,m.body,m.conversation_id,m.parent_id,m.hop,m.created_at,m.expires_at,m.delivery_attempts
            FROM messages m JOIN routes r ON r.sender=m.sender AND r.recipient=m.recipient
            JOIN sessions s ON s.id=m.sender AND s.revoked=0 AND ((s.closed=1 AND s.closed_at<s.expires_at) OR (s.closed=0 AND s.expires_at>$now))
            WHERE m.recipient=$r AND ($target IS NULL OR m.id=$target) AND (m.state='pending' OR (m.state='leased' AND m.lease_until<=$now))
            AND m.attempts<$max ORDER BY m.created_at,m.id LIMIT $limit
            """, ("$now", Now), ("$r", recipient), ("$target", messageId), ("$max", _limits.MaxProcessingAttempts), ("$limit", limit)))
        using (var reader = cmd.ExecuteReader()) while (reader.Read())
            messages.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7), reader.GetInt64(8), reader.GetInt64(9), Guid.NewGuid().ToString("N"), reader.GetInt32(10) + 1));
        foreach (var m in messages) Run(db, tx, "UPDATE messages SET state='leased',attempts=attempts+1,delivery_attempts=delivery_attempts+1,lease_receipt=$lease,lease_until=$until WHERE id=$id", ("$lease", m.LeaseReceipt), ("$until", Now + _limits.LeaseSeconds), ("$id", m.MessageId));
        tx.Commit(); return messages;
    }
    public void Acknowledge(string recipient, string messageId, string leaseReceipt)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, recipient);
        using var cmd = Command(db, tx, "SELECT sender,state,lease_receipt,lease_until,expires_at FROM messages WHERE id=$id AND recipient=$r", ("$id", messageId), ("$r", recipient));
        string sender, state, receipt; long until, expires;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) throw new SwitchboardException("not_found", "Message unavailable");
            sender = reader.GetString(0); state = reader.GetString(1); receipt = reader.IsDBNull(2) ? "" : reader.GetString(2);
            until = reader.IsDBNull(3) ? 0 : reader.GetInt64(3); expires = reader.GetInt64(4);
        }
        Route(db, tx, sender, recipient, accepted: true);
        if (receipt.Length == 0 || receipt != leaseReceipt) throw new SwitchboardException("stale_lease", "Lease receipt does not match");
        if (state == "processed") return; // Same receipt is idempotent after successful processing.
        if (state != "leased" || until <= Now || expires <= Now) throw new SwitchboardException("stale_lease", "Lease expired; read again");
        Run(db, tx, "UPDATE messages SET state='processed' WHERE id=$id", ("$id", messageId));
        Audit(db, tx, "message.processed", messageId, recipient); tx.Commit();
    }
    public MessageStatus Status(string sender, string messageId)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); Active(db, tx, sender); Expire(db, tx);
        using var cmd = Command(db, tx, "SELECT state,delivery_attempts FROM messages WHERE id=$id AND sender=$s", ("$id", messageId), ("$s", sender));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new SwitchboardException("not_found", "Message unavailable");
        var state = reader.GetString(0); var result = new MessageStatus(messageId, state, reader.GetInt32(1), state == "processed");
        reader.Close(); tx.Commit(); return result;
    }
}
