using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed partial class QueueStore
{
    private sealed record CapacityMetric(string Name,string? PolicyField,long? LegacyLimit,(string Table,string Expression)[] Parts);
    private static string TextCharge(string columns,int fixedBytes=96)=>fixedBytes+" + "+string.Join(" + ",columns.Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(c=>"length(CAST(COALESCE(@"+c+",'') AS BLOB))"));
    private static readonly Dictionary<string,string> CapacityTextColumns=new(StringComparer.Ordinal)
    {
        ["sessions"]="id harness project workspace token_hash successor_id",["routes"]="sender recipient",
        ["messages"]="id sender recipient original_recipient dedupe_key fingerprint body conversation_id parent_id state lease_receipt authority_request_id",
        ["audit"]="action subject detail",["policy_control"]="",["worker_profiles"]="id body",
        ["profile_ceilings"]="sender recipient",["session_profiles"]="session_id profile_id",
        ["manager_scopes"]="id session_id body profile_sha256",["connection_requests"]="id body fingerprint state actor scope_id",
        ["managed_routes"]="sender recipient request_id scope_id",
        ["subscriptions"]="id owner callback_url secret previous_secret event_name scope_id",
        ["outbox"]="id subscription_id message_id approval_request_id body state lease_receipt",
        ["recovery_control"]="recovery_id source_sha256",["capacity_control"]="body"
    };
    private static readonly CapacityMetric[] CapacityMetrics=
    [
        new("sessions","retainedSessions",null,[("sessions","1")]),
        new("bindings","retainedBindings",10000,[("session_profiles","1")]),
        new("scopes","retainedScopes",256,[("manager_scopes","1")]),
        new("requests","retainedRequests",4096,[("connection_requests","1")]),
        new("messages","retainedMessages",100000,[("messages","1")]),
        new("routes","routes",null,[("routes","1")]),
        new("managed_routes","managedRoutes",4096,[("managed_routes","1")]),
        new("subscriptions","retainedSubscriptions",null,[("subscriptions","1")]),
        new("outbox","retainedOutbox",null,[("outbox","1")]),
        new("approval_events","retainedApprovalEvents",65536,[("outbox","CASE WHEN @approval_request_id IS NULL THEN 0 ELSE 1 END")]),
        new("policy_bytes","policyBytes",16L*1024*1024,[("worker_profiles","length(CAST(@body AS BLOB))"),("manager_scopes","length(CAST(@body AS BLOB))"),("connection_requests","length(CAST(@body AS BLOB))")]),
        new("message_bytes","messageBytes",null,[("messages","length(CAST(@body AS BLOB))")]),
        new("event_bytes","eventBytes",null,[("outbox","length(CAST(@body AS BLOB))"),("subscriptions",TextCharge("callback_url secret previous_secret",0))]),
        new("audit_bytes","auditBytes",null,[("audit",TextCharge("action subject detail",24))]),
        new("reserved_audit_bytes",null,null,
        [
            ("sessions","CASE WHEN @revoked=0 THEN 1024 + CASE WHEN @closed=0 THEN 1024 ELSE 0 END ELSE 0 END"),
            ("routes","2048"),("managed_routes","2048"),("profile_ceilings","2048"),
            ("manager_scopes","512 + CASE WHEN @revoked=0 THEN 1024 ELSE 0 END"),
            ("connection_requests","512 + CASE @state WHEN 'pending' THEN 8192 WHEN 'approved' THEN 2048 ELSE 0 END"),
            ("messages","512 + CASE WHEN @payload_scrubbed_at IS NULL THEN 512 ELSE 0 END + CASE WHEN @state IN ('pending','leased','dead') THEN 1024 ELSE 0 END"),
            ("subscriptions","CASE WHEN @active=1 THEN 1024 ELSE 0 END"),
            // The base also funds cancellation of the last in-flight row for an inactive subscription.
            ("outbox","CASE @state WHEN 'pending' THEN 1088 + (8-@attempts)*512 WHEN 'leased' THEN 1024 + (9-@attempts)*512 ELSE 0 END")
        ]),
        // A reusable data envelope cannot charge the audit budget when Close returns many leases.
        new("reserved_lease_bytes",null,null,[("messages","CASE WHEN @state IN ('pending','leased','dead') THEN MAX(0,80-length(CAST(COALESCE(@lease_receipt,'') AS BLOB))-length(CAST(@state AS BLOB))) ELSE 0 END")]),
        new("data_bytes","dataBytes",null,CapacityTextColumns.Select(x=>(x.Key,x.Value.Length==0?"96":TextCharge(x.Value))).ToArray())
    ];
    private static string CapacityExpression(string expression,string prefix)=>expression.Replace("@",prefix);
    private static string CapacitySum(CapacityMetric metric)=>string.Join(" + ",metric.Parts.Select(x=>$"(SELECT COALESCE(sum({CapacityExpression(x.Expression,"")}),0) FROM {x.Table})"));
    private static long CapacityUsed(SqliteConnection db,SqliteTransaction? tx,string name)
        =>Scalar<long>(db,tx,"SELECT used FROM capacity_usage WHERE name=$name",("$name",name));
    private static long CapacityBound(SqliteConnection db,SqliteTransaction? tx,string field,long fallback)
        =>Scalar<long>(db,tx,"SELECT CASE WHEN enabled=1 THEN json_extract(body,$field) ELSE $fallback END FROM capacity_control WHERE id=1",("$field","$."+field),("$fallback",fallback));
    private static string CapacityLimitChecks()
    {
        var clauses=new List<string>();
        foreach(var metric in CapacityMetrics.Where(x=>x.PolicyField is not null))
        {
            var used=$"(SELECT used FROM capacity_usage WHERE name='{metric.Name}')";
            if(metric.Name is "audit_bytes" or "data_bytes")used+=" + (SELECT used FROM capacity_usage WHERE name='reserved_audit_bytes')";
            if(metric.Name=="data_bytes")used+=" + (SELECT used FROM capacity_usage WHERE name='reserved_lease_bytes')";
            clauses.Add($"SELECT CASE WHEN (SELECT enabled FROM capacity_control WHERE id=1)=1 AND ({used}) > (SELECT json_extract(body,'$.{metric.PolicyField}') FROM capacity_control WHERE id=1) THEN RAISE(ABORT,'switchboard_capacity_limit') END;");
        }
        return string.Join("\n",clauses);
    }
    private static IReadOnlyDictionary<string,string> CapacityTriggerDefinitions()
    {
        var definitions=new Dictionary<string,string>(StringComparer.Ordinal);
        var guards="SELECT CASE WHEN (SELECT count(*) FROM capacity_control WHERE id=1 AND format_version=1)<>1 OR (SELECT count(*) FROM capacity_usage)<>"+CapacityMetrics.Length+" THEN RAISE(ABORT,'switchboard_capacity_accounting_invalid') END;";
        var checks=CapacityLimitChecks();
        foreach(var table in CapacityTextColumns.Keys)
            foreach(var operation in new[]{"INSERT","UPDATE","DELETE"})
            {
                var updates=new List<string>();
                foreach(var metric in CapacityMetrics)
                    foreach(var part in metric.Parts.Where(x=>x.Table==table))
                    {
                        var next=CapacityExpression(part.Expression,"NEW.");var prior=CapacityExpression(part.Expression,"OLD.");
                        var delta=operation=="INSERT"?next:operation=="DELETE"?"-("+prior+")":"("+next+")-("+prior+")";
                        updates.Add($"UPDATE capacity_usage SET used=used+({delta}) WHERE name='{metric.Name}';");
                    }
                var name="switchboard_capacity_"+table+"_"+operation.ToLowerInvariant();
                // Every affected metric changes before checking combined data/audit obligations.
                definitions.Add(name,$"CREATE TRIGGER {name} AFTER {operation} ON {table} BEGIN\n{guards}\n{string.Join("\n",updates)}\n{checks}\nEND");
            }
        definitions.Add("switchboard_capacity_approval_fanout","""
            CREATE TRIGGER switchboard_capacity_approval_fanout BEFORE INSERT ON outbox
            WHEN NEW.approval_request_id IS NOT NULL AND (SELECT enabled FROM capacity_control WHERE id=1)=1 BEGIN
              SELECT CASE WHEN (SELECT count(*) FROM outbox WHERE approval_request_id=NEW.approval_request_id) >=
                (SELECT json_extract(body,'$.approvalFanout') FROM capacity_control WHERE id=1)
                THEN RAISE(ABORT,'switchboard_capacity_limit') END;
            END
            """);
        definitions.Add("switchboard_capacity_inbox_fanout","""
            CREATE TRIGGER switchboard_capacity_inbox_fanout BEFORE INSERT ON outbox
            WHEN NEW.message_id IS NOT NULL AND (SELECT enabled FROM capacity_control WHERE id=1)=1 BEGIN
              SELECT CASE WHEN (SELECT count(*) FROM outbox WHERE message_id=NEW.message_id AND subscription_id<>NEW.subscription_id) >=
                (SELECT json_extract(body,'$.inboxFanout') FROM capacity_control WHERE id=1)
                THEN RAISE(ABORT,'switchboard_capacity_limit') END;
            END
            """);
        return definitions;
    }
}
