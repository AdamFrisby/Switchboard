using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Switchboard;
using Switchboard.Standalone;

internal static class RunnerCases
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) return;
        await RunLinuxAsync(check);
    }
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static async Task RunLinuxAsync(Action<bool, string> check)
    {
        void Check(bool value, string label) => check(value, "trusted runner: " + label);
        async Task Denied(Func<Task> action, string code, string label)
        {
            try { await action(); }
            catch (BridgeException e) when (e.Code == code) { Check(true, label); return; }
            catch (SwitchboardException e) when (e.Code == code) { Check(true, label); return; }
            throw new Exception("Expected " + code + ": " + label);
        }
        var root = Path.Combine(Path.GetTempPath(), "switchboard-runner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const string variable = "SWITCHBOARD_RUNNER_SYNTHETIC_TEST_CREDENTIAL";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            var f = new Fixture(root, "basic"); var runner = f.Configure();
            var npmLoader = Path.Combine(f.Root, "npm-loader.js"); File.WriteAllText(npmLoader, "synthetic known-wrapper fixture; never executed");
            var loaderLink = Path.Combine(f.Root, "copilot-shim"); File.CreateSymbolicLink(loaderLink, npmLoader);
            await Denied(() => { RunnerState.Configure(Path.Combine(f.Root, "wrapper-state"), f.Database, f.Endpoint, npmLoader, "worker"); return Task.CompletedTask; },
                "native_executable_wrapper", "known npm loader is rejected before runner state or session preparation");
            Check(!Directory.Exists(Path.Combine(f.Root, "wrapper-state")), "wrapper rejection writes no runner state");
            foreach (var path in new[] { npmLoader, loaderLink })
                await Denied(() => { _ = new NativeCopilotOptions(path, new TrustedLaunch("synthetic-worker", f.Workspace), f.Worker,
                    Fixture.Credential, new Uri(f.Endpoint), "synthetic", new Dictionary<string, string>()); return Task.CompletedTask; },
                    "native_executable_wrapper", "native admission rejects direct or symlinked npm wrapper before adoption");
            Check(runner.Configuration.Version == 1 && runner.Configuration.Profile.Profile.Workspace == f.Workspace &&
                f.Store.ListSessions().Count == 1 && f.Store.PolicyStatus().Requests == 0,
                "configure freezes trusted profile and grants/registers nothing");
            Check(f.Configure().ConfigurationSha256 == runner.ConfigurationSha256 && RunnerState.Open(f.State).Configuration == runner.Configuration,
                "identical configure and restart retain immutable configuration");
            await Denied(() => { RunnerState.Configure(f.State, f.Database, "http://127.0.0.1:5067/mcp", f.Executable, "worker", 30); return Task.CompletedTask; },
                "runner_configuration_changed", "existing config cannot silently change endpoint");
            await Denied(() => { RunnerState.Configure(Path.Combine(f.Workspace, "state"), f.Database, f.Endpoint, f.Executable, "worker"); return Task.CompletedTask; },
                "runner_path", "state beneath worker workspace is denied");
            var insecure = Path.Combine(f.Root, "insecure"); Directory.CreateDirectory(insecure);
            File.SetUnixFileMode(insecure, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            await Denied(() => { RunnerState.Configure(insecure, f.Database, f.Endpoint, f.Executable, "worker"); return Task.CompletedTask; },
                "runner_state_permissions", "existing shared permissions are refused rather than changed");
            var symlink = Path.Combine(f.Root, "state-link"); Directory.CreateSymbolicLink(symlink, f.State);
            await Denied(() => { RunnerState.Open(symlink); return Task.CompletedTask; }, "runner_path", "symlink state cannot substitute a different receipt store");

            var receipt = f.Prepare(runner, "first");
            Check(receipt.State == "pending" && f.Store.ListRoutes().Count == 0 && runner.Status("first").Readiness is { Ready: false, BlockedBy: "pending" },
                "prepare creates one exact pending request without route authority");
            var files = Directory.GetFiles(f.State, "*", SearchOption.AllDirectories);
            Check(files.Where(x => !x.EndsWith(".runner.lock", StringComparison.Ordinal)).All(x =>
                !File.ReadAllText(x).Contains(Fixture.Credential, StringComparison.Ordinal) && !File.ReadAllText(x).Contains(QueueStore.HashToken(Fixture.Credential), StringComparison.Ordinal)),
                "config and intent/proof receipts retain neither credential nor its hash");
            Check(f.Prepare(RunnerState.Open(f.State), "first").Fingerprint == receipt.Fingerprint && f.Store.PolicyStatus().Requests == 1,
                "restart preparation replay is exact and creates no second request");
            await Denied(() => { runner.Prepare("first", f.Worker, ["recipient"], f.SessionExpiry, f.RouteExpiry + 1, Fixture.Credential); return Task.CompletedTask; },
                "runner_request_changed", "same receipt cannot renew its deadline");
            Environment.SetEnvironmentVariable(variable, Fixture.Credential); var calls = 0;
            await Denied(async () => { await runner.LaunchAsync("first", variable, "Synthetic prompt", _ => { calls++; return Task.FromResult(0); }); },
                "native_approval_unavailable", "pending decision launches nothing");
            Check(calls == 0 && runner.Status("first").Launch == "not_started", "pending refusal does not consume a launch or revoke the unadopted registration");
            f.Store.DecideConnection(receipt.Id, receipt.Fingerprint, receipt.PolicyRevision, true);
            var exit = await runner.LaunchAsync("first", variable, "Synthetic prompt", args =>
            {
                calls++; var parsed = NativeCopilotCommand.Parse(args);
                Check(parsed["approval-request"] == "first" && parsed["approval-fingerprint"] == receipt.Fingerprint &&
                    parsed["workspace"] == f.Workspace && parsed["session"] == f.Worker && parsed["management-tools"] == "false",
                    "launch reuses exact native approval gate with manager tools disabled by default");
                Check(RunnerState.Open(f.State).Status("first").Launch == "admitted_unknown", "admission is durable before native command can create a child");
                f.Store.CloseSession(f.Worker); return Task.FromResult(0);
            });
            Check(exit == 0 && calls == 1 && RunnerState.Open(f.State).Status("first").Launch == "completed", "terminal native outcome survives reopening");
            await Denied(async () => { await RunnerState.Open(f.State).LaunchAsync("first", variable, "Changed prompt", _ => { calls++; return Task.FromResult(0); }); },
                "runner_launch_already_admitted", "completed run is never automatically repeated");
            Check(calls == 1 && Directory.GetFiles(f.State, "*.json", SearchOption.AllDirectories).All(x => !File.ReadAllText(x).Contains("Synthetic prompt", StringComparison.Ordinal)),
                "duplicate launch adds no invocation and prompt is never persisted");

            var uncertain = new Fixture(root, "uncertain"); var second = uncertain.Configure(); var proposed = uncertain.Prepare(second, "second");
            uncertain.Store.DecideConnection(proposed.Id, proposed.Fingerprint, proposed.PolicyRevision, true);
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstLaunch = second.LaunchAsync("second", variable, "Synthetic uncertain prompt", _ => { admitted.SetResult(); return finish.Task; });
            await admitted.Task;
            await Denied(async () => { await RunnerState.Open(uncertain.State).LaunchAsync("second", variable, "retry", _ => Task.FromResult(0)); },
                "runner_launch_already_admitted", "another process view refuses a concurrent admitted launch");
            Check(RunnerState.Open(uncertain.State).Status("second").Launch == "admitted_unknown", "no outcome is reported as explicit uncertainty");
            finish.SetException(new OperationCanceledException());
            try { await firstLaunch; } catch (OperationCanceledException) { }
            Check(RunnerState.Open(uncertain.State).Status("second").Launch == "failed_or_unconfirmed", "cancellation records a bounded failure without inferring no side effects");
            await Denied(async () => { await second.LaunchAsync("second", variable, "retry", _ => Task.FromResult(0)); },
                "runner_launch_already_admitted", "failed or uncertain runs need a fresh approved session");

            var lost = new Fixture(root, "lost-proof"); var third = lost.Configure();
            // Fail proof publication after the broker transaction commits.
            var directory = Path.Combine(lost.State, "requests", RunnerState.Digest("third"));
            Directory.CreateDirectory(Path.GetDirectoryName(directory)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var proofPath = Path.Combine(directory, "proof.json"); Directory.CreateDirectory(proofPath);
            try { lost.Prepare(third, "third"); throw new Exception("Expected proof publication IO failure"); } catch (IOException) { }
            Check(lost.Store.PolicyStatus().Requests == 1 && File.Exists(Path.Combine(directory, "intent.json")), "lost proof leaves one committed request and its original write-ahead intent");
            Directory.Delete(proofPath);
            lost.Store.PutWorkerProfile(new("unrelated", "synthetic", "other", "/synthetic-other"), lost.Store.PolicyStatus().Revision);
            var reconciled = RunnerState.Open(lost.State).Status("third");
            Check(reconciled.Preparation == "prepared" && File.Exists(proofPath) && reconciled.Readiness!.Request.PolicyRevision < lost.Store.PolicyStatus().Revision,
                "restart status recovers exact committed proof even after an unrelated policy change");
            Check(lost.Prepare(RunnerState.Open(lost.State), "third").Fingerprint == reconciled.Readiness!.Request.Fingerprint && lost.Store.PolicyStatus().Requests == 1,
                "exact prepare retry verifies existing binding and never edits its old policy revision");
            await Denied(() => { third.Prepare("third", lost.Worker, ["recipient"], lost.SessionExpiry, lost.RouteExpiry, "different-synthetic-credential-123456789"); return Task.CompletedTask; },
                "immutable_binding", "existing preparation cannot substitute another credential");

            var removed = new Fixture(root, "removed"); var removedRunner = removed.Configure(); removed.Prepare(removedRunner, "removed");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = removed.Database, Pooling = false }.ToString()))
            {
                connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM connection_requests"; command.ExecuteNonQuery();
            }
            Check(removedRunner.Status("removed").Preparation == "record_unavailable", "retained proof distinguishes missing broker record from never-prepared input");
            await Denied(() => { removed.Prepare(removedRunner, "removed"); return Task.CompletedTask; },
                "runner_record_unavailable", "missing previously prepared record is never reconstructed as a new admission");

            var orphan = new Fixture(root, "orphan"); var orphanRunner = orphan.Configure(); var orphanProof = orphan.Prepare(orphanRunner, "orphan");
            orphan.Store.DecideConnection(orphanProof.Id, orphanProof.Fingerprint, orphanProof.PolicyRevision, true);
            var orphanRoot = Path.Combine(orphan.State, "requests", RunnerState.Digest("orphan")); var orphanCalls = 0;
            var orphanOutcome = Path.Combine(orphanRoot, "outcome.json");
            File.WriteAllText(orphanOutcome, JsonSerializer.Serialize(new RunnerLaunchOutcome(1, 0, "completed"), RunnerState.Json));
            await Denied(async () => { await orphanRunner.LaunchAsync("orphan", variable, "retry", _ => { orphanCalls++; return Task.FromResult(0); }); },
                "runner_receipt", "orphan terminal outcome cannot be mistaken for never-launched work");
            File.Delete(orphanOutcome);
            var conflictingProof = Path.Combine(orphanRoot, "proof.json"); var proofNode = JsonNode.Parse(File.ReadAllText(conflictingProof))!;
            proofNode["fingerprint"] = new string('A', 64); File.WriteAllText(conflictingProof, proofNode.ToJsonString());
            await Denied(async () => { await orphanRunner.LaunchAsync("orphan", variable, "retry", _ => { orphanCalls++; return Task.FromResult(0); }); },
                "runner_receipt_changed", "mismatched saved proof cannot be silently replaced before launch");
            Check(orphanCalls == 0, "inconsistent outcome and proof both release no native invocation");

            var changed = new Fixture(root, "changed"); var fourth = changed.Configure(); changed.Prepare(fourth, "fourth");
            changed.Store.PutWorkerProfile(new("worker", NativeCopilotLauncher.Harness, "changed-project", changed.Workspace), changed.Store.PolicyStatus().Revision);
            await Denied(() => { RunnerState.Open(changed.State).Status("fourth"); return Task.CompletedTask; }, "runner_profile_changed", "changed trusted profile cannot silently retarget saved runner state");
            var altered = new Fixture(root, "altered"); var fifth = altered.Configure(); var original = altered.Prepare(fifth, "fifth");
            var intentPath = Path.Combine(altered.State, "requests", RunnerState.Digest("fifth"), "intent.json");
            var node = JsonNode.Parse(File.ReadAllText(intentPath))!; node["expiresAt"] = altered.RouteExpiry + 1; File.WriteAllText(intentPath, node.ToJsonString());
            await Denied(() => { fifth.Status("fifth"); return Task.CompletedTask; }, "runner_request_changed", "changed saved source/deadline cannot adopt a committed request");
            var malformed = Path.Combine(altered.State, "runner.json"); var saved = File.ReadAllText(malformed);
            File.WriteAllText(malformed, saved[..^1] + ",\"version\":1}");
            await Denied(() => { RunnerState.Open(altered.State); return Task.CompletedTask; }, "invalid_protocol", "duplicate configuration fields fail closed");
            File.WriteAllText(malformed, saved);

            var cli = new Fixture(root, "cli"); var output = new StringWriter();
            Check(await RunnerCommand.RunAsync(["configure", "--state", cli.State, "--database", cli.Database, "--broker", cli.Endpoint,
                "--copilot", cli.Executable, "--profile", "worker", "--timeout-seconds", "30"], output) == 0 &&
                JsonDocument.Parse(output.ToString()).RootElement.GetProperty("configured").GetBoolean(), "CLI configures from flags without hand-edited JSON");
            output.GetStringBuilder().Clear();
            var prepareArgs = new[] { "prepare", "--state", cli.State, "--request", "cli-request", "--session", cli.Worker, "--recipients", "recipient",
                "--session-expires-at", DateTimeOffset.FromUnixTimeSeconds(cli.SessionExpiry).ToString("O"), "--expires-at", DateTimeOffset.FromUnixTimeSeconds(cli.RouteExpiry).ToString("O"), "--token-env", variable };
            Check(await RunnerCommand.RunAsync(prepareArgs, output) == 0 && !output.ToString().Contains(Fixture.Credential, StringComparison.Ordinal), "CLI prepares from an existing named credential without printing it");
            output.GetStringBuilder().Clear();
            Check(await RunnerCommand.RunAsync(["status", "--state", cli.State, "--request", "cli-request"], output) == 0 &&
                JsonDocument.Parse(output.ToString()).RootElement.GetProperty("launch").GetString() == "not_started", "CLI status exposes finite readiness and launch state after restart");
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); Directory.Delete(root, recursive: true); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private sealed class Fixture
    {
        internal const string Credential = "synthetic-runner-credential-1234567890123456";
        internal string Root { get; }
        internal string State => Path.Combine(Root, "state");
        internal string Database => Path.Combine(Root, "broker.db");
        internal string Workspace => Path.Combine(Root, "workspace");
        internal string Executable => Path.Combine(Root, "fake-copilot");
        internal string Endpoint => "http://127.0.0.1:5066/mcp";
        internal string Worker { get; } = Guid.NewGuid().ToString("D");
        internal long SessionExpiry { get; } = DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds();
        internal long RouteExpiry { get; } = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        internal QueueStore Store { get; }
        internal Fixture(string root, string name)
        {
            Root = Path.Combine(root, name); Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Workspace); File.WriteAllText(Executable, "synthetic fixture only; never executed");
            Store = new(Database);
            Store.PutWorkerProfile(new("worker", NativeCopilotLauncher.Harness, "synthetic-worker", Workspace), Store.PolicyStatus().Revision);
            Store.PutWorkerProfile(new("recipient", "synthetic", "synthetic-recipient", "/synthetic-recipient"), Store.PolicyStatus().Revision);
            Store.SetProfileCeiling("worker", "recipient", true, Store.PolicyStatus().Revision);
            Store.RegisterSession(new("recipient", "synthetic", "synthetic-recipient", "/synthetic-recipient", QueueStore.HashToken("synthetic-recipient-credential-123456789"), SessionExpiry));
            Store.BindWorkerSession("recipient", "recipient", Store.PolicyStatus().Revision);
        }
        internal RunnerState Configure() => RunnerState.Configure(State, Database, Endpoint, Executable, "worker", 30);
        internal ConnectionApproval Prepare(RunnerState state, string request) => state.Prepare(request, Worker, ["recipient"], SessionExpiry, RouteExpiry, Credential);
    }
}
