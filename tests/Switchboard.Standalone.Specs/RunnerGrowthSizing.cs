using System.Diagnostics;
using System.Text.Json;
using Switchboard;
using Switchboard.Standalone;

/// <summary>Optional real receipt storage measurement. Cohorts model daily churn counts;
/// the runner's real clock is not replaced and no native/provider process is launched.</summary>
internal static class RunnerGrowthSizing
{
    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux receipt measurement only");
        await RunLinuxAsync();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static async Task RunLinuxAsync()
    {
        const long MiB = 1024 * 1024;
        const string variable = "SWITCHBOARD_SYNTHETIC_GROWTH_CREDENTIAL";
        var prior = Environment.GetEnvironmentVariable(variable);
        var root = Path.GetFullPath(Path.Combine("artifacts", "runner-growth-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var output = Path.Combine(root, "runner-growth-results.json");
        var database = Path.Combine(root, "broker.db"); var store = new QueueStore(database);
        var executable = Path.Combine(root, "fake-native"); File.WriteAllText(executable, "Synthetic injected delegate; never executed");
        var clock = Stopwatch.StartNew(); var checks = 0; var complete = 0; var calls = 0;
        var observations = new List<object>(); var roots = new List<string>();
        var expires = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        string? firstRequest = null; string? firstRoot = null; string? firstDigest = null;
        void Check(bool value, string label)
        { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS runner growth: " + label); }
        (int Files, int Directories, long Bytes) Size(string path)
        {
            var files = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
            return (files.Length, Directory.GetDirectories(path, "*", SearchOption.AllDirectories).Length + 1,
                files.Sum(x => new FileInfo(x).Length));
        }
        string ReceiptDigest(string state, string request)
        {
            var folder = Path.Combine(state, "requests", RunnerState.Digest(request));
            return RunnerState.Digest(Directory.GetFiles(folder).Order(StringComparer.Ordinal)
                .Select(x => new { name = Path.GetFileName(x), bytes = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(x))) }).ToArray());
        }
        void Save(string status, string? stopped = null) => File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            schema = 1, status, stopped, productionBaseline = "00ad0a86b53df19bf8242a9238a19fa53bfc4851",
            synthetic = true, realNativeOrProviderCalls = 0, injectedInvocations = calls,
            targetCohorts = 16, completedCohorts = complete, workersPerCohort = 70, projectRoots = 15,
            represents = "counts for16 daily cohorts; actual receipt deadlines use real wall clock, not simulated16-day runner execution",
            timeBoundSeconds = 900, diskStopBytes = 512 * MiB, requiredFreeDiskBytes = 1024 * MiB,
            realSeconds = clock.Elapsed.TotalSeconds, checks, observations
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        void Guard()
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(15)) throw new Bound("runtime_bound");
            if (new DriveInfo(root).AvailableFreeSpace < 1024 * MiB) throw new Bound("free_space_reserve");
            if (Size(root).Bytes >= 512 * MiB) throw new Bound("directory_disk_bound");
        }
        try
        {
            for (var p = 0; p < 15; p++)
            {
                var workspace = Path.Combine(root, "workspace-" + p); Directory.CreateDirectory(workspace);
                var profile = "profile-" + p;
                store.PutWorkerProfile(new(profile, NativeCopilotLauncher.Harness, "project-" + p, workspace, MaxRouteSeconds: 86400), store.PolicyStatus().Revision);
                store.SetProfileCeiling(profile, profile, true, store.PolicyStatus().Revision);
                store.RegisterSession(new("recipient-" + p, NativeCopilotLauncher.Harness, "project-" + p, workspace,
                    QueueStore.HashToken("synthetic-recipient-growth-" + p), expires));
                store.BindWorkerSession("recipient-" + p, profile, store.PolicyStatus().Revision);
                var state = Path.Combine(root, "state-" + p); roots.Add(state);
                RunnerState.Configure(state, database, "http://127.0.0.1:5066/mcp", executable, profile, 30);
            }
            Check(calls == 0 && roots.All(x => Directory.GetFiles(x, "*.json").Length == 1), "configure creates only immutable runner config");
            for (var cohort = 0; cohort < 16; cohort++)
            {
                Guard();
                for (var w = 0; w < 70; w++)
                {
                    // Capacity/disk sampling at finite cohort boundaries; free space and time each receipt.
                    if (clock.Elapsed > TimeSpan.FromMinutes(15)) throw new Bound("runtime_bound");
                    if (new DriveInfo(root).AvailableFreeSpace < 1024 * MiB) throw new Bound("free_space_reserve");
                    var state = roots[w % 15]; var runner = RunnerState.Open(state);
                    var request = $"growth-{cohort}-{w}"; var session = Guid.NewGuid().ToString("D");
                    var token = "synthetic-growth-only-" + session;
                    var approval = runner.Prepare(request, session, ["recipient-" + w % 15], expires, expires, token);
                    store.DecideConnection(approval.Id, approval.Fingerprint, approval.PolicyRevision, true);
                    Environment.SetEnvironmentVariable(variable, token);
                    await runner.LaunchAsync(request, variable, "Synthetic receipt sizing only", _ =>
                    { calls++; store.CloseSession(session); return Task.FromResult(0); });
                    if (firstRequest is null) { firstRequest = request; firstRoot = state; firstDigest = ReceiptDigest(state, request); }
                }
                complete++; Guard();
                var sizes = roots.Select((x, p) => { var size = Size(x); return new { project = p, size.Files, size.Directories, logicalBytes = size.Bytes,
                    receipts = Directory.GetDirectories(Path.Combine(x, "requests")).Length }; }).ToArray();
                Check(sizes.Sum(x => x.receipts) == complete * 70 && sizes.Sum(x => x.Files) == complete * 280 + 30,
                    "four immutable files per completed receipt grow without removal");
                var reopened = RunnerState.Open(firstRoot!);
                Check(reopened.Status(firstRequest!).Launch == "completed" && ReceiptDigest(firstRoot!, firstRequest!) == firstDigest,
                    "reopening after another cohort preserves earliest completed receipt bytes");
                try { await reopened.LaunchAsync(firstRequest!, variable, "Must never invoke", _ => { calls++; return Task.FromResult(0); }); throw new Exception("Duplicate admitted launch"); }
                catch (BridgeException error) when (error.Code == "runner_launch_already_admitted") { Check(true, "growth never permits a duplicate native admission"); }
                observations.Add(new { completedCohorts = complete, receipts = complete * 70, calls,
                    realSeconds = clock.Elapsed.TotalSeconds, logicalBytes = sizes.Sum(x => x.logicalBytes), files = sizes.Sum(x => x.Files),
                    directories = sizes.Sum(x => x.Directories), largestRootReceipts = sizes.Max(x => x.receipts), roots = sizes });
                Save("in_progress"); Console.WriteLine($"RUNNER cohorts={complete} receipts={complete * 70} bytes={sizes.Sum(x => x.logicalBytes)} real={clock.Elapsed.TotalSeconds:F1}s");
            }
            Check(calls == 1120 && store.ListSessions().Count(x => x.Status == "closed") == 1120,
                "all1120 injected native outcomes close exact sessions without real child or provider calls");
            Check(roots.SelectMany(x => Directory.GetFiles(x, "*.json", SearchOption.AllDirectories)).All(x =>
                !File.ReadAllText(x).Contains("synthetic-growth-only-", StringComparison.Ordinal)
                && !File.ReadAllText(x).Contains("Synthetic receipt sizing only", StringComparison.Ordinal)),
                "saved runner receipts contain neither synthetic credential nor prompt");
            Save("completed"); Console.WriteLine($"RUNNER {checks} checks passed; results={output}");
        }
        catch (Bound bound) { Save("partial", bound.Code); Environment.ExitCode = 3; Console.WriteLine("RUNNER bounded partial: " + bound.Code + "; " + output); }
        catch { Save("failed"); throw; }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }
    private sealed class Bound(string code) : Exception { internal string Code { get; } = code; }
}
