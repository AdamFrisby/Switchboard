using Switchboard;
using Microsoft.Data.Sqlite;

internal static class ClosureCases
{
    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var clock = new ClosureClock(DateTimeOffset.UtcNow);
        string Token(string id) => "synthetic-close-credential-" + id + new string('x', 24);
        SessionBinding Binding(string id, int seconds = 3600) => new(id, "synthetic-close", "synthetic-project", "/synthetic/workspace", QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds());
        (QueueStore Store, string Path) Fresh(string name)
        {
            var path = System.IO.Path.Combine(root, "closure-" + name + ".db");
            var store = new QueueStore(path, clock);
            foreach (var id in new[] { "a", "b", "c", "d" }) store.RegisterSession(Binding(id, id == "a" ? 10 : 3600));
            store.SetRoute("a", "b", true); store.SetRoute("b", "a", true);
            return (store, path);
        }
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException e) when (e.Code == code) { check(true,label); return; } throw new Exception("Expected " + code + ": " + label); }
        var legacyPath=System.IO.Path.Combine(root,"closure-legacy.db");
        using(var oldDb=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=legacyPath }.ToString()))
        {
            oldDb.Open(); using var command=oldDb.CreateCommand();
            command.CommandText="CREATE TABLE sessions(id TEXT PRIMARY KEY,harness TEXT NOT NULL,project TEXT NOT NULL,workspace TEXT NOT NULL,token_hash TEXT NOT NULL UNIQUE,expires_at INTEGER NOT NULL,revoked INTEGER NOT NULL DEFAULT 0)";
            command.ExecuteNonQuery();
        }
        var migrated=new QueueStore(legacyPath,clock); migrated.RegisterSession(Binding("legacy")); migrated.CloseSession("legacy");
        check(new QueueStore(legacyPath,clock).ListSessions().Single().Status=="closed","legacy session schema migrates atomically and closed state survives reopen");
        var (store,path) = Fresh("durable");
        var sent = store.Send("a", new("b","accepted","survive normal exit", TtlSeconds: 60));
        var before = store.InspectMessages(messageId:sent.MessageId,includeBody:true).Single();
        store.CloseSession("a"); store.CloseSession("a");
        check(store.ListSessions().Single(s=>s.Id=="a").Status=="closed", "normal close is irreversible and idempotent");
        Denied(()=>store.Authenticate(Token("a")),"unauthorized","closed credential cannot authenticate");
        Denied(()=>store.Send("a",new("b","new","forbidden")),"unauthorized","already authenticated in-flight sender cannot send after close");
        Denied(()=>store.Send("b",new("a","closed-target","forbidden")),"unauthorized","closed target cannot receive new accepted work");
        Denied(()=>store.ReadInbox("a"),"unauthorized","closed session cannot read its retained inbox");
        clock.Advance(TimeSpan.FromSeconds(11)); store = new QueueStore(path,clock);
        var delivered = store.ReadInbox("b").Single(); store.Acknowledge("b",delivered.MessageId,delivered.LeaseReceipt);
        var after = store.InspectMessages(messageId:sent.MessageId,includeBody:true).Single();
        check(after.State=="processed" && after.Sender=="a" && after.Body==before.Body && after.ExpiresAt==before.ExpiresAt,
            "accepted outgoing survives sender close, credential expiry and restart without changing provenance or deadline");
        store.RegisterSession(Binding("a",10) with { ExpiresAt = before.CreatedAt + 10 });
        Denied(()=>store.Authenticate(Token("a")),"unauthorized","repeating immutable registration cannot reopen a closed principal");

        var (deadline,_) = Fresh("deadline");
        var expiring=deadline.Send("a",new("b","deadline","expires",TtlSeconds:60,ExpiresAt:clock.GetUtcNow().AddSeconds(3).ToUnixTimeSeconds()));
        deadline.CloseSession("a"); clock.Advance(TimeSpan.FromSeconds(4));
        check(deadline.ReadInbox("b").Count==0 && deadline.InspectMessages(messageId:expiring.MessageId).Single().State=="expired", "close never extends the frozen absolute message deadline");

        var (policy,_) = Fresh("policy");
        var pending=policy.Send("a",new("b","policy","held")); policy.CloseSession("a"); policy.SetRoute("a","b",false);
        check(policy.ReadInbox("b").Count==0,"current route denial still blocks closed-sender delivery");
        policy.SetRoute("a","b",true); var lease=policy.ReadInbox("b").Single(); policy.SetRoute("a","b",false);
        Denied(()=>policy.Acknowledge("b",pending.MessageId,lease.LeaseReceipt),"route_denied","current route denial still blocks closed-sender processing acknowledgement");
        policy.SetRoute("a","b",true); policy.Revoke("a"); policy.CloseSession("a");
        check(policy.ListSessions().Single(s=>s.Id=="a").Status=="revoked" && policy.InspectMessages(messageId:pending.MessageId).Single().State=="revoked", "late normal close cannot rehabilitate explicit revocation");
        Denied(()=>policy.Handover("a","c"),"unauthorized","revoked predecessor cannot transfer queued authority to a successor");

        var (handover,handoverPath)=Fresh("handover");
        var inbound=handover.Send("b",new("a","incoming","move inbox"));
        var outgoing=handover.Send("a",new("b","outgoing","keep sender provenance"));
        var old=handover.ReadInbox("a").Single();
        check(handover.Handover("a","c")==1,"active predecessor handover transfers one live lease");
        check(handover.ListSessions().Single(s=>s.Id=="a").Status=="closed","handover closes rather than security-revokes predecessor");
        check(handover.ReadInbox("c").Count==0,"handover never copies successor routes");
        handover.SetRoute("b","c",true); var moved=handover.ReadInbox("c").Single();
        check(moved.OriginalRecipient=="a" && moved.Recipient=="c" && moved.LeaseReceipt!=old.LeaseReceipt,"handover retains original recipient and fences predecessor lease");
        Denied(()=>handover.Acknowledge("a",inbound.MessageId,old.LeaseReceipt),"unauthorized","old closed recipient cannot acknowledge after handover");
        Denied(()=>handover.Acknowledge("c",inbound.MessageId,old.LeaseReceipt),"stale_lease","successor cannot use predecessor receipt");
        handover.Acknowledge("c",inbound.MessageId,moved.LeaseReceipt);
        check(handover.ReadInbox("b").Single().MessageId==outgoing.MessageId,"handover preserves predecessor accepted outgoing message");
        check(handover.Handover("a","c")==0,"same successor handover retry is idempotent");
        Denied(()=>handover.Handover("a","d"),"handover_conflict","overlapping successor cannot silently replace prior handover");
        handover=new QueueStore(handoverPath,clock);
        Denied(()=>handover.Handover("a","d"),"handover_conflict","handover winner survives restart");
        check(handover.ListSessions().Single(s=>s.Id=="a").SuccessorId=="c","operator can recover the exact committed successor after restart");

        var (events,_)=Fresh("events");
        var protector=new SecretProtector(Enumerable.Range(0,32).Select(n=>(byte)n).ToArray());
        var secret="whsec_"+Convert.ToBase64String(Enumerable.Repeat((byte)7,32).ToArray());
        events.SaveVerifiedSubscription("b","https://callbacks.example.com/inbox",secret,clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(),protector);
        events.Send("a",new("b","wake","accepted")); events.CloseSession("a"); clock.Advance(TimeSpan.FromSeconds(11));
        check(events.ClaimEvent(protector) is not null,"accepted-message Events remain dispatchable after sender close and credential expiry");
        events.CloseSession("b");
        check(events.ClaimEvent(protector) is null,"closed recipient disables its callbacks");

        var (leaseClose,_) = Fresh("recipient-close");
        var incomingClose=leaseClose.Send("b",new("a","pending-inbox","retain for successor"));
        var closedLease=leaseClose.ReadInbox("a").Single(); leaseClose.CloseSession("a");
        check(leaseClose.InspectMessages(messageId:incomingClose.MessageId).Single().State=="pending", "normal recipient close fences its outstanding lease without deleting pending inbox work");
        Denied(()=>leaseClose.Acknowledge("a",incomingClose.MessageId,closedLease.LeaseReceipt),"unauthorized","closed recipient cannot complete a former processing lease");
        check(leaseClose.Overview().ClosedSessions==1,"operator overview distinguishes closed from active and revoked sessions");
        using var cliOutput=new StringWriter();
        check(OperatorCli.Run([System.IO.Path.Combine(root,"closure-recipient-close.db"),"close","b"],cliOutput)==0 && cliOutput.ToString().Contains("closed"),"trusted operator CLI exposes explicit normal closure without a model-facing tool");

        for(var iteration=0;iteration<8;iteration++)
        {
            var (racer,_)=Fresh("race-"+iteration);
            SendReceipt? accepted=null;
            await Task.WhenAll(Task.Run(()=>racer.CloseSession("a")),Task.Run(()=>{try { accepted=racer.Send("a",new("b","race","immutable")); } catch(SwitchboardException e) when(e.Code=="unauthorized") { } }));
            var rows=racer.InspectMessages();
            check(accepted is null ? rows.Count==0 : rows.Count==1 && racer.ReadInbox("b").Single().MessageId==accepted.MessageId,"send/close serializes as acceptance-before-close or denial: "+iteration);
            await Task.WhenAll(Task.Run(()=>racer.CloseSession("a")),Task.Run(()=>racer.Revoke("a")));
            check(racer.ListSessions().Single(s=>s.Id=="a").Status=="revoked" && racer.ReadInbox("b").Count==0,"close/revoke race never restores sender eligibility: "+iteration);

            var (handoverRace,_)=Fresh("handover-race-"+iteration);
            var forTransfer=handoverRace.Send("b",new("a","handover","one recipient only"));
            var winners=await Task.WhenAll(new[]{"c","d"}.Select(target=>Task.Run(()=>
            { try { return handoverRace.Handover("a",target)==1 ? target : null; } catch(SwitchboardException e) when(e.Code=="handover_conflict") { return null; } })));
            check(winners.Count(w=>w is not null)==1 && handoverRace.InspectMessages(messageId:forTransfer.MessageId).Single().Recipient==winners.Single(w=>w is not null),"overlapping handovers commit one durable successor: "+iteration);

            var (ackRace,_)=Fresh("ack-race-"+iteration);
            var forAck=ackRace.Send("a",new("b","ack-close","fenced")); var ackLease=ackRace.ReadInbox("b").Single();
            await Task.WhenAll(Task.Run(()=>ackRace.CloseSession("b")),Task.Run(()=>
            { try { ackRace.Acknowledge("b",forAck.MessageId,ackLease.LeaseReceipt); } catch(SwitchboardException e) when(e.Code=="unauthorized") { } }));
            check(ackRace.InspectMessages(messageId:forAck.MessageId).Single().State is "processed" or "pending", "ack/recipient-close serializes with no live obsolete lease: "+iteration);

            var (revokeRace,_)=Fresh("handover-revoke-"+iteration);
            var original=revokeRace.Send("b",new("a","revoke","race"));
            await Task.WhenAll(Task.Run(()=>revokeRace.Revoke("a")),Task.Run(()=>
            { try { revokeRace.Handover("a","c"); } catch(SwitchboardException e) when(e.Code=="unauthorized") { } }));
            var row=revokeRace.InspectMessages(messageId:original.MessageId).Single();
            check(revokeRace.ListSessions().Single(s=>s.Id=="a").Status=="revoked" &&
                ((row.Recipient=="a" && row.State=="revoked") || (row.Recipient=="c" && row.State=="pending")),
                "revoke/handover serializes: revocation-before-transfer denies, committed transfer keeps new recipient: "+iteration);
        }
    }
    private sealed class ClosureClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow()=>now; public void Advance(TimeSpan amount)=>now+=amount; }
}
