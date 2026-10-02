using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Switchboard;
using Switchboard.Standalone;

internal static class RunnerPublicationCases
{
    internal static async Task RunAsync(Action<bool,string> check)
    {
        if(OperatingSystem.IsLinux())await RunLinuxAsync(check);
    }
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static async Task RunLinuxAsync(Action<bool,string> check)
    {
        var root=Path.Combine(Path.GetTempPath(),"switchboard-receipt-publication-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var processes=new List<(Process Child,int Timeout)>();
        try
        {
            var workspace=Path.Combine(root,"workspace");Directory.CreateDirectory(workspace);
            var executable=Path.Combine(root,"synthetic-copilot");File.WriteAllText(executable,"synthetic fixture; never invoked");
            var database=Path.Combine(root,"broker.db");var q=new QueueStore(database);
            q.PutWorkerProfile(new("worker","copilot-native","synthetic",workspace),q.PolicyStatus().Revision);
            var state=Path.Combine(root,"state");
            Process Start(int timeout)
            {
                var host=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Environment.GetEnvironmentVariable("DOTNET")??"dotnet";
                var info=new ProcessStartInfo(host){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
                foreach(var arg in new[]{typeof(RunnerState).Assembly.Location,"runner","configure","--state",state,"--database",database,
                    "--broker","http://127.0.0.1:12345/mcp","--copilot",executable,"--profile","worker","--timeout-seconds",timeout.ToString()})info.ArgumentList.Add(arg);
                return Process.Start(info)!;
            }
            for(var i=0;i<6;i++)processes.Add((Start(30+i),30+i));
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(processes.Select(p=>p.Child.WaitForExitAsync(deadline.Token)));
            var winners=processes.Where(p=>p.Child.ExitCode==0).ToArray();
            check(winners.Length==1,"runner publication: independent configurations with different bytes have one durable winner");
            foreach(var item in processes.Where(p=>p.Child.ExitCode!=0))
            {
                var error=JsonDocument.Parse(await item.Child.StandardError.ReadToEndAsync()).RootElement.GetProperty("code").GetString();
                check(error is "runner_busy" or "runner_configuration_changed","runner publication: losing process reports bounded busy/conflict without overwrite");
            }
            var reopened=RunnerState.Open(state);
            check(reopened.Configuration.TimeoutSeconds==winners.Single().Timeout,"runner publication: reopening returns the exact winning immutable configuration");
            var config=Path.Combine(state,"runner.json");var before=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(config)));
            using var conflicting=Start(300);await conflicting.WaitForExitAsync(deadline.Token);
            check(conflicting.ExitCode==1 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(config)))==before,
                "runner publication: pre-existing different configuration survives a later process unchanged");
            check(q.PolicyStatus().Requests==0 && q.ListSessions().Count==0,"runner publication: configuration races create no credential, worker or grant");
            check(!Directory.EnumerateFiles(state,"*.stage-*",SearchOption.AllDirectories).Any(),"runner publication: owned receipt stages are cleaned after publication or refusal");
        }
        finally
        {
            foreach(var item in processes){if(!item.Child.HasExited)item.Child.Kill(entireProcessTree:true);item.Child.Dispose();}
            Directory.Delete(root,recursive:true);
        }
    }
}
