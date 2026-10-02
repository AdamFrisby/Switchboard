using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed partial class QueueStore
{
    private static bool HasColumn(SqliteConnection db,SqliteTransaction? tx,string table,string column)
    {
        using var command=Command(db,tx,"PRAGMA table_info("+table+")");using var reader=command.ExecuteReader();
        while(reader.Read())if(reader.GetString(1)==column)return true;return false;
    }
    private static bool ValidateExistingCapacityBeforeMigration(SqliteConnection db,SqliteTransaction tx,long now)
    {
        var tables=Scalar<long>(db,tx,"SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('capacity_control','capacity_usage')");
        var marker=HasColumn(db,tx,"policy_control","capacity_format");
        if(tables==0)
        {
            if(marker && Scalar<long>(db,tx,"SELECT capacity_format FROM policy_control WHERE id=1")!=0)throw CapacityInvalid();
            if(Scalar<long>(db,tx,"SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND name GLOB 'switchboard_capacity_*'")!=0)throw CapacityInvalid();
            return false;
        }
        if(tables!=2 || !marker)throw CapacityInvalid();
        // Current accounting must validate before legacy initializers can fire its triggers.
        InitializeCapacity(db,tx,now);return true;
    }
    private static void InitializeCapacity(SqliteConnection db,SqliteTransaction tx,long now)
    {
        if(!HasColumn(db,tx,"policy_control","capacity_format"))
            Run(db,tx,"ALTER TABLE policy_control ADD COLUMN capacity_format INTEGER NOT NULL DEFAULT 0");
        var marker=Scalar<long>(db,tx,"SELECT capacity_format FROM policy_control WHERE id=1");
        if(marker is not(0 or 1))throw CapacityInvalid();
        var existing=Scalar<long>(db,tx,"SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('capacity_control','capacity_usage')");
        if(existing!=2 && (existing!=0 || marker!=0))throw CapacityInvalid();
        if(existing==0)
        {
            Run(db,tx,"""
                CREATE TABLE capacity_control(id INTEGER PRIMARY KEY CHECK(id=1),format_version INTEGER NOT NULL CHECK(format_version=1),
                  revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0),enabled INTEGER NOT NULL CHECK(enabled IN(0,1)),body TEXT);
                INSERT INTO capacity_control VALUES(1,1,0,0,NULL);
                CREATE TABLE capacity_usage(name TEXT PRIMARY KEY,used INTEGER NOT NULL CHECK(typeof(used)='integer' AND used>=0));
                """);
        }
        ValidateCapacityControl(db,tx);
        ValidateCapacityStates(db,tx);
        foreach(var metric in CapacityMetrics)
        {
            var actual=Scalar<long>(db,tx,"SELECT "+CapacitySum(metric));
            if(existing==0)Run(db,tx,"INSERT INTO capacity_usage VALUES($name,$used)",("$name",metric.Name),("$used",actual));
            else if(Scalar<long>(db,tx,"SELECT count(*) FROM capacity_usage WHERE name=$name AND typeof(used)='integer' AND used=$actual",("$name",metric.Name),("$actual",actual))!=1)
                throw CapacityInvalid();
        }
        if(Scalar<long>(db,tx,"SELECT count(*) FROM capacity_usage")!=CapacityMetrics.Length)throw CapacityInvalid();
        var definitions=CapacityTriggerDefinitions();
        foreach(var (name,sql) in definitions)
        {
            var stored=Scalar<string>(db,tx,"SELECT sql FROM sqlite_schema WHERE type='trigger' AND name=$name",("$name",name));
            if(existing==0 && stored is null)Run(db,tx,sql);
            else if(!string.Equals(stored,sql,StringComparison.Ordinal))throw CapacityInvalid();
        }
        if(Scalar<long>(db,tx,"SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND name GLOB 'switchboard_capacity_*'")!=definitions.Count)throw CapacityInvalid();
        var enabled=Scalar<long>(db,tx,"SELECT enabled FROM capacity_control WHERE id=1")==1;
        if(enabled && CapacityBlocked(db,tx,ReadCapacityPolicy(db,tx)!,0,0,now,false).Count!=0)throw CapacityInvalid();
    }
    private static void ValidateCapacityControl(SqliteConnection db,SqliteTransaction? tx)
    {
        if(Scalar<long>(db,tx,"SELECT count(*) FROM capacity_control")!=1 ||
            Scalar<long>(db,tx,"SELECT count(*) FROM capacity_control WHERE id=1 AND format_version=1 AND typeof(revision)='integer' AND revision>=0 AND enabled IN(0,1) AND (body IS NULL OR length(CAST(body AS BLOB))<=8192)")!=1)
            throw CapacityInvalid();
        var enabled=Scalar<long>(db,tx,"SELECT enabled FROM capacity_control WHERE id=1");
        var marker=Scalar<long>(db,tx,"SELECT capacity_format FROM policy_control WHERE id=1");
        if(enabled!=marker)throw CapacityInvalid();
        var body=Scalar<string>(db,tx,"SELECT body FROM capacity_control WHERE id=1");
        if(enabled==0 && body is not null || enabled==1 && body is null)throw CapacityInvalid();
        if(body is not null)try{CapacityPolicy.Parse(Encoding.UTF8.GetBytes(body));}catch(SwitchboardException){throw CapacityInvalid();}
    }
    private static CapacityPolicy? ReadCapacityPolicy(SqliteConnection db,SqliteTransaction? tx)
    {
        var body=Scalar<string>(db,tx,"SELECT body FROM capacity_control WHERE id=1 AND enabled=1");
        return body is null?null:CapacityPolicy.Parse(Encoding.UTF8.GetBytes(body));
    }
    private static SwitchboardException CapacityInvalid()=>new("capacity_accounting_invalid","Operational capacity metadata or accounting requires operator reconciliation; it cannot fall back to legacy limits");
    private static void ValidateCapacityStates(SqliteConnection db,SqliteTransaction tx)
    {
        if(Scalar<long>(db,tx,"""
            SELECT (SELECT count(*) FROM sessions WHERE revoked NOT IN(0,1) OR closed NOT IN(0,1) OR length(id)>160)
              +(SELECT count(*) FROM manager_scopes WHERE revoked NOT IN(0,1) OR length(id)>160)
              +(SELECT count(*) FROM connection_requests WHERE state NOT IN('pending','approved','denied','revoked','expired') OR length(id)>160)
              +(SELECT count(*) FROM messages WHERE state NOT IN('pending','leased','dead','processed','expired','revoked') OR length(id)>160)
              +(SELECT count(*) FROM subscriptions WHERE active NOT IN(0,1))
              +(SELECT count(*) FROM outbox WHERE state NOT IN('pending','leased','received','dead','cancelled') OR typeof(attempts)<>'integer' OR attempts<0 OR attempts>8)
            """)!=0)throw CapacityInvalid();
    }
    /// <summary>Trusted local operator lookup; never part of MCP discovery or delegated management tools.</summary>
    public ConnectionApproval? FindConnectionRequestForOperator(string requestId)
    {
        ValidId(requestId,"request ID");using var db=Open();using var tx=db.BeginTransaction(deferred:true);
        var result=Scalar<long>(db,tx,"SELECT count(*) FROM connection_requests WHERE id=$id",("$id",requestId))==0?null:Approval(db,tx,requestId);
        tx.Commit();return result;
    }
    public CapacityState CapacityStatus()
    {
        using var db=Open();using var tx=db.BeginTransaction(deferred:true);ValidateCapacityControl(db,tx);
        var result=CapacityStatusCore(db,tx);tx.Commit();return result;
    }
    private static CapacityState CapacityStatusCore(SqliteConnection db,SqliteTransaction tx)
    {
        var policy=ReadCapacityPolicy(db,tx);var usage=new List<CapacityUsage>();
        JsonElement? fields=policy is null?null:JsonSerializer.SerializeToElement(policy,CapacityPolicy.Json);
        var reserved=CapacityUsed(db,tx,"reserved_audit_bytes");
        foreach(var metric in CapacityMetrics.Where(x=>x.PolicyField is not null))
        {
            var limit=policy is null?metric.LegacyLimit:fields!.Value.GetProperty(metric.PolicyField!).GetInt64();
            var actual=CapacityUsed(db,tx,metric.Name);var obligation=metric.Name is "audit_bytes" or "data_bytes"?reserved:0;
            if(metric.Name=="data_bytes")obligation+=CapacityUsed(db,tx,"reserved_lease_bytes");
            usage.Add(new(metric.Name,actual,limit,obligation,limit is null?null:Math.Max(0,limit.Value-actual-obligation)));
        }
        var result=new CapacityState(Scalar<long>(db,tx,"SELECT revision FROM capacity_control WHERE id=1"),policy is not null,policy,
            policy is null?null:Hash(JsonSerializer.Serialize(policy,CapacityPolicy.Json)),usage,reserved,reserved+CapacityUsed(db,tx,"reserved_lease_bytes"));
        return result;
    }
    private static List<string> CapacityBlocked(SqliteConnection db,SqliteTransaction tx,CapacityPolicy proposed,long auditAddition,long dataAddition,long now,bool checkPerSession=true)
    {
        var fields=JsonSerializer.SerializeToElement(proposed,CapacityPolicy.Json);var blocked=new List<string>();
        var reserved=CapacityUsed(db,tx,"reserved_audit_bytes");
        foreach(var metric in CapacityMetrics.Where(x=>x.PolicyField is not null))
        {
            var used=CapacityUsed(db,tx,metric.Name);
            if(metric.Name=="audit_bytes")used=checked(used+reserved+auditAddition);
            if(metric.Name=="data_bytes")used=checked(used+reserved+CapacityUsed(db,tx,"reserved_lease_bytes")+dataAddition);
            if(used>fields.GetProperty(metric.PolicyField!).GetInt64())blocked.Add(metric.Name);
        }
        if(!checkPerSession)return blocked;
        if(Scalar<long>(db,tx,"SELECT count(*) FROM (SELECT owner FROM subscriptions GROUP BY owner HAVING count(*)>$limit)",("$limit",proposed.RetainedCallbacksPerSession))>0)
            blocked.Add("retained_callbacks_per_session");
        // Live callback admission follows existing expiry semantics; reserved stop obligations remain state-based.
        if(Scalar<long>(db,tx,"SELECT count(*) FROM (SELECT owner FROM subscriptions WHERE active=1 AND expires_at>$now GROUP BY owner HAVING count(*)>$limit)",("$limit",proposed.ActiveCallbacksPerSession),("$now",now))>0)
            blocked.Add("active_callbacks_per_session");
        if(Scalar<long>(db,tx,"SELECT count(*) FROM (SELECT approval_request_id FROM outbox WHERE approval_request_id IS NOT NULL GROUP BY approval_request_id HAVING count(*)>$limit)",("$limit",proposed.ApprovalFanout))>0)
            blocked.Add("approval_fanout");
        if(Scalar<long>(db,tx,"SELECT count(*) FROM (SELECT message_id FROM outbox WHERE message_id IS NOT NULL GROUP BY message_id HAVING count(*)>$limit)",("$limit",proposed.InboxFanout))>0)
            blocked.Add("inbox_fanout");
        return blocked;
    }
    private static (string Body,string Fingerprint,string Detail,long AuditBytes,long DataBytes) CapacityChange(CapacityPolicy policy,long nextRevision,string? priorBody)
    {
        var body=JsonSerializer.Serialize(policy,CapacityPolicy.Json);var hash=Hash(body);
        var detail=$"owner; operational_revision={nextRevision}; policy_sha256={hash}; authority and retention unchanged";
        var bytes=Encoding.UTF8.GetByteCount("operator.capacity_configured"+"database"+detail);
        return(body,hash,detail,24+bytes,96+bytes+Encoding.UTF8.GetByteCount(body)-Encoding.UTF8.GetByteCount(priorBody??""));
    }
    public CapacityPreview PreviewCapacityPolicy(CapacityPolicy policy)
    {
        policy.Validate();using var db=Open();using var tx=db.BeginTransaction(deferred:true);ValidateCapacityControl(db,tx);
        var revision=Scalar<long>(db,tx,"SELECT revision FROM capacity_control WHERE id=1");
        if(revision==long.MaxValue)throw new SwitchboardException("capacity_revision_exhausted","Operational revision exhausted; containment remains available");
        var prior=Scalar<string>(db,tx,"SELECT body FROM capacity_control WHERE id=1");var change=CapacityChange(policy,revision+1,prior);
        var same=prior==change.Body;
        var blocked=CapacityBlocked(db,tx,policy,same?0:change.AuditBytes,same?0:change.DataBytes,Now);
        var result=new CapacityPreview(revision,policy,change.Fingerprint,blocked.Count==0,blocked,same?0:change.AuditBytes);tx.Commit();return result;
    }
    public CapacityState ApplyCapacityPolicy(CapacityPolicy policy,long expectedRevision)
    {
        policy.Validate();using var db=Open();using var tx=db.BeginTransaction(deferred:false);
        {
            ValidateCapacityControl(db,tx);ValidateCapacityStates(db,tx);
            var revision=Scalar<long>(db,tx,"SELECT revision FROM capacity_control WHERE id=1");
            if(expectedRevision!=revision)throw new SwitchboardException("capacity_changed","Inspect the current operational revision before applying a policy");
            var prior=Scalar<string>(db,tx,"SELECT body FROM capacity_control WHERE id=1");var body=JsonSerializer.Serialize(policy,CapacityPolicy.Json);
            if(prior!=body)
            {
                if(revision==long.MaxValue)throw new SwitchboardException("capacity_revision_exhausted","Operational revision exhausted; containment remains available");
                var change=CapacityChange(policy,revision+1,prior);
                if(CapacityBlocked(db,tx,policy,change.AuditBytes,change.DataBytes,Now).Count!=0)
                    throw new SwitchboardException("capacity_below_usage","Proposed limits cannot cover retained usage and outstanding containment audit; preview the limiting dimensions");
                Run(db,tx,"UPDATE policy_control SET capacity_format=1 WHERE id=1; UPDATE capacity_control SET enabled=1,revision=$revision,body=$body WHERE id=1",("$revision",revision+1),("$body",change.Body));
                Audit(db,tx,"operator.capacity_configured","database",change.Detail);
            }
            var result=CapacityStatusCore(db,tx);tx.Commit();return result;
        }
    }
}
