using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using Switchboard;

internal static class AttachmentCases
{
    public static async Task Run(Action<bool,string> check,string root)
    {
        if (!OperatingSystem.IsLinux()) return;
        var path=Path.Combine(root,"attachment-fixture");
        Directory.CreateDirectory(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var clock=new FakeClock(DateTimeOffset.UtcNow);
        var queue=new QueueStore(Path.Combine(root,"scratch.db"),clock);
        string Token(string id)=>"disposable-test-fixture-key-"+id;
        foreach(var id in new[]{"a","b"})
            queue.RegisterSession(new(id,"synthetic","test","fixture",QueueStore.HashToken(Token(id)),
                clock.GetUtcNow().ToUnixTimeSeconds()+172800));
        async Task<int?> Put(AttachmentStorage store,string caller,byte[] data)
        {
            var ctx=new DefaultHttpContext();
            ctx.Items["switchboard.session"]=caller;
            ctx.Request.Headers.Authorization="Bearer "+Token(caller);
            ctx.Request.ContentType="application/octet-stream";
            ctx.Request.ContentLength=data.Length;
            ctx.Request.Body=new MemoryStream(data);
            var r=await store.Upload(ctx,Convert.ToHexStringLower(SHA256.HashData(data)));
            return (r as IStatusCodeHttpResult)?.StatusCode??200;
        }
        using (var store=new AttachmentStorage(path,queue,clock,8,10,12))
        {
            check(await Put(store,"a",new byte[9])==413,"attachment individual size limit");
            check(await Put(store,"a",new byte[8])==200,"attachment initial upload");
            check(await Put(store,"a",new byte[8])==200,"attachment identical retry");
            check(await Put(store,"a",new byte[3])==507,"attachment sender quota");
            check(await Put(store,"b",new byte[4])==200,"attachment independent sender allowance");
            check(await Put(store,"b",new byte[1])==507,"attachment global quota");
        }
        File.WriteAllText(Path.Combine(path,".partial"),"interrupted");
        using var recovered=new AttachmentStorage(path,queue,clock,8,10,12);
        check(!File.Exists(Path.Combine(path,".partial")) && await Put(recovered,"b",[1])==507,"attachment restart retains quota and clears partial");
        clock.Advance(TimeSpan.FromHours(25));
        check(await Put(recovered,"b",[1])==200 && Directory.GetFiles(path,"*.bin").Length==1,"attachment expiry releases space");
    }
}
