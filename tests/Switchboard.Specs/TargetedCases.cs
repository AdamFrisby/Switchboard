using Switchboard;

internal static class TargetedCases
{
    public static void Run(Action<bool,string> check, string root)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var q = new QueueStore(Path.Combine(root,"targeted.db"),clock);
        foreach (var id in new[]{"a","b","c"})
            q.RegisterSession(new(id,"synthetic","test","/test",QueueStore.HashToken("synthetic-"+id),
                clock.GetUtcNow().ToUnixTimeSeconds()+3600));
        q.SetRoute("a","b",true);
        q.SetRoute("a","c",true);
        var old = q.Send("a",new("b","old","older")).MessageId;
        clock.Advance(TimeSpan.FromSeconds(1));
        var id2 = q.Send("a",new("b","new","fresh")).MessageId;
        check(q.ReadMessage("c",id2).Count==0 && q.ReadMessage("b","msg_"+new string('0',32)).Count==0,"foreign and missing look identical");
        try { q.ReadMessage("b",""); throw new Exception("invalid ID fell through"); }
        catch (SwitchboardException ex) when(ex.Code=="invalid_argument") {}
        var claims = Enumerable.Range(0,6).AsParallel().WithDegreeOfParallelism(4)
            .SelectMany(_=>q.ReadMessage("b",id2)).ToList();
        check(claims.Count==1 && claims.Single().MessageId==id2,"one concurrent exact claim");
        check(q.ReadMessage("b",id2).Count==0 && q.ReadInbox("b",1).Single().MessageId==old,"leased target never falls through to FIFO");
        clock.Advance(TimeSpan.FromSeconds(61));
        var again=q.ReadMessage("b",id2).Single();
        try { q.Acknowledge("b",id2,claims.Single().LeaseReceipt); throw new Exception("stale ack accepted"); }
        catch (SwitchboardException ex) when(ex.Code=="stale_lease") {}
        q.Acknowledge("b",id2,again.LeaseReceipt);
        check(q.ReadMessage("b",id2).Count==0 && q.Send("a",new("b","new","fresh")).Duplicate,"processed target remains deduplicated");
        var stale=q.Send("a",new("b","short","expired",TtlSeconds:1)).MessageId;
        clock.Advance(TimeSpan.FromSeconds(2));
        check(q.ReadMessage("b",stale).Count==0,"expired ID excluded");
        q.SetRoute("a","b",false);
        check(q.ReadMessage("b",old).Count==0,"removed route excludes target");
        var other=q.Send("a",new("c","other","blocked")).MessageId;
        q.Revoke("a");
        check(q.ReadMessage("c",other).Count==0,"revoked sender excluded");
    }
}
