using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

// EXPERIMENT ONLY. Direct API/SQLite measurement, fake time, synthetic identities, no listener.
var root = Path.Combine(Environment.CurrentDirectory, "artifacts", "measurement-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
void Check(bool value, string label) { if (!value) throw new Exception("FAIL " + label); passed++; Console.WriteLine("PASS " + label); }
void Capacity(Action action, string dimension)
{
    try { action(); } catch (SqliteException e) when (e.SqliteErrorCode == 19 && e.Message.Contains("prototype_capacity:" + dimension, StringComparison.Ordinal)) { Check(true, "atomic quota denial: " + dimension); return; }
    throw new Exception("Expected experimental capacity: " + dimension);
}
void Denied(Action action, string code)
{
    try { action(); } catch (SwitchboardException e) when (e.Code == code) { Check(true, "authority remains enforced: " + code); return; }
    throw new Exception("Expected " + code);
}
SessionBinding Binding(string id, Clock clock, string project = "p", int seconds = 3600)
    => new(id, "synthetic", project, "/synthetic/" + project, QueueStore.HashToken("synthetic-capacity-fixture-" + id), clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds());
void Profile(QueueStore q, string id, string project = "p")
{ q.PutWorkerProfile(new(id, "synthetic", project, "/synthetic/" + project), q.PolicyStatus().Revision); q.SetProfileCeiling(id, id, true, q.PolicyStatus().Revision); }
long Value(string file, string sql)
{ using var db = Open(file); using var c = db.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
SqliteConnection Open(string file)
{ var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, ForeignKeys = true }.ToString()); db.Open(); return db; }
void Sql(string file, string sql)
{ using var db = Open(file); using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
void Cap(string file, string metric, long ceiling) => Sql(file, $"UPDATE prototype_usage SET ceiling={ceiling} WHERE name='{metric}'");
long Used(string file, string metric) => Value(file, $"SELECT used FROM prototype_usage WHERE name='{metric}'");
object Storage(string file)
{
    using var db = Open(file); using var c = db.CreateCommand(); c.CommandText = "SELECT name,used,ceiling FROM prototype_usage ORDER BY name";
    using var r = c.ExecuteReader(); var counters = new Dictionary<string, object>();
    while (r.Read()) counters[r.GetString(0)] = new { used = r.GetInt64(1), ceiling = r.GetInt64(2) };
    return new { databaseBytes = new FileInfo(file).Length, walBytes = File.Exists(file + "-wal") ? new FileInfo(file + "-wal").Length : 0,
        pageCount = Value(file,"PRAGMA page_count"), freePages = Value(file,"PRAGMA freelist_count"), counters };
}
var records = new List<object>();
var all = Stopwatch.StartNew();
// Boundary cases use tiny explicit per-test ceilings on the same transactional counters.
{
    var file = Path.Combine(root,"boundaries.db"); var clock = new Clock(); var q = new QueueStore(file, clock);
    foreach (var id in new[] {"a","b","c","d"}) q.RegisterSession(Binding(id,clock, seconds:30*86400));
    q.SetRoute("a","b",true); q.SetRoute("c","d",true);
    Cap(file,"sessions",4); Capacity(() => q.RegisterSession(Binding("overflow",clock)), "sessions");
    Check(Value(file,"SELECT count(*) FROM sessions") == 4, "session and registration audit roll back together");
    q.RegisterSession(Binding("a",clock,seconds:30*86400)); Check(true,"exact registration replay remains available at cap");
    Cap(file,"message_bytes",16384); var request = new SendRequest("b","exact",new string('x',16384),TtlSeconds:1);
    var accepted = q.Send("a",request); var audit = Used(file,"audit_bytes");
    Capacity(() => q.Send("a",new("b","over","é",TtlSeconds:1)),"message_bytes");
    Check(Used(file,"message_bytes") == 16384 && Used(file,"messages") == 1 && Used(file,"audit_bytes") == audit, "byte quota rejects whole send without body/audit growth");
    Check(q.Send("a",request).Duplicate, "exact dedupe succeeds at full byte capacity");
    Denied(() => q.Send("a",request with {Body="changed"}),"dedupe_conflict");
    var message = q.ReadInbox("b").Single(); q.Acknowledge("b",message.MessageId,message.LeaseReceipt); q.Acknowledge("b",message.MessageId,message.LeaseReceipt);
    Check(q.Status("a",accepted.MessageId).Processed,"processing ACK and replay work with full body quota");
    Cap(file,"message_bytes",32768); q.Send("c",new("d","pinned","pinned body",TtlSeconds:1));
    q.CloseSession("a"); q.CloseSession("b"); clock.Advance(TimeSpan.FromDays(8));
    var pruned = q.PruneRetiredConversations(limit:1000,apply:true);
    Check(pruned.RemovedMessages == 1 && Used(file,"messages") == 1, "seven-day whole-conversation maintenance preserves the open-participant history");
    Check(Value(file,"SELECT count(*) FROM sessions") == 4,"compaction retains all credential/identity tombstones");
    Cap(file,"messages",1);
    Capacity(()=>q.Send("c",new("d","held-capacity","new body")),"messages");
    Check(Used(file,"messages")==1,"open participant pins expired history and causes honest row-cap backpressure");
    clock.Advance(TimeSpan.FromDays(-8)); Denied(() => q.Authenticate("synthetic-capacity-fixture-a"),"unauthorized");
    q = new QueueStore(file,clock); Check(Used(file,"message_bytes") == Encoding.UTF8.GetByteCount("pinned body"),"restart reconciles counters after pruning");
    Sql(file,"UPDATE prototype_usage SET used=used+1 WHERE name='message_bytes'");
    Denied(() => _ = new QueueStore(file,clock),"prototype_counter_mismatch");
    Sql(file,"UPDATE prototype_usage SET used=used-1 WHERE name='message_bytes'");
    // Deliberately expose the reserve weakness rather than silently suppress audit.
    Cap(file,"audit_bytes",Used(file,"audit_bytes")+140);
    var repeated = 0; try { for (; repeated < 10; repeated++) q.Revoke("c"); } catch(SqliteException e) when(e.Message.Contains("prototype_capacity:audit_bytes",StringComparison.Ordinal)) { }
    Check(repeated > 0 && repeated < 10,"repeated restrictive no-ops can exhaust finite audit reserve (known production gate)");
    Check(Value(file,"SELECT revoked FROM sessions WHERE id='c'") == 1,"earlier successful revocation survives later audit backpressure");
    records.Add(new {scenario="transactional-boundaries", repeatedRestrictiveCallsBeforeReserveExhaustion=repeated, storage=Storage(file)});
}
{
    var file=Path.Combine(root,"fanout.db"); var clock=new Clock(); var q=new QueueStore(file,clock); Profile(q,"p");
    foreach(var id in new[]{"a","b","manager"}) q.RegisterSession(Binding(id,clock));
    q.BindWorkerSession("a","p",q.PolicyStatus().Revision); q.BindWorkerSession("b","p",q.PolicyStatus().Revision);
    q.CreateManagerScope(new("scope","manager","synthetic-manager","p",["p"],clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()),q.PolicyStatus().Revision);
    var protector=new SecretProtector(new byte[32]); var secret="whsec_"+Convert.ToBase64String(new byte[32]); var until=clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds();
    for(var i=0;i<8;i++) q.SaveVerifiedSubscription("manager","https://synthetic.invalid/"+i,secret,until,protector,"scope");
    var req=q.RequestConnections(new("one","a",["b"],until,q.PolicyStatus().Revision));
    Check(Used(file,"approval_events")==8,"one request atomically receives eight promised synthetic notification rows");
    var before=Used(file,"event_bytes");
    Capacity(()=>q.SaveVerifiedSubscription("manager","https://synthetic.invalid/ninth",secret,until,protector,"scope"),"approval_fanout");
    Check(Used(file,"subscriptions")==8 && Used(file,"event_bytes")==before,"subscription seed overflow rolls back subscription and all event bytes");
    q.Unsubscribe("manager","https://synthetic.invalid/0","scope");
    Capacity(()=>q.SaveVerifiedSubscription("manager","https://synthetic.invalid/ninth",secret,until,protector,"scope"),"approval_fanout");
    q.SaveVerifiedSubscription("manager","https://synthetic.invalid/1",secret,until,protector,"scope");
    Check(Used(file,"approval_events")==8,"refresh preserves stable retained wake count");
    q.DecideConnection(req.Id,req.Fingerprint,req.PolicyRevision,true,"manager","scope");
    // With no pending source, a ninth callback can exist; next request must refuse atomically.
    q.SaveVerifiedSubscription("manager","https://synthetic.invalid/ninth",secret,until,protector,"scope");
    q.SaveVerifiedSubscription("manager","https://synthetic.invalid/tenth",secret,until,protector,"scope");
    Capacity(()=>q.RequestConnections(new("two","a",["b"],until,q.PolicyStatus().Revision)),"approval_fanout");
    Check(Used(file,"requests")==1 && Used(file,"approval_events")==8,"new request and partial wakes roll back on fan-out overflow");
    for(var i=0;i<4;i++) q.SaveVerifiedSubscription("b","https://synthetic.invalid/inbox/"+i,secret,until,protector);
    Denied(()=>q.SaveVerifiedSubscription("b","https://synthetic.invalid/inbox/5",secret,until,protector),"prototype_inbox_fanout");
    Cap(file,"event_bytes",Used(file,"event_bytes")); var audit=Used(file,"audit_bytes");
    Capacity(()=>q.Send("a",new("b","denied","source")),"event_bytes");
    Check(Used(file,"messages")==0 && Used(file,"audit_bytes")==audit,"shared event budget failure rolls back source message admission");
    Cap(file,"event_bytes",512L*1024*1024); var sent=q.Send("a",new("b","accepted","source"));
    Check(Used(file,"outbox")==12,"inbox fan-out remains four despite larger manager callback cap");
    q=new QueueStore(file,clock,new(MaxProcessingAttempts:1));
    var firstLease=q.ReadInbox("b").Single();clock.Advance(TimeSpan.FromSeconds(61));
    Check(q.ReadInbox("b").Count==0 && q.Status("a",sent.MessageId).State=="dead","candidate quota preserves bounded processing attempts");
    var originalExpiry=q.InspectMessages(messageId:sent.MessageId).Single().ExpiresAt;
    q.RequeueDeadLetter(sent.MessageId);
    Check(Used(file,"outbox")==12 && q.InspectMessages(messageId:sent.MessageId).Single().ExpiresAt==originalExpiry,
        "explicit dead-letter reissue replaces four wake identities without renewing expiry or fan-out");
    Cap(file,"outbox",Used(file,"outbox"));
    Capacity(()=>q.Send("a",new("b","outbox-full","source")),"outbox");
    Check(Used(file,"messages")==1,"global outbox row quota rolls back a new source message");
    Cap(file,"requests",1);
    Capacity(()=>q.RequestConnections(new("row-full","a",["b"],until,q.PolicyStatus().Revision)),"requests");
    Cap(file,"subscriptions",Used(file,"subscriptions"));
    Capacity(()=>q.SaveVerifiedSubscription("manager","https://synthetic.invalid/global-full",secret,until,protector,"scope"),"subscriptions");
    Cap(file,"bindings",2);var sessionCount=Used(file,"sessions");
    Capacity(()=>q.PrepareWorker("p","atomic-worker",QueueStore.HashToken("synthetic-atomic-worker-only"),until,
        new("atomic-request","atomic-worker",["b"],until,q.PolicyStatus().Revision)),"bindings");
    Check(Used(file,"sessions")==sessionCount,"binding quota rolls back atomic worker registration and request");
    Cap(file,"scopes",1);var revision=q.PolicyStatus().Revision;
    Capacity(()=>q.CreateManagerScope(new("extra-scope","manager","synthetic-manager","p",["p"],until),revision),"scopes");
    Check(q.PolicyStatus().Revision==revision,"scope quota rolls back authorization revision");
    Cap(file,"policy_bytes",Used(file,"policy_bytes"));
    Capacity(()=>q.PutWorkerProfile(new("new-profile","synthetic","other","/synthetic/other"),revision),"policy_bytes");
    Check(q.PolicyStatus().Revision==revision,"policy JSON byte quota rolls back profile and revision");
    q.RevokeManagerScope("scope"); Check(q.ReadInbox("b").Count==0,"security revocation still cancels derived work at candidate capacities");
    records.Add(new{scenario="coupled-callback-limits-storage-only",externalCallbacks=0,storage=Storage(file)});
}
var requestedHours = args.Length >= 2 && args[0] == "--hours" ? int.Parse(args[1]) : 0;
var resume = args.Length == 4 && args[2] == "--resume" ? args[3] : null;
if (args.Length is not (0 or 2 or 4) || args.Length == 4 && resume is null) throw new Exception("Unsupported fixture arguments");
if(requestedHours is <0 or >720) throw new Exception("Hours must be 0..720");
if(requestedHours>0)
{
    var file=Path.Combine(root,"fleet.db"); var clock=new Clock(); var startHour=0; long pruned=0, requestsPruned=0;
    if(resume is not null)
    {
        using var descriptor=JsonDocument.Parse(File.ReadAllText(resume)); var saved=descriptor.RootElement;
        file=Path.GetFullPath(saved.GetProperty("database").GetString()!);
        if(!file.Contains("/artifacts/capacity-prototype",StringComparison.Ordinal) || Path.GetFileName(file)!="fleet.db"
            || saved.GetProperty("synthetic").GetBoolean()!=true) throw new Exception("Not an isolated synthetic continuation");
        using var input=File.OpenRead(file);
        if(Convert.ToHexString(SHA256.HashData(input))!=saved.GetProperty("sha256").GetString()) throw new Exception("Synthetic continuation digest mismatch");
        startHour=saved.GetProperty("completedHours").GetInt32();
        pruned=saved.GetProperty("removedMessages").GetInt64();requestsPruned=saved.GetProperty("removedRequests").GetInt64();
        if(startHour<1 || startHour>=requestedHours) throw new Exception("Invalid continuation range");
        clock.Advance(TimeSpan.FromHours(startHour));
    }
    var q=new QueueStore(file,clock);
    if(startHour==0)for(var p=0;p<15;p++) Profile(q,"profile-"+p,"p"+p);
    var sw=Stopwatch.StartNew(); var timings=new List<double>(); var completed=startHour; string? stop=null;
    // This sustained API scenario has no callbacks. Fan-out is tested above and projected separately.
    // Every worker ends normally; no authority is revived or horizon shortened to fit the workload.
    try
    {
        for(var hour=startHour;hour<requestedHours;hour++)
        {
            if(sw.Elapsed>TimeSpan.FromMinutes(12)) {stop="runtime_bound"; break;}
            if(new DriveInfo(root).AvailableFreeSpace<2L*1024*1024*1024) {stop="free_space_reserve"; break;}
            var cohort=Stopwatch.StartNew(); var manager="manager-"+hour/24;
            if(hour%24==0)
            {
                q.RegisterSession(Binding(manager,clock,"control",86400));
                for(var p=0;p<15;p++) q.CreateManagerScope(new("scope-"+hour/24+"-"+p,manager,"synthetic-owner","profile-"+p,["profile-"+p],clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()),q.PolicyStatus().Revision);
            }
            string Id(int worker)=>"worker-"+hour+"-"+worker;
            int[] Group(int worker)=>Enumerable.Range(0,70).Where(x=>x%15==worker%15).ToArray();
            for(var w=0;w<70;w++) {q.RegisterSession(Binding(Id(w),clock,"p"+w%15));q.BindWorkerSession(Id(w),"profile-"+w%15,q.PolicyStatus().Revision);}
            for(var w=0;w<70;w++)
            {
                var group=Group(w);var index=Array.IndexOf(group,w);
                foreach(var offset in new[]{1,group.Length-1})
                {
                    var r=q.RequestConnections(new("request-"+hour+"-"+w+"-"+offset,Id(w),[Id(group[(index+offset)%group.Length])],clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),q.PolicyStatus().Revision));
                    q.DecideConnection(r.Id,r.Fingerprint,r.PolicyRevision,true,manager,"scope-"+hour/24+"-"+w%15);
                }
                for(var m=0;m<4;m++) q.Send(Id(w),new(Id(group[(index+1)%group.Length]),"body-"+m,new string('s',1024),TtlSeconds:86400));
            }
            for(var w=0;w<70;w++) foreach(var message in q.ReadInbox(Id(w),50)) q.Acknowledge(Id(w),message.MessageId,message.LeaseReceipt);
            for(var w=0;w<70;w++) q.CloseSession(Id(w));
            if(hour%24==23)q.CloseSession(manager);
            clock.Advance(TimeSpan.FromHours(1));
            requestsPruned+=q.PruneConnectionRequests(); pruned+=q.PruneRetiredConversations(limit:1000,apply:true).RemovedMessages;
            completed++;timings.Add(cohort.Elapsed.TotalMilliseconds);
            if(hour%12==11) Console.WriteLine($"MEASURE hours={completed}; real_s={sw.Elapsed.TotalSeconds:F1}; messages={Used(file,"messages")}; pruned={pruned}; bytes={new FileInfo(file).Length}");
        }
    }
    catch(SqliteException e) when(e.SqliteErrorCode is 19 or 13) { stop=e.SqliteErrorCode==13?"sqlite_full":e.Message.Split("prototype_capacity:").Last().Trim('\'', '.', ' '); }
    catch(SwitchboardException e) when(e.Code is "policy_capacity" or "backpressure") {stop=e.Code;}
    _=new QueueStore(file,clock); Check(true,"sustained-workload restart reconciles every experimental counter");
    if(completed>192)Check(pruned>0,"hourly full-horizon maintenance actually removes eligible conversations");
    var sorted=timings.Order().ToArray();
    records.Add(new{scenario="70-hourly-workers-15-projects-two-approvals-four-1KiB-messages", startingHour=startHour, requestedHours,completedHours=completed,stopCode=stop,
        messagesAccepted=pruned+Used(file,"messages"),requestsAccepted=requestsPruned+Used(file,"requests"),removedMessages=pruned,removedRequests=requestsPruned,
        callbacks=0,effectiveDeadlineSeconds=3600,realSeconds=sw.Elapsed.TotalSeconds,completedCohortP50Ms=sorted.Length>0?sorted[sorted.Length/2]:0,
        completedCohortP95Ms=sorted.Length>0?sorted[(int)((sorted.Length-1)*.95)]:0,storage=Storage(file)});
    // Only these exits occur between completed cohorts. A quota/storage failure may have a
    // partially completed cohort; keep evidence but never manufacture a safe resume point.
    if(stop is null or "runtime_bound" or "free_space_reserve")
    {
        using var captured=File.OpenRead(file);
        File.WriteAllText(Path.Combine(root,"continuation.json"),JsonSerializer.Serialize(new {synthetic=true,database=Path.GetFullPath(file),
            sha256=Convert.ToHexString(SHA256.HashData(captured)),completedHours=completed,removedMessages=pruned,removedRequests=requestsPruned}));
    }
}
var report=new{experimental=true,synthetic=true,sourceBaseline="25918eaa42939ed80fb9bcbeff0bdd965d93c3de",assertions=passed,realSeconds=all.Elapsed.TotalSeconds,
    externalCallbacks=0,models=0,claims="transactional prototype only; no supported preset, HTTP throughput, hosted wake or disk-safety guarantee",records};
var json=JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
File.WriteAllText(Path.Combine(root,"results.json"),json);Console.WriteLine(json);Console.WriteLine("RESULT "+root);

sealed class Clock : TimeProvider
{
    private DateTimeOffset _now=new(2030,1,1,0,0,0,TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow()=>_now;
    public void Advance(TimeSpan by)=>_now+=by;
}
