using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class CapacityCases
{
    private static CapacityPolicy Generous()=>new(1,2000,2000,2000,2000,2000,2000,2000,2000,8000,8000,32,64,8,4,
        4*1024*1024,8*1024*1024,8*1024*1024,64*1024*1024,128*1024*1024);
    internal static async Task RunAsync(string root,Action<bool,string> check)
    {
        void Check(bool value,string label)=>check(value,"capacity: "+label);
        void Denied(Action action,string code){try{action();}catch(SwitchboardException e)when(e.Code==code){Check(true,"refuses "+code);return;}throw new Exception("Expected "+code);}
        (QueueStore Q,FakeClock Clock,string File) Fresh(string name)
        {
            var file=Path.Combine(root,"capacity-"+name+".db");var clock=new FakeClock(DateTimeOffset.UtcNow);var q=new QueueStore(file,clock);
            return(q,clock,file);
        }
        void Register(QueueStore q,FakeClock clock,string id)=>q.RegisterSession(new(id,"synthetic","p","/synthetic/p",QueueStore.HashToken("synthetic-capacity-only-"+id),clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()));
        long AuditCount(string file)
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());db.Open();
            using var c=db.CreateCommand();c.CommandText="SELECT count(*) FROM audit";return (long)c.ExecuteScalar()!;
        }
        CapacityState Full(QueueStore q,bool data=true)
        {
            var state=q.CapacityStatus();var policy=state.Policy!;var audit=state.Usage.Single(x=>x.Name=="audit_bytes");var all=state.Usage.Single(x=>x.Name=="data_bytes");
            var candidate=policy with{AuditBytes=1};var charge=q.PreviewCapacityPolicy(candidate).ConfigurationAuditBytes;
            candidate=candidate with{AuditBytes=audit.Used+state.ReservedAuditBytes+charge};
            if(data)
            {
                var previous=Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(policy,CapacityPolicy.Json));
                for(var i=0;i<5;i++)candidate=candidate with{DataBytes=all.Used+state.ReservedDataBytes+charge+72+
                    Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(candidate,CapacityPolicy.Json))-previous};
            }
            return q.ApplyCapacityPolicy(candidate,state.Revision);
        }
        var empty=Fresh("activation");var before=AuditCount(empty.File);var revision=empty.Q.PolicyStatus().Revision;
        Check(!empty.Q.CapacityStatus().Enabled,"new store retains legacy mode until explicit owner apply");
        var preview=empty.Q.PreviewCapacityPolicy(Generous());
        Check(preview.Fits && AuditCount(empty.File)==before && empty.Q.PolicyStatus().Revision==revision,"preview changes no audit, authority revision or limits");
        var enabled=empty.Q.ApplyCapacityPolicy(Generous(),0);
        Check(enabled.Enabled && enabled.Revision==1 && empty.Q.PolicyStatus().Revision==revision,"owner apply uses an independent operational revision");
        before=AuditCount(empty.File);empty.Q.ApplyCapacityPolicy(Generous(),1);
        Check(AuditCount(empty.File)==before && empty.Q.CapacityStatus().Revision==1,"exact current policy replay is a no-op");
        Denied(()=>empty.Q.ApplyCapacityPolicy(Generous(),0),"capacity_changed");
        foreach(var json in new[]{"{}","{\"formatVersion\":1,\"formatVersion\":1}","{\"formatVersion\":\"1\"}","{\"unknown\":1}"})
            Denied(()=>CapacityPolicy.Parse(Encoding.UTF8.GetBytes(json)),"invalid_capacity");
        var reopened=new QueueStore(empty.File,empty.Clock);
        Check(reopened.CapacityStatus().PolicySha256==enabled.PolicySha256,"restart validates counters, trigger definitions and exact saved policy");

        var containment=Fresh("full-containment");Register(containment.Q,containment.Clock,new string('\u754C',160));
        containment.Q.ApplyCapacityPolicy(Generous(),0);var full=Full(containment.Q);
        Check(full.Usage.Single(x=>x.Name=="audit_bytes").Remaining==0 && full.Usage.Single(x=>x.Name=="data_bytes").Remaining==0,"both audit and overall logical-data budgets can be exactly full");
        var id=new string('\u754C',160);containment.Q.CloseSession(id);
        Check(containment.Q.ListSessions().Single().Status=="closed","full budgets still fund maximum-length UTF8 session close");
        Full(containment.Q);containment.Q.Revoke(id);before=AuditCount(containment.File);containment.Q.Revoke(id);
        Check(containment.Q.ListSessions().Single().Status=="revoked" && AuditCount(containment.File)==before,"closed sender keeps a funded later revoke and retry adds no audit");
        _=new QueueStore(containment.File,containment.Clock);Check(true,"full-budget containment reconciles after restart");

        var admission=Fresh("admission");Register(admission.Q,admission.Clock,"a");Register(admission.Q,admission.Clock,"b");admission.Q.SetRoute("a","b",true);
        admission.Q.ApplyCapacityPolicy(Generous() with{MessageBytes=4},0);
        var sent=admission.Q.Send("a",new("b","first","éé"));var snapshot=admission.Q.CapacityStatus();before=AuditCount(admission.File);
        Denied(()=>admission.Q.Send("a",new("b","second","x")),"backpressure");
        Check(admission.Q.CapacityStatus().Usage.SequenceEqual(snapshot.Usage) && AuditCount(admission.File)==before,"UTF8 quota failure rolls back source, counters and audit");
        Check(admission.Q.Send("a",new("b","first","éé")).Duplicate,"exact dedupe remains available at the full body budget");
        Full(admission.Q);var leased=admission.Q.ReadInbox("b").Single();Check(leased.MessageId==sent.MessageId,"full data/audit budgets retain space to acquire the processing lease");Full(admission.Q);admission.Q.Acknowledge("b",sent.MessageId,leased.LeaseReceipt);
        Check(admission.Q.Status("a",sent.MessageId).Processed,"processing ACK uses reserved space at full audit/data budgets");
        before=AuditCount(admission.File);admission.Q.Acknowledge("b",sent.MessageId,leased.LeaseReceipt);Check(AuditCount(admission.File)==before,"ACK replay spends no second reserve");
        Full(admission.Q);admission.Q.SetRoute("a","b",false);Check(admission.Q.ListRoutes().Count==0,"direct route containment remains funded");
        var other=new QueueStore(admission.File,admission.Clock);
        Denied(()=>other.ApplyCapacityPolicy(Generous() with{RetainedSessions=1},other.CapacityStatus().Revision),"capacity_below_usage");
        Check(other.ListSessions().Count==2,"lower-limit rejection never deletes retained identities");

        var bulk=Fresh("leased-close");Register(bulk.Q,bulk.Clock,"a");Register(bulk.Q,bulk.Clock,"b");bulk.Q.SetRoute("a","b",true);
        bulk.Q.ApplyCapacityPolicy(Generous(),0);
        for(var index=0;index<128;index++)
        {
            if(index>0 && index%60==0)bulk.Clock.Advance(TimeSpan.FromSeconds(61));
            bulk.Q.Send("a",new("b","bulk-"+index,"synthetic"));
        }
        var leaseCount=bulk.Q.ReadInbox("b",50).Count+bulk.Q.ReadInbox("b",50).Count+bulk.Q.ReadInbox("b",50).Count;
        Check(leaseCount==128,"all128 bounded inbox messages can hold processing leases");
        Full(bulk.Q);bulk.Q.CloseSession("b");
        Check(bulk.Q.ListSessions().Single(x=>x.Id=="b").Status=="closed","full-budget close returns every lease without consuming fresh capacity");

        var retain=Fresh("retention");Register(retain.Q,retain.Clock,"a");Register(retain.Q,retain.Clock,"b");retain.Q.SetRoute("a","b",true);
        retain.Q.Send("a",new("b","old","synthetic",TtlSeconds:1));retain.Q.CloseSession("a");retain.Q.CloseSession("b");
        retain.Q.ApplyCapacityPolicy(Generous(),0);retain.Clock.Advance(TimeSpan.FromDays(8));
        Full(retain.Q);Check(retain.Q.MaintainPayloads(apply:true).ScrubbedMessages==1,"full budgets fund explicit payload scrub after original deadline and horizon");
        Full(retain.Q);Check(retain.Q.PruneRetiredConversations(apply:true).RemovedMessages==1,"ACK/expiry/scrub preserve the separate conversation-prune reserve");

        var callbacks=Fresh("last-lease-stop");var owner=new string('\u754C',160);Register(callbacks.Q,callbacks.Clock,"sender");Register(callbacks.Q,callbacks.Clock,owner);callbacks.Q.SetRoute("sender",owner,true);
        callbacks.Q.ApplyCapacityPolicy(Generous(),0);var protector=new SecretProtector(new byte[32]);const string url="https://synthetic.invalid/callback";
        callbacks.Q.SaveVerifiedSubscription(owner,url,"whsec_"+Convert.ToBase64String(new byte[32]),callbacks.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),protector);
        callbacks.Q.Send("sender",new(owner,"first","synthetic",TtlSeconds:86400));Full(callbacks.Q);EventDelivery held=null!;
        for(var attempt=1;attempt<=8;attempt++)
        {
            held=callbacks.Q.ClaimEvent(protector)!;
            if(attempt<8){Full(callbacks.Q);callbacks.Q.CompleteEvent(held,new(false,true,503));callbacks.Clock.Advance(TimeSpan.FromSeconds(301));}
        }
        Check(held.Attempts==8,"retry accounting reaches the final leased callback without renewal");
        // Restore generous ordinary admission, then let a newer callback disable this subscription.
        callbacks.Q.ApplyCapacityPolicy(Generous(),callbacks.Q.CapacityStatus().Revision);
        callbacks.Q.Send("sender",new(owner,"second","synthetic",TtlSeconds:86400));var newer=callbacks.Q.ClaimEvent(protector)!;
        callbacks.Q.CompleteEvent(newer,new(false,false,410));Full(callbacks.Q);callbacks.Q.Unsubscribe(owner,url);
        Check(callbacks.Q.EventState(held.Id)=="cancelled","inactive subscription cancellation is funded even with a final-attempt in-flight row");
        before=AuditCount(callbacks.File);callbacks.Q.CompleteEvent(held,new(true,false,202));Check(AuditCount(callbacks.File)==before,"cancelled callback completion remains fenced without a second audit charge");
        _=new QueueStore(callbacks.File,callbacks.Clock);Check(true,"callback reserve/data counters reconcile after restart");

        var late=Fresh("event-rollback");Register(late.Q,late.Clock,"a");Register(late.Q,late.Clock,"b");late.Q.SetRoute("a","b",true);
        late.Q.SaveVerifiedSubscription("b",url+"/one","whsec_"+Convert.ToBase64String(new byte[32]),late.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),protector);
        late.Q.SaveVerifiedSubscription("b",url+"/two","whsec_"+Convert.ToBase64String(new byte[32]),late.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),protector);
        late.Q.ApplyCapacityPolicy(Generous() with{RetainedOutbox=1},0);
        var lateBefore=late.Q.CapacityStatus();var lateAudit=AuditCount(late.File);
        Denied(()=>late.Q.Send("a",new("b","rollback","synthetic")),"backpressure");
        Check(late.Q.CapacityStatus().Usage.SequenceEqual(lateBefore.Usage) && AuditCount(late.File)==lateAudit && late.Q.InspectMessages().Count==0,
            "later callback insertion failure rolls back earlier message, event, audit and all counters");
        late.Q.Unsubscribe("b",url+"/two");var exact=late.Q.Send("a",new("b","rollback","synthetic"));
        Check(!exact.Duplicate && late.Q.CapacityStatus().Usage.Single(x=>x.Name=="outbox").Used==1,"same immutable send succeeds after explicit capacity relief without partial dedupe state");
        for(var attempt=0;attempt<8;attempt++){late.Q.ReadInbox("b");late.Clock.Advance(TimeSpan.FromSeconds(61));}
        late.Q.ReadInbox("b");late.Q.RequeueDeadLetter(exact.MessageId);
        Check(late.Q.CapacityStatus().Usage.Single(x=>x.Name=="outbox").Used==1 && late.Q.ReadInbox("b").Single().Attempt==9,
            "funded reissue replaces the retained wake at a full row cap and preserves cumulative attempts");

        var scoped=Fresh("scoped-containment");var manager=new string('界',160);var scope=new string('域',160);
        foreach(var session in new[]{"a","b",manager})Register(scoped.Q,scoped.Clock,session);
        scoped.Q.PutWorkerProfile(new("p","synthetic","p","/synthetic/p"),scoped.Q.PolicyStatus().Revision);
        scoped.Q.SetProfileCeiling("p","p",true,scoped.Q.PolicyStatus().Revision);
        foreach(var session in new[]{"a","b"})scoped.Q.BindWorkerSession(session,"p",scoped.Q.PolicyStatus().Revision);
        scoped.Q.CreateManagerScope(new(scope,manager,new string('主',160),"p",["p"],scoped.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()),scoped.Q.PolicyStatus().Revision);
        var pending=scoped.Q.RequestConnections(new(new string('求',160),"a",["b"],scoped.Clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(),scoped.Q.PolicyStatus().Revision));
        scoped.Q.ApplyCapacityPolicy(Generous(),0);Full(scoped.Q);
        scoped.Q.DecideConnection(pending.Id,pending.Fingerprint,pending.PolicyRevision,false,manager,scope);
        Check(scoped.Q.FindConnectionRequestForOperator(pending.Id)!.State=="denied","full budgets cover denial audit plus newly recorded maximum-length actor/scope fields");
        scoped.Q.ApplyCapacityPolicy(Generous(),scoped.Q.CapacityStatus().Revision);
        var approved=scoped.Q.RequestConnections(new("approved","a",["b"],scoped.Clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(),scoped.Q.PolicyStatus().Revision));
        scoped.Q.DecideConnection(approved.Id,approved.Fingerprint,approved.PolicyRevision,true,manager,scope);
        scoped.Q.CloseSession("b");Full(scoped.Q);scoped.Q.SetRoute("a","b",false);
        Check(scoped.Q.ListRoutes().Count==0,"managed ownership left by close has its own funded removal");
        Full(scoped.Q);scoped.Q.RevokeConnection(approved.Id,manager,scope);
        Check(scoped.Q.FindConnectionRequestForOperator(approved.Id)!.State=="revoked","approved request retains later revocation credit after its route is removed");
        Full(scoped.Q);scoped.Q.RevokeManagerScope(scope);
        Check(scoped.Q.ManagementScopes(manager).Count==0,"scope revocation remains available at full budgets");
        Full(scoped.Q);var authorityRevision=scoped.Q.PolicyStatus().Revision;
        scoped.Q.SetProfileCeiling("p","p",false,authorityRevision);
        Check(scoped.Q.PolicyStatus().Revision==authorityRevision+1,"profile-ceiling containment is funded independently of normal admission");

        var expiry=Fresh("callback-expiry");Register(expiry.Q,expiry.Clock,"owner");expiry.Q.ApplyCapacityPolicy(Generous(),0);
        expiry.Q.SaveVerifiedSubscription("owner",url,"whsec_"+Convert.ToBase64String(new byte[32]),expiry.Clock.GetUtcNow().AddSeconds(1).ToUnixTimeSeconds(),protector);
        expiry.Clock.Advance(TimeSpan.FromSeconds(2));
        expiry.Q.SaveVerifiedSubscription("owner",url+"/new","whsec_"+Convert.ToBase64String(new byte[32]),expiry.Clock.GetUtcNow().AddMinutes(1).ToUnixTimeSeconds(),protector);
        expiry.Q.ApplyCapacityPolicy(Generous() with{ActiveCallbacksPerSession=1},expiry.Q.CapacityStatus().Revision);
        Check(expiry.Q.CapacityStatus().Enabled,"live callback cap follows existing expiry semantics while retaining old stop obligations");

        var backup=Path.Combine(root,"capacity-enabled-snapshot.db");var saved=scoped.Q.CreateBackup(backup);
        var restored=Path.Combine(root,"capacity-enabled-restored.db");QueueStore.RestoreQuarantined(backup,restored,saved.Sha256,scoped.Clock);
        var restoredStore=new QueueStore(restored,scoped.Clock);
        Check(restoredStore.CapacityStatus().PolicySha256==scoped.Q.CapacityStatus().PolicySha256 && restoredStore.ListSessions().All(x=>x.Status=="revoked"),
            "quarantined recovery preserves reviewed limits while disabling all historical authority");
        var terminal=Fresh("terminal-recovery-budget");terminal.Q.ApplyCapacityPolicy(Generous(),0);Full(terminal.Q);
        var terminalSnapshot=Path.Combine(root,"capacity-terminal-snapshot.db");var terminalBackup=terminal.Q.CreateBackup(terminalSnapshot);
        var noOutput=Path.Combine(root,"capacity-terminal-output.db");
        Denied(()=>QueueStore.RestoreQuarantined(terminalSnapshot,noOutput,terminalBackup.Sha256,terminal.Clock),"recovery_capacity");
        Check(!File.Exists(noOutput),"fully terminal snapshot with no audit headroom fails recovery clearly without publishing or enlarging limits");

        var corrupt=Fresh("missing-metadata");corrupt.Q.ApplyCapacityPolicy(Generous(),0);
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=corrupt.File,Pooling=false}.ToString()))
        {db.Open();using var c=db.CreateCommand();c.CommandText="DROP TABLE capacity_usage";c.ExecuteNonQuery();}
        Denied(()=>_ = new QueueStore(corrupt.File,corrupt.Clock),"capacity_accounting_invalid");

        foreach(var mutation in new[]{
            "UPDATE capacity_control SET body='{}'", "UPDATE capacity_usage SET used=used+1 WHERE name='sessions'",
            "DROP TRIGGER switchboard_capacity_sessions_insert"})
        {
            var damaged=Fresh("corrupt-"+Guid.NewGuid().ToString("N"));damaged.Q.ApplyCapacityPolicy(Generous(),0);
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=damaged.File,Pooling=false}.ToString()))
            {db.Open();using var c=db.CreateCommand();c.CommandText=mutation;c.ExecuteNonQuery();}
            Denied(()=>_ = new QueueStore(damaged.File,damaged.Clock),"capacity_accounting_invalid");
        }
        var cli=Fresh("cli");var policyFile=Path.Combine(root,"synthetic-capacity-policy.json");File.WriteAllText(policyFile,JsonSerializer.Serialize(Generous(),CapacityPolicy.Json));
        var output=new StringWriter();var error=new StringWriter();
        Check(OperatorCli.Run([cli.File,"capacity-preview",policyFile],output,error,clock:cli.Clock)==0 && !cli.Q.CapacityStatus().Enabled,
            "local CLI previews without enabling limits");
        Check(OperatorCli.Run([cli.File,"capacity-apply",policyFile,"--expected-revision","0"],output,error,clock:cli.Clock)==0 && cli.Q.CapacityStatus().Enabled,
            "owner CLI explicitly enables a versioned policy");
        Check(OperatorCli.Run([cli.File,"capacity-apply",policyFile,"--expected-revision","0"],output,error,clock:cli.Clock)==1 && error.ToString().Contains("capacity_changed",StringComparison.Ordinal),
            "CLI rejects stale operational revision with a safe error");
        File.WriteAllText(policyFile,new string('x',8193));
        Check(OperatorCli.Run([cli.File,"capacity-preview",policyFile],output,error,clock:cli.Clock)==1 && error.ToString().Contains("invalid_capacity",StringComparison.Ordinal),
            "CLI bounds policy bytes before parsing");

        var cas=Fresh("cas");cas.Q.ApplyCapacityPolicy(Generous(),0);var expected=cas.Q.CapacityStatus().Revision;
        var results=await Task.WhenAll(new[]{3000,4000}.Select(limit=>Task.Run(()=>
        {try{new QueueStore(cas.File,cas.Clock).ApplyCapacityPolicy(Generous() with{RetainedSessions=limit},expected);return true;}catch(SwitchboardException e)when(e.Code=="capacity_changed"){return false;}})));
        Check(results.Count(x=>x)==1 && cas.Q.CapacityStatus().Revision==expected+1,"independent writers serialize operational CAS without resetting authorization revision");
    }
}
