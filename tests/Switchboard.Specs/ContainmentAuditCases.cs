using Microsoft.Data.Sqlite;
using Switchboard;

internal static class ContainmentAuditCases
{
    internal static async Task RunAsync(string root, Action<bool,string> check)
    {
        void Check(bool value,string label)=>check(value,"containment audit: "+label);
        long Count(string file,string table="audit")
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());db.Open();
            using var c=db.CreateCommand();c.CommandText="SELECT count(*) FROM "+table;return (long)c.ExecuteScalar()!;
        }
        (QueueStore Q,FakeClock Clock,string File) Fresh(string name)
        {
            var file=Path.Combine(root,"containment-"+name+".db");var clock=new FakeClock(DateTimeOffset.UtcNow);var q=new QueueStore(file,clock);
            foreach(var id in new[]{"a","b","manager"})q.RegisterSession(new(id,"synthetic","p","/synthetic/p",QueueStore.HashToken("synthetic-containment-only-"+id),clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()));
            return(q,clock,file);
        }
        void Policy(QueueStore q,FakeClock clock)
        {
            q.PutWorkerProfile(new("p","synthetic","p","/synthetic/p"),q.PolicyStatus().Revision);
            q.SetProfileCeiling("p","p",true,q.PolicyStatus().Revision);
            q.BindWorkerSession("a","p",q.PolicyStatus().Revision);q.BindWorkerSession("b","p",q.PolicyStatus().Revision);
            q.CreateManagerScope(new("scope","manager","owner-pinned","p",["p"],clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds()),q.PolicyStatus().Revision);
        }
        var revoke=Fresh("revoke");var initial=Count(revoke.File);
        await Task.WhenAll(Enumerable.Range(0,12).Select(_=>Task.Run(()=>revoke.Q.Revoke("a"))));
        Check(Count(revoke.File)==initial+1,"concurrent repeated session revocation records one terminal transition");
        new QueueStore(revoke.File,revoke.Clock).Revoke("a");revoke.Q.Revoke("unknown");
        Check(Count(revoke.File)==initial+1,"restarted and unknown no-op revokes do not consume audit headroom");
        Check(revoke.Q.ListSessions().Single(s=>s.Id=="a").Status=="revoked","idempotence does not restore authority");

        var bootstrapFile=Path.Combine(root,"containment-bootstrap.db");var bootstrapClock=new FakeClock(DateTimeOffset.UtcNow);
        var bootstrap=new QueueStore(bootstrapFile,bootstrapClock);
        bootstrap.Bootstrap(new([new("bootstrap","synthetic","p","/synthetic/p",QueueStore.HashToken("synthetic-bootstrap-duplicate-only"),bootstrapClock.GetUtcNow().AddHours(1).ToUnixTimeSeconds())],[],["bootstrap","bootstrap"]));
        Check(Count(bootstrapFile)==3 && bootstrap.ListSessions().Single().Status=="revoked","duplicate bootstrap revocation records one transition plus registration and bootstrap summary");

        var route=Fresh("route");initial=Count(route.File);
        route.Q.SetRoute("a","b",false);Check(Count(route.File)==initial,"absent direct and managed route denial is an audited-state no-op");
        route.Q.SetRoute("a","b",true);initial=Count(route.File);
        route.Q.SetRoute("a","b",false);route.Q.SetRoute("a","b",false);
        Check(Count(route.File)==initial+1 && route.Q.ListRoutes().Count==0,"first route denial persists once and retries cannot grant access");

        var ownership=Fresh("residual-owner");Policy(ownership.Q,ownership.Clock);
        var request=ownership.Q.RequestConnections(new("request","a",["b"],ownership.Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(),ownership.Q.PolicyStatus().Revision));
        ownership.Q.DecideConnection(request.Id,request.Fingerprint,request.PolicyRevision,true,"manager","scope");
        ownership.Q.CloseSession("b");initial=Count(ownership.File);
        Check(Count(ownership.File,"managed_routes")==1,"closed recipient leaves separately tracked managed ownership to reconcile");
        ownership.Q.SetRoute("a","b",false);
        Check(Count(ownership.File)==initial+1 && Count(ownership.File,"managed_routes")==0,"ownership-only route denial remains a real auditable change");
        ownership.Q.SetRoute("a","b",false);Check(Count(ownership.File)==initial+1,"ownership-only denial replay is bounded");

        var sub=Fresh("subscription");sub.Q.SetRoute("a","b",true);var protector=new SecretProtector(new byte[32]);
        const string url="https://synthetic.invalid/callback";
        sub.Q.SaveVerifiedSubscription("b",url,"whsec_"+Convert.ToBase64String(new byte[32]),sub.Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(),protector);
        sub.Q.Send("a",new("b","event","synthetic"));var delivery=sub.Q.ClaimEvent(protector)!;initial=Count(sub.File);
        sub.Q.Unsubscribe("b",url);sub.Q.Unsubscribe("b",url);sub.Q.Unsubscribe("b","https://synthetic.invalid/missing");
        sub.Q.CompleteEvent(delivery,new(true,false,202));
        Check(Count(sub.File)==initial+1 && sub.Q.EventState(delivery.Id)=="cancelled","stop cancels leased callback once and late completion remains fenced");
        sub.Q.Revoke("b");initial=Count(sub.File);
        try{sub.Q.Unsubscribe("b",url);throw new Exception("Expected unauthorized");}catch(SwitchboardException e)when(e.Code=="unauthorized"){}
        Check(Count(sub.File)==initial,"no-op optimization still checks current caller authority");

        var ceiling=Fresh("ceiling");Policy(ceiling.Q,ceiling.Clock);
        ceiling.Q.SetProfileCeiling("p","p",false,ceiling.Q.PolicyStatus().Revision);var revision=ceiling.Q.PolicyStatus().Revision;initial=Count(ceiling.File);
        ceiling.Q.SetProfileCeiling("p","p",false,revision);
        Check(ceiling.Q.PolicyStatus().Revision==revision && Count(ceiling.File)==initial,"repeated missing ceiling denial neither consumes audit nor stales unrelated requests");
        try{ceiling.Q.SetProfileCeiling("p","p",false,revision-1);throw new Exception("Expected policy_changed");}catch(SwitchboardException e)when(e.Code=="policy_changed"){}
        Check(ceiling.Q.PolicyStatus().Revision==revision,"idempotent deny retains expected-policy revision fencing");

        var prune=Fresh("prune");Policy(prune.Q,prune.Clock);initial=Count(prune.File);
        Check(prune.Q.PruneConnectionRequests()==0 && Count(prune.File)==initial,"empty policy prune appends no audit record");
        prune.Q.CloseSession("manager");prune.Clock.Advance(TimeSpan.FromDays(8));initial=Count(prune.File);
        Check(prune.Q.PruneConnectionRequests()==0 && Count(prune.File,"manager_scopes")==0 && Count(prune.File)==initial+1,"scope-only prune remains auditable even when zero request rows were removed");
        prune.Q.PruneConnectionRequests();Check(Count(prune.File)==initial+1,"scope-only prune replay consumes no further audit");

        var closed=Fresh("closed-manager");Policy(closed.Q,closed.Clock);
        var approved=closed.Q.RequestConnections(new("approved","a",["b"],closed.Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(),closed.Q.PolicyStatus().Revision));
        closed.Q.DecideConnection(approved.Id,approved.Fingerprint,approved.PolicyRevision,true,"manager","scope");closed.Q.CloseSession("manager");
        closed.Q.Send("a",new("b","accepted","synthetic accepted under closed manager"));initial=Count(closed.File);
        closed.Q.Revoke("manager");closed.Q.Revoke("manager");
        Check(Count(closed.File)==initial+1 && closed.Q.ReadInbox("b").Count==0,"security revocation after normal manager close still cancels derived work exactly once");
    }
}
