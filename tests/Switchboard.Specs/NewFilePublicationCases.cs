using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Switchboard;

internal static class NewFilePublicationCases
{
    internal static async Task RunAsync(string root, Action<bool,string> check)
    {
        void Check(bool value,string label)=>check(value,"atomic publication: "+label);
        var dir=Path.Combine(root,"publication");Directory.CreateDirectory(dir);
        var target=Path.Combine(dir,"shared.bin");var source=Path.Combine(dir,"prepared.bin");
        File.WriteAllText(source,"complete immutable bytes");File.WriteAllText(target,"existing bytes");
        try { NewFilePublication.Publish(source,target); throw new Exception("Expected existing-target refusal"); } catch(IOException) { }
        Check(File.ReadAllText(target)=="existing bytes" && File.Exists(source),"pre-existing target is never replaced and loser keeps its own stage");
        if(!OperatingSystem.IsWindows())
        {
            var link=Path.Combine(dir,"dangling.bin");File.CreateSymbolicLink(link,Path.Combine(dir,"missing.bin"));
            try { NewFilePublication.Publish(source,link);throw new Exception("Expected symlink refusal"); } catch(IOException) { }
            Check(new FileInfo(link).LinkTarget is not null && !File.Exists(Path.Combine(dir,"missing.bin")),"dangling destination is not overwritten or followed");
        }
        var other=Path.Combine(dir,"other");Directory.CreateDirectory(other);
        try { NewFilePublication.Publish(source,Path.Combine(other,"target.bin"));throw new Exception("Expected directory refusal"); } catch(IOException) { }
        Check(!File.Exists(Path.Combine(other,"target.bin")),"cross-directory publication fails before touching target");
        for(var round=0;round<12;round++)
        {
            var destination=Path.Combine(dir,"thread-"+round+".bin");using var barrier=new Barrier(8);
            var outcomes=await Task.WhenAll(Enumerable.Range(0,8).Select(n=>Task.Run(()=>
            {
                var stage=Path.Combine(dir,$"thread-{round}-{n}.stage");var bytes=System.Text.Encoding.UTF8.GetBytes($"winner-{round}-{n}-"+new string((char)('a'+n),4096));
                File.WriteAllBytes(stage,bytes);barrier.SignalAndWait();
                try{NewFilePublication.Publish(stage,destination);return Convert.ToHexString(SHA256.HashData(bytes));}
                catch(IOException){return null;}
                finally{File.Delete(stage);}
            })));
            var winners=outcomes.Where(x=>x is not null).ToArray();
            Check(winners.Length==1 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination)))==winners.Single(),"distinct-byte thread publishers have one preserved winner: "+round);
        }
        var executable=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Environment.GetEnvironmentVariable("DOTNET")??"dotnet";
        var assembly=typeof(NewFilePublicationCases).Assembly.Location;
        var processTarget=Path.Combine(dir,"process.bin");var gate=Path.Combine(dir,"start.gate");var processes=new List<(Process Child,string Hash)>();
        try
        {
            for(var n=0;n<8;n++)
            {
                var stage=Path.Combine(dir,"process-"+n+".stage");var bytes=System.Text.Encoding.UTF8.GetBytes("process-"+n+"-"+new string((char)('A'+n),8192));File.WriteAllBytes(stage,bytes);
                var info=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
                foreach(var arg in new[]{assembly,"--publish-fixture",stage,processTarget,gate})info.ArgumentList.Add(arg);
                processes.Add((Process.Start(info)!,Convert.ToHexString(SHA256.HashData(bytes))));
            }
            File.WriteAllText(gate,"synthetic start");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(processes.Select(x=>x.Child.WaitForExitAsync(timeout.Token)));
            var winners=processes.Where(x=>x.Child.ExitCode==0).ToArray();
            Check(winners.Length==1 && processes.Count(x=>x.Child.ExitCode==17)==7,
                "independent processes report one publisher and seven no-clobber refusals");
            Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(processTarget)))==winners.Single().Hash,
                "independent-process winner bytes remain exact after all competing exits");
        }
        finally
        {
            foreach(var entry in processes){if(!entry.Child.HasExited)entry.Child.Kill(entireProcessTree:true);entry.Child.Dispose();}
        }
        await AdministrativeRaces(dir,Check);
    }

    private static async Task AdministrativeRaces(string directory,Action<bool,string> check)
    {
        string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var inputs=new List<(string Source,string Snapshot,string Digest)>();
        for(var n=0;n<2;n++)
        {
            var source=Path.Combine(directory,"source-"+n+".db");var q=new QueueStore(source);
            foreach(var id in new[]{"sender-"+n,"receiver-"+n})q.RegisterSession(new(id,"synthetic","project-"+n,"/synthetic/"+n,
                QueueStore.HashToken("synthetic-publication-only-"+id),DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()));
            q.SetRoute("sender-"+n,"receiver-"+n,true);q.Send("sender-"+n,new("receiver-"+n,"distinct","distinct synthetic source "+n));
            var snapshot=Path.Combine(directory,"input-"+n+".db");var backup=q.CreateBackup(snapshot);
            inputs.Add((source,snapshot,backup.Sha256));
        }
        check(inputs[0].Digest!=inputs[1].Digest,"administrative races use genuinely different source snapshots");
        var host=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Environment.GetEnvironmentVariable("DOTNET")??"dotnet";
        foreach(var recovery in new[]{false,true})
        {
            var target=Path.Combine(directory,recovery?"recovery-process-race.db":"backup-process-race.db");
            var children=new List<(Process P,Task<string> Output,Task<string> Error)>();
            Process Start(int n)
            {
                var input=inputs[n%2];var info=new ProcessStartInfo(host){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
                var args=recovery?new[]{typeof(QueueStore).Assembly.Location,"admin",input.Snapshot,"restore-quarantined",target,"--sha256",input.Digest}
                    :new[]{typeof(QueueStore).Assembly.Location,"admin",input.Source,"backup",target};
                foreach(var arg in args)info.ArgumentList.Add(arg);return Process.Start(info)!;
            }
            try
            {
                for(var n=0;n<8;n++){var child=Start(n);children.Add((child,child.StandardOutput.ReadToEndAsync(),child.StandardError.ReadToEndAsync()));}
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Task.WhenAll(children.Select(c=>c.P.WaitForExitAsync(deadline.Token)));
                var winners=children.Where(c=>c.P.ExitCode==0).ToArray();
                check(winners.Length==1,$"actual {(recovery?"recovery":"backup")} processes have exactly one publisher");
                foreach(var loser in children.Where(c=>c.P.ExitCode!=0))
                {
                    var code=JsonDocument.Parse(await loser.Error).RootElement.GetProperty("code").GetString();
                    check(code is "backup_destination_exists" or "backup_failed" or "recovery_failed",
                        $"actual {(recovery?"recovery":"backup")} loser reports a publication refusal");
                }
                using var result=JsonDocument.Parse(await winners.Single().Output);var expected=result.RootElement.GetProperty("sha256").GetString();
                check(Hash(target)==expected,$"actual {(recovery?"recovery":"backup")} winner's digest still identifies the final file");
                if(recovery)check(new QueueStore(target).ListSessions().All(x=>x.Status=="revoked"),"concurrently restored winner has no historical authority");
                else check(QueueStore.InspectBackup(target,expected).RequiresQuarantinedRestore,"concurrently published backup keeps its activation fence");
                var before=Hash(target);using var existing=Start(0);var errorRead=existing.StandardError.ReadToEndAsync();var outputRead=existing.StandardOutput.ReadToEndAsync();
                await existing.WaitForExitAsync(deadline.Token);
                check(existing.ExitCode==1 && Hash(target)==before,$"actual {(recovery?"recovery":"backup")} refuses a pre-existing destination without changing its bytes");
                _=await errorRead;_=await outputRead;
                check(!Directory.EnumerateFiles(directory,recovery?".switchboard-recovery-*":".switchboard-backup-*").Any(),
                    $"actual {(recovery?"recovery":"backup")} processes clean only their staging names");
            }
            finally
            {
                foreach(var child in children){if(!child.P.HasExited)child.P.Kill(entireProcessTree:true);child.P.Dispose();}
            }
        }
    }
}
