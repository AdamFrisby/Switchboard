using Microsoft.Data.Sqlite;

namespace Switchboard;

// EXPERIMENT ONLY. Copied into an ignored source export by prepare-capacity-prototype.py.
// This is not a supported schema, configuration format, migration or deployment preset.
public sealed partial class QueueStore
{
    private static readonly (string Name, long Limit, (string Table, string Expression)[] Parts)[] PrototypeMetrics =
    [
        ("sessions", 131072, [("sessions", "1")]),
        ("bindings", 65536, [("session_profiles", "1")]),
        ("scopes", 16384, [("manager_scopes", "1")]),
        ("requests", 32768, [("connection_requests", "1")]),
        ("messages", 100000, [("messages", "1")]),
        ("subscriptions", 262144, [("subscriptions", "1")]),
        ("outbox", 524288, [("outbox", "1")]),
        ("approval_events", 262144, [("outbox", "CASE WHEN @approval_request_id IS NULL THEN 0 ELSE 1 END")]),
        ("policy_bytes", 64L*1024*1024, [("worker_profiles", "length(CAST(@body AS BLOB))"), ("manager_scopes", "length(CAST(@body AS BLOB))"), ("connection_requests", "length(CAST(@body AS BLOB))")]),
        ("message_bytes", 1024L*1024*1024, [("messages", "length(CAST(@body AS BLOB))")]),
        ("event_bytes", 512L*1024*1024, [("outbox", "length(CAST(@body AS BLOB))"), ("subscriptions", "length(CAST(@callback_url || @secret || COALESCE(@previous_secret,'') AS BLOB))")]),
        // The hard reserve deliberately remains an unsolved production gate: repeated restrictive
        // no-ops can exhaust it. This experiment measures that failure rather than omitting audit.
        ("audit_bytes", 320L*1024*1024, [("audit", "24 + length(CAST(@action || @subject || @detail AS BLOB))")])
    ];

    // Trusted operator lookup only; never added to MCP tools or model discovery.
    public ConnectionApproval? PrototypeFindConnectionRequest(string requestId)
    {
        ValidId(requestId, "request ID");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        var found = Scalar<long>(db, tx, "SELECT count(*) FROM connection_requests WHERE id=$id", ("$id", requestId)) == 0
            ? null : Approval(db, tx, requestId);
        tx.Commit(); return found;
    }

    private static string PrototypeExpression(string expr, string prefix) => expr.Replace("@", prefix);
    private static void InitializePrototypeCapacity(SqliteConnection db, SqliteTransaction tx)
    {
        Run(db, tx, "CREATE TABLE IF NOT EXISTS prototype_usage(name TEXT PRIMARY KEY,used INTEGER NOT NULL CHECK(used>=0),ceiling INTEGER NOT NULL CHECK(ceiling>=0))");
        foreach (var metric in PrototypeMetrics)
        {
            var query = string.Join(" + ", metric.Parts.Select(p => $"(SELECT COALESCE(sum({PrototypeExpression(p.Expression, "")}),0) FROM {p.Table})"));
            var actual = Scalar<long>(db, tx, "SELECT " + query);
            var exists = Scalar<long>(db, tx, "SELECT count(*) FROM prototype_usage WHERE name=$name", ("$name", metric.Name)) != 0;
            if (exists && Scalar<long>(db, tx, "SELECT used FROM prototype_usage WHERE name=$name", ("$name", metric.Name)) != actual)
                throw new SwitchboardException("prototype_counter_mismatch", "Experimental accounting failed reconciliation");
            if (!exists) Run(db, tx, "INSERT INTO prototype_usage VALUES($name,$used,$cap)", ("$name", metric.Name), ("$used", actual), ("$cap", metric.Limit));
            foreach (var part in metric.Parts)
            {
                var newValue = PrototypeExpression(part.Expression, "NEW."); var oldValue = PrototypeExpression(part.Expression, "OLD.");
                foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
                {
                    var delta = operation == "INSERT" ? newValue : operation == "DELETE" ? "-(" + oldValue + ")" : "(" + newValue + ")-(" + oldValue + ")";
                    Run(db, tx, $"""
                        CREATE TRIGGER IF NOT EXISTS prototype_{metric.Name}_{part.Table}_{operation} AFTER {operation} ON {part.Table} BEGIN
                          UPDATE prototype_usage SET used=used+({delta}) WHERE name='{metric.Name}';
                          SELECT CASE WHEN ({delta})>0 AND (SELECT used>ceiling FROM prototype_usage WHERE name='{metric.Name}')
                            THEN RAISE(ABORT,'prototype_capacity:{metric.Name}') END;
                        END;
                        """);
                }
            }
        }
        foreach (var table in new[] { "sessions", "session_profiles", "manager_scopes", "connection_requests", "messages", "subscriptions", "routes" })
            Run(db, tx, $"""
                CREATE TRIGGER IF NOT EXISTS prototype_admission_{table} BEFORE INSERT ON {table} BEGIN
                  SELECT CASE WHEN (SELECT used FROM prototype_usage WHERE name='audit_bytes')>=268435456
                    THEN RAISE(ABORT,'prototype_capacity:audit_admission') END;
                END;
                """);
        Run(db, tx, """
            CREATE TRIGGER IF NOT EXISTS prototype_approval_fanout BEFORE INSERT ON outbox WHEN NEW.approval_request_id IS NOT NULL BEGIN
              SELECT CASE WHEN (SELECT count(*) FROM outbox WHERE approval_request_id=NEW.approval_request_id)>=8
                THEN RAISE(ABORT,'prototype_capacity:approval_fanout') END;
            END;
            CREATE TRIGGER IF NOT EXISTS prototype_inbox_fanout BEFORE INSERT ON outbox WHEN NEW.message_id IS NOT NULL BEGIN
              SELECT CASE WHEN (SELECT count(*) FROM outbox WHERE message_id=NEW.message_id AND subscription_id<>NEW.subscription_id)>=4
                THEN RAISE(ABORT,'prototype_capacity:inbox_fanout') END;
            END;
            CREATE INDEX IF NOT EXISTS prototype_approval_subject ON outbox(approval_request_id) WHERE approval_request_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS prototype_subscription_activity ON subscriptions(event_name,active,expires_at);
            CREATE INDEX IF NOT EXISTS prototype_pending_requests ON connection_requests(state,expires_at);
            CREATE INDEX IF NOT EXISTS prototype_message_state_expiry ON messages(state,expires_at);
            CREATE INDEX IF NOT EXISTS prototype_message_sender_time ON messages(sender,created_at);
            CREATE INDEX IF NOT EXISTS prototype_request_state_scope ON connection_requests(state,scope_id);
            CREATE INDEX IF NOT EXISTS prototype_managed_route_expiry ON managed_routes(expires_at);
            """);
    }
}
