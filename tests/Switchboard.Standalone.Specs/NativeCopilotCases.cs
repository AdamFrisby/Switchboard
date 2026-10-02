using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Switchboard;
using Switchboard.Standalone;

/// <summary>Owned synthetic loopback broker and a fake executable; never reads real provider keys.</summary>
internal static class NativeCopilotCases
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("SKIP native Copilot inherited-FD cases: Linux only"); return; }
        var root = Directory.CreateTempSubdirectory("switchboard-native-specs-").FullName;
        var workspace = Path.Combine(root, "workspace"); Directory.CreateDirectory(workspace);
        var database = Path.Combine(root, "synthetic.db");
        var executable = Path.Combine(root, "fake-copilot");
        await File.WriteAllTextAsync(executable, FakeCli);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var app = SwitchboardApp.Build([], new()
        {
            ["Switchboard:Database"] = database, ["Switchboard:EventsEnabled"] = "false", ["Logging:LogLevel:Default"] = "Warning"
        });
        app.Urls.Add("http://127.0.0.1:0");
        var omitLifecycle = false;
        Action? afterSessionInfo = null;
        app.Use(async (context, next) =>
        {
            if (omitLifecycle) context.Response.OnStarting(() => { context.Response.Headers.Remove("Switchboard-Session-Lifecycle"); return Task.CompletedTask; });
            if (context.Request.Headers["Mcp-Name"] == "switchboard_session_info" && afterSessionInfo is not null)
                context.Response.OnStarting(() => { var action = afterSessionInfo; afterSessionInfo = null; action?.Invoke(); return Task.CompletedTask; });
            await next();
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var endpoint = new Uri(address + "/mcp");
        var queue = app.Services.GetRequiredService<QueueStore>();
        var launch = new TrustedLaunch("synthetic-native-project", workspace);
        Dictionary<string, string> Provider() => new()
        {
            ["COPILOT_PROVIDER_BASE_URL"] = "http://127.0.0.1:1/v1", ["COPILOT_PROVIDER_TYPE"] = "openai",
            ["COPILOT_PROVIDER_WIRE_API"] = "completions", ["COPILOT_MODEL"] = "synthetic-native-only",
            ["COPILOT_PROVIDER_MAX_PROMPT_TOKENS"] = "32768", ["COPILOT_PROVIDER_MAX_OUTPUT_TOKENS"] = "64"
        };
        (string Id, string Token) Register(string? project = null, string? directory = null, string? harness = null, long? expiry = null)
        {
            var id = Guid.NewGuid().ToString("D"); var token = "synthetic-native-" + Guid.NewGuid().ToString("N");
            queue.RegisterSession(new(id, harness ?? NativeCopilotLauncher.Harness, project ?? launch.Project, directory ?? launch.Workspace,
                QueueStore.HashToken(token), expiry ?? DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()));
            return (id, token);
        }
        NativeCopilotOptions Options((string Id, string Token) s, string mode = "normal", string? path = null, Uri? broker = null,
            TrustedLaunch? binding = null, Dictionary<string, string>? provider = null, TimeSpan? duration = null, bool management = false, NativeApprovalRequirement? approval = null) =>
            new(path ?? executable, binding ?? launch, s.Id, s.Token, broker ?? endpoint,
                JsonSerializer.Serialize(new { mode, marker = Path.Combine(root, s.Id + ".started") }), provider ?? Provider(),
                TimeSpan.FromSeconds(3), duration ?? TimeSpan.FromSeconds(6), enableManagementTools: management, approvalRequirement: approval);
        bool Closed(string id) => queue.ListSessions().Single(s => s.Id == id).Status == "closed";
        bool Revoked(string id) => queue.ListSessions().Single(s => s.Id == id).Status == "revoked";
        async Task Denied(Func<Task> action, string code, string label)
        {
            try { await action(); }
            catch (BridgeException e) when (e.Code == code) { check(true, label); return; }
            throw new Exception("Expected " + code + ": " + label);
        }
        Task AdoptDenied(NativeCopilotOptions options, string label) => Denied(() =>
        { NativeCopilotLauncher.AdoptApprovedSession(queue, options); return Task.CompletedTask; }, "native_binding_mismatch", label);
        try
        {
            var valid = Register();
            await Denied(() => { _ = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(valid, management: true)); return Task.CompletedTask; },
                "native_management_unavailable", "management opt-in without an owner-issued scope fails before session ownership");
            check(!Revoked(valid.Id), "missing manager authority does not revoke an unadopted worker");
            await Denied(() => { _ = new NativeCopilotOptions(executable, launch, "not-a-uuid", valid.Token, endpoint, "synthetic", Provider()); return Task.CompletedTask; },
                "invalid_native_options", "native mode requires canonical UUID instead of a resumable session name");
            await Denied(() => { _ = new NativeCopilotOptions(executable, launch, valid.Id.ToUpperInvariant(), valid.Token, endpoint, "synthetic", Provider()); return Task.CompletedTask; },
                "invalid_native_options", "native UUID spelling is canonical and exact");
            await Denied(() => { _ = Options(valid, broker: new Uri("http://localhost:1234/mcp")); return Task.CompletedTask; },
                "invalid_native_options", "native broker rejects DNS loopback aliases");
            await Denied(() => { _ = Options(valid, broker: new Uri("https://example.invalid/mcp")); return Task.CompletedTask; },
                "invalid_native_options", "native first mode rejects remote broker URLs");
            await Denied(() => { _ = Options(valid, broker: new Uri(address + "/mcp/wrong")); return Task.CompletedTask; },
                "invalid_native_options", "native cleanup cannot target an unrelated MCP-like path");
            using (var probe = new BrokerToolClient(endpoint, valid.Token))
            {
                await probe.ListToolsAsync();
                check(probe.InstanceId is { Length: 32 }, "authenticated MCP preflight exposes a public per-process instance correlation nonce");
            }
            var replaced = Register(); queue.Revoke(replaced.Id);
            using (var wrongInstance = new BrokerToolClient(endpoint, replaced.Token, Guid.NewGuid().ToString("N")))
                await Denied(() => wrongInstance.ListToolsAsync(), "broker_instance_changed", "a 401 from another broker instance cannot confirm prior-instance cleanup");
            var hostileProvider = Provider(); hostileProvider["COPILOT_PROVIDER_API_KEY_COMMAND"] = "do-not-execute";
            await Denied(() => { _ = Options(valid, provider: hostileProvider); return Task.CompletedTask; },
                "invalid_native_options", "provider key command and arbitrary environment passthrough are rejected");
            var inherited = Provider(); inherited["GITHUB_TOKEN"] = "synthetic-never-forward";
            await Denied(() => { _ = Options(valid, provider: inherited); return Task.CompletedTask; },
                "invalid_native_options", "inherited GitHub credentials cannot enter native provider options");
            await Denied(() => { _ = Options(valid, duration: TimeSpan.FromDays(1)); return Task.CompletedTask; },
                "invalid_native_options", "native runtime has a strict upper bound");
            await Denied(() => { _ = new NativeCopilotOptions(executable, launch, valid.Id, valid.Token, endpoint, valid.Token, Provider()); return Task.CompletedTask; },
                "invalid_native_options", "bearer cannot enter prompt argv");
            var secretOptions = Options(valid, provider: new(Provider()) { ["COPILOT_PROVIDER_API_KEY"] = "synthetic-provider-secret-never-real" });
            check(!secretOptions.ToString().Contains(valid.Token, StringComparison.Ordinal) &&
                !JsonSerializer.Serialize(secretOptions).Contains(valid.Token, StringComparison.Ordinal) &&
                !JsonSerializer.Serialize(secretOptions).Contains("synthetic-provider-secret-never-real", StringComparison.Ordinal),
                "native options do not stringify or JSON-serialize broker or provider secrets");
            var wrongToken = Register();
            await AdoptDenied(new NativeCopilotOptions(executable, launch, valid.Id, wrongToken.Token, endpoint, "synthetic", Provider(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)),
                "credential-to-UUID mismatch is rejected before ownership");
            await AdoptDenied(Options(valid, binding: new TrustedLaunch("different-project", workspace)), "native project mismatch rejected before ownership");
            await AdoptDenied(Options(valid, binding: new TrustedLaunch(launch.Project, root)), "native workspace mismatch rejected before ownership");
            var wrongHarness = Register(harness: "synthetic-other");
            await AdoptDenied(Options(wrongHarness), "native launcher cannot adopt another harness principal");
            var longLived = Register(expiry: DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds());
            await AdoptDenied(Options(longLived), "native principal requires finite short registry expiry");
            check(!Revoked(valid.Id) && !Revoked(wrongToken.Id) && !Revoked(wrongHarness.Id) && !Revoked(longLived.Id),
                "failed binding validation never revokes an unrelated or unaccepted session");
            queue.Revoke(valid.Id); queue.Revoke(wrongToken.Id); queue.Revoke(wrongHarness.Id); queue.Revoke(longLived.Id);

            var normal = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(normal)))
            {
                var output = new StringWriter(); var errors = new StringWriter();
                var result = await runner.RunAsync(output, errors);
                check(result.ExitCode == 0 && result.ClosureConfirmed && result.SameInstanceConfirmed && Closed(normal.Id), "normal fake native child exit closes its exact owned principal");
                check(output.ToString().Contains("FAKE_NATIVE_OK", StringComparison.Ordinal) && errors.ToString().Contains("FAKE_STDERR_OK", StringComparison.Ordinal),
                    "native output is relayed and anonymous inherited MCP descriptor is readable by the child");
                check(output.ToString().Contains("FIVE_TOOLS_ONLY", StringComparison.Ordinal), "fixed fresh native argv exposes exactly five Switchboard tools");
                var state = output.ToString().Split('\n').Single(line => line.StartsWith("STATE:", StringComparison.Ordinal))[6..];
                check(!Directory.Exists(state), "native isolated state is removed after the child exits");
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "binding_closed", "a native principal cannot silently launch another session generation");
            }
            // Owner-issued synthetic delegation; the launcher may expose it but never creates it.
            var sender = Register(); var recipient = Register();
            queue.PutWorkerProfile(new("native-worker", NativeCopilotLauncher.Harness, launch.Project, workspace), queue.PolicyStatus().Revision);
            queue.SetProfileCeiling("native-worker", "native-worker", true, queue.PolicyStatus().Revision);
            queue.BindWorkerSession(sender.Id, "native-worker", queue.PolicyStatus().Revision);
            queue.BindWorkerSession(recipient.Id, "native-worker", queue.PolicyStatus().Revision);
            ManagerScopeView Delegate((string Id, string Token) manager) => queue.CreateManagerScope(new("scope-" + manager.Id,
                manager.Id, "principal-" + manager.Id, "native-worker", ["native-worker"], DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds()), queue.PolicyStatus().Revision);
            var defaultManager = Register(); Delegate(defaultManager);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(defaultManager)))
            {
                var output = new StringWriter(); await runner.RunAsync(output, TextWriter.Null);
                check(output.ToString().Contains("FIVE_TOOLS_ONLY", StringComparison.Ordinal), "owner-issued delegation does not silently expose manager tools without launcher opt-in");
            }
            var manager = Register(); var scope = Delegate(manager);
            var request = queue.RequestConnections(new("native-reviewed-request", sender.Id, [recipient.Id],
                DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(), queue.PolicyStatus().Revision));
            using (var broker = new BrokerToolClient(endpoint, manager.Token))
            {
                await NativeManagementCases.RunAsync(broker, queue.ManagementScopes(manager.Id), manager.Id, check);
                await Denied(() => broker.CallAsync("switchboard_management_scopes", JsonSerializer.SerializeToElement(new { })),
                    "tool_denied", "generic bridge client keeps its five-tool boundary despite native manager opt-in support");
            }
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(manager, mode: "manager", management: true)))
            {
                var output = new StringWriter(); var errors = new StringWriter();
                var result = await runner.RunAsync(output, errors);
                check(result.ExitCode == 0 && result.ClosureConfirmed && output.ToString().Contains("MANAGER_APPROVED", StringComparison.Ordinal),
                    "explicit native manager exposes nine tools and approves one frozen request through actual MCP");
                check(queue.ListConnectionRequests().Single(item => item.Id == request.Id).State == "approved" && queue.ListRoutes().Count == 1,
                    "normal manager exit preserves its previously approved exact route");
            }
            queue.RevokeManagerScope(scope.Scope.Id);
            check(queue.ListRoutes().Count == 0, "later owner revocation of closed manager delegation cancels its derived route");
            var revokedManager = Register(); var revokedScope = Delegate(revokedManager);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(revokedManager, management: true)))
            {
                queue.RevokeManagerScope(revokedScope.Scope.Id);
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_management_unavailable",
                    "delegation revoked between adoption and preflight blocks management launch");
                check(Revoked(revokedManager.Id) && !File.Exists(Path.Combine(root, revokedManager.Id + ".started")),
                    "failed manager preflight revokes the adopted exact session before the child starts");
            }
            queue.Revoke(sender.Id); queue.Revoke(recipient.Id);

            // A trusted profile preparation receipt gates one fresh native invocation. All credentials
            // here are synthetic; the fake executable talks to the actual local MCP transport only.
            var approvedRecipient = Register(); queue.BindWorkerSession(approvedRecipient.Id, "native-worker", queue.PolicyStatus().Revision);
            ((string Id, string Token) Session, ConnectionApproval Request) PrepareNative(string id, int seconds = 120)
            {
                var session = (Id: Guid.NewGuid().ToString("D"), Token: "synthetic-prepared-native-" + Guid.NewGuid().ToString("N"));
                var request = queue.PrepareWorker("native-worker", session.Id, QueueStore.HashToken(session.Token),
                    DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), new(id, session.Id, [approvedRecipient.Id],
                        DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds(), queue.PolicyStatus().Revision));
                return (session, request);
            }
            void ApproveNative(ConnectionApproval request) => queue.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true);
            NativeApprovalRequirement Proof(ConnectionApproval request) => new(request.Id, request.Fingerprint);
            var preparedWorker = PrepareNative("prepared-native");
            await Denied(() => { _ = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(preparedWorker.Session, approval: Proof(preparedWorker.Request))); return Task.CompletedTask; },
                "native_approval_unavailable", "pending request cannot adopt a session or start native inference");
            check(queue.Authenticate(preparedWorker.Session.Token) == preparedWorker.Session.Id && !File.Exists(Path.Combine(root, preparedWorker.Session.Id + ".started")),
                "pending rejection retains the unadopted preparation for later review");
            ApproveNative(preparedWorker.Request);
            using (var broker = new BrokerToolClient(endpoint, preparedWorker.Session.Token))
                await NativeApprovalCases.RunAsync(broker, queue, Proof(preparedWorker.Request), preparedWorker.Session.Id, check);
            var unrelatedWorker = Register();
            await Denied(() => { _ = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(unrelatedWorker, approval: Proof(preparedWorker.Request))); return Task.CompletedTask; },
                "native_approval_unavailable", "another session cannot borrow the reviewed request");
            queue.Revoke(unrelatedWorker.Id);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(preparedWorker.Session, mode: "approved-worker", approval: Proof(preparedWorker.Request))))
            {
                var output = new StringWriter(); var result = await runner.RunAsync(output, TextWriter.Null);
                check(result.ClosureConfirmed && output.ToString().Contains("APPROVED_NATIVE_SENT", StringComparison.Ordinal),
                    "prepared and approved fake native worker sends through actual MCP then closes normally");
            }
            var acceptedAfterExit = queue.ReadInbox(approvedRecipient.Id).Single();
            check(acceptedAfterExit.Body == "synthetic approved worker message" && acceptedAfterExit.ExpiresAt == preparedWorker.Request.ExpiresAt,
                "approved work remains deliverable after native exit under the original route deadline");
            queue.Acknowledge(approvedRecipient.Id, acceptedAfterExit.MessageId, acceptedAfterExit.LeaseReceipt);
            queue.Revoke(preparedWorker.Session.Id);

            var changedBeforeLaunch = PrepareNative("changed-before-launch"); ApproveNative(changedBeforeLaunch.Request);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(changedBeforeLaunch.Session, approval: Proof(changedBeforeLaunch.Request))))
            {
                afterSessionInfo = () => queue.RevokeConnection(changedBeforeLaunch.Request.Id);
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_approval_unavailable",
                    "revocation during authenticated preparation is rechecked before credential release");
                check(Revoked(changedBeforeLaunch.Session.Id) && !File.Exists(Path.Combine(root, changedBeforeLaunch.Session.Id + ".started")),
                    "failed post-adoption approval preflight revokes without starting the child");
            }
            var extraRoute = PrepareNative("extra-route"); ApproveNative(extraRoute.Request); var extraRecipient = Register();
            queue.SetRoute(extraRoute.Session.Id, extraRecipient.Id, true);
            await Denied(() => { _ = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(extraRoute.Session, approval: Proof(extraRoute.Request))); return Task.CompletedTask; },
                "native_approval_unavailable", "approval-gated launch requires the complete exact initial recipient set");
            queue.Revoke(extraRoute.Session.Id); queue.Revoke(extraRecipient.Id);
            var delayedApproval = PrepareNative("delayed-approval", seconds: 2); ApproveNative(delayedApproval.Request);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(delayedApproval.Session, approval: Proof(delayedApproval.Request))))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(2200));
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_session_expired",
                    "expiry between adoption and startup cannot begin a native invocation");
                check(Revoked(delayedApproval.Session.Id) && !File.Exists(Path.Combine(root, delayedApproval.Session.Id + ".started")),
                    "late startup performs conservative cleanup without starting the child");
            }
            var shortApproval = PrepareNative("short-approval", seconds: 6); ApproveNative(shortApproval.Request);
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(shortApproval.Session, mode: "sleep", duration: TimeSpan.FromSeconds(30), approval: Proof(shortApproval.Request))))
            {
                var timer = Stopwatch.StartNew();
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_run_timeout",
                    "native runtime is capped by the original approval deadline, not only credential expiry");
                check(timer.Elapsed < TimeSpan.FromSeconds(12) && Revoked(shortApproval.Session.Id) && ChildStopped(Path.Combine(root, shortApproval.Session.Id + ".started")),
                    "expired approval stops the fake child and conservatively revokes its owned principal");
            }
            queue.Revoke(approvedRecipient.Id);

            var echo = Register();
            var echoProvider = Provider(); echoProvider["COPILOT_PROVIDER_API_KEY"] = "synthetic-provider-\"secret\\never-real";
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(echo, mode: "echo", provider: echoProvider)))
            {
                var output = new StringWriter(); var errors = new StringWriter();
                await runner.RunAsync(output, errors);
                check(!output.ToString().Contains(echo.Token, StringComparison.Ordinal) && !errors.ToString().Contains(echo.Token, StringComparison.Ordinal) &&
                    !output.ToString().Contains(echoProvider["COPILOT_PROVIDER_API_KEY"], StringComparison.Ordinal) &&
                    !errors.ToString().Contains(echoProvider["COPILOT_PROVIDER_API_KEY"], StringComparison.Ordinal) &&
                    !errors.ToString().Contains("synthetic-provider-\\\"secret\\\\never-real", StringComparison.Ordinal) && output.ToString().Contains("[redacted]", StringComparison.Ordinal),
                    "native redaction covers broker and provider secrets split across stdout and stderr writes");
            }
            var remoteMismatch = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(remoteMismatch)))
            {
                // Synthetic storage corruption after local adoption forces the real MCP preflight to
                // prove it checks the remote profile rather than treating successful auth as sufficient.
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "UPDATE sessions SET project='synthetic-wrong-project' WHERE id=$id";
                command.Parameters.AddWithValue("$id", remoteMismatch.Id); command.ExecuteNonQuery();
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_binding_mismatch", "real MCP session profile must match the locally approved binding");
                check(Revoked(remoteMismatch.Id) && !File.Exists(Path.Combine(root, remoteMismatch.Id + ".started")), "remote binding mismatch revokes accepted principal before native child launch");
            }
            var missing = Register();
            var legacyLifecycle = Register(); omitLifecycle = true;
            try
            {
                await using var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(legacyLifecycle));
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_lifecycle_unsupported", "pre-close broker capability cannot silently launch an async native session");
                check(Revoked(legacyLifecycle.Id) && !File.Exists(Path.Combine(root, legacyLifecycle.Id + ".started")), "unsupported lifecycle fails before child receives the session credential");
            }
            finally { omitLifecycle = false; }
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(missing, path: Path.Combine(root, "does-not-exist"))))
            {
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_launch_failed", "missing native executable fails safely");
                check(Revoked(missing.Id), "native process start failure revokes its accepted binding");
            }
            var unavailable = Register();
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            {
                var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(unavailable, broker: new Uri($"http://127.0.0.1:{unusedPort}/mcp")));
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "revocation_unconfirmed", "unavailable broker cannot falsely confirm remote credential rejection");
                check(Revoked(unavailable.Id) && !runner.RevocationConfirmed && !File.Exists(Path.Combine(root, unavailable.Id + ".started")), "broker preflight failure revokes local principal and never launches a child");
                await Denied(() => runner.DisposeAsync().AsTask(), "revocation_unconfirmed", "unavailable remote cleanup remains explicitly unconfirmed on retry");
            }
            var copied = Register();
            var copyStore = new QueueStore(Path.Combine(root, "copied.db"));
            var copiedBinding = queue.ListSessions().Single(s => s.Id == copied.Id);
            copyStore.RegisterSession(new(copied.Id, copiedBinding.Harness, copiedBinding.Project, copiedBinding.Workspace, QueueStore.HashToken(copied.Token), copiedBinding.ExpiresAt));
            var copiedRunner = NativeCopilotLauncher.AdoptApprovedSession(copyStore, Options(copied));
            {
                await Denied(() => copiedRunner.RunAsync(TextWriter.Null, TextWriter.Null), "closure_unconfirmed", "copied local database cannot falsely confirm live broker revocation");
                check(!Revoked(copied.Id) && !copiedRunner.RevocationConfirmed, "matching remote profile is not proof that local cleanup targeted the broker database");
                queue.Revoke(copied.Id);
                await copiedRunner.DisposeAsync();
                check(copiedRunner.RevocationConfirmed, "remote rejection confirms cleanup after operator fixes the correct database");
            }
            var failed = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(failed, mode: "fail")))
            {
                var result = await runner.RunAsync(TextWriter.Null, TextWriter.Null);
                check(result.ExitCode == 23 && Revoked(failed.Id), "native abnormal exit preserves child exit status and revokes");
            }
            var killed = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(killed, mode: "kill")))
            {
                var result = await runner.RunAsync(TextWriter.Null, TextWriter.Null);
                check(result.ExitCode != 0 && Revoked(killed.Id), "native child SIGKILL still triggers launcher-owned revocation");
            }
            var timed = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(timed, mode: "sleep", duration: TimeSpan.FromSeconds(1))))
            {
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_run_timeout", "hung native child reaches bounded execution timeout");
                check(Revoked(timed.Id) && ChildStopped(Path.Combine(root, timed.Id + ".started")), "timeout independently kills the child and revokes");
            }
            var canceled = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(canceled, mode: "sleep")))
            using (var cts = new CancellationTokenSource())
            {
                var running = runner.RunAsync(TextWriter.Null, TextWriter.Null, cts.Token);
                await StartedAsync(Path.Combine(root, canceled.Id + ".started")); cts.Cancel();
                try { await running; throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
                check(Revoked(canceled.Id) && ChildStopped(Path.Combine(root, canceled.Id + ".started")), "caller cancellation stops native child and revokes outside canceled token");
            }
            var disposeRunning = Register();
            var active = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(disposeRunning, mode: "sleep"));
            var activeRun = active.RunAsync(TextWriter.Null, TextWriter.Null);
            await StartedAsync(Path.Combine(root, disposeRunning.Id + ".started")); await active.DisposeAsync();
            try { await activeRun; throw new Exception("Expected disposal cancellation"); } catch (OperationCanceledException) { }
            check(Revoked(disposeRunning.Id) && ChildStopped(Path.Combine(root, disposeRunning.Id + ".started")), "concurrent disposal cancels child and serializes cleanup safely");
            var precanceled = Register();
            await using (var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(precanceled)))
            {
                try { await runner.RunAsync(TextWriter.Null, TextWriter.Null, new CancellationToken(true)); throw new Exception("Expected cancellation"); }
                catch (OperationCanceledException) { }
                check(Revoked(precanceled.Id), "already-canceled native invocation cannot bypass owned-session cleanup");
            }
            var configured = Register(); Directory.CreateDirectory(Path.Combine(workspace, ".github", "hooks"));
            try
            {
                await using var runner = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(configured));
                await Denied(() => runner.RunAsync(TextWriter.Null, TextWriter.Null), "native_workspace_configuration", "repository executable hooks require a separate reviewed mode");
                check(Revoked(configured.Id) && Directory.Exists(Path.Combine(workspace, ".github", "hooks")), "workspace refusal revokes binding without modifying project configuration");
            }
            finally { Directory.Delete(Path.Combine(workspace, ".github"), true); }
            var cleanup = Register(); var retry = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(cleanup));
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "CREATE TRIGGER native_synthetic_revoke_failure BEFORE UPDATE OF closed ON sessions BEGIN SELECT RAISE(ABORT, 'synthetic retryable failure'); END";
                command.ExecuteNonQuery();
                try
                {
                    await Denied(() => retry.RunAsync(TextWriter.Null, TextWriter.Null), "closure_unconfirmed", "native normal exit never hides unconfirmed registry closure");
                    check(retry.IsLocallyClosed && !retry.RevocationConfirmed && !Revoked(cleanup.Id), "native local closure and broker revocation are distinct states");
                }
                finally { command.CommandText = "DROP TRIGGER native_synthetic_revoke_failure"; command.ExecuteNonQuery(); }
            }
            await retry.DisposeAsync();
            check(retry.ClosureConfirmed && Closed(cleanup.Id), "native closure can be retried after storage recovers");
            var disposed = Register();
            var unstarted = NativeCopilotLauncher.AdoptApprovedSession(queue, Options(disposed)); await unstarted.DisposeAsync();
            check(Revoked(disposed.Id) && unstarted.RevocationConfirmed && !unstarted.SameInstanceConfirmed, "unstarted disposal proves current endpoint credential rejection without claiming pinned-instance history");
            check(queue.ListRoutes().Count == 0, "native launcher never generated credentials, registered sessions or granted routes");
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task StartedAsync(string marker)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!File.Exists(marker)) await Task.Delay(20, timeout.Token);
    }
    private static bool ChildStopped(string marker)
    {
        if (!File.Exists(marker)) return false;
        try { using var process = Process.GetProcessById(int.Parse(File.ReadAllText(marker))); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }
    private const string FakeCli = """
#!/usr/bin/python3
import json, os, signal, sys, time, urllib.request
args=sys.argv[1:]
prompt=json.loads(args[args.index('-p')+1]); mode=prompt['mode']
assert '--resume' not in args and '--fleet' not in args and '--acp' not in args
assert not any(x in os.environ for x in ('GITHUB_TOKEN','GH_TOKEN','COPILOT_GITHUB_TOKEN','COPILOT_ALLOW_ALL','COPILOT_PROVIDER_API_KEY_COMMAND'))
assert os.environ['COPILOT_HOME']==os.environ['HOME']
assert json.load(open(os.path.join(os.environ['HOME'],'config.json')))['disableAllHooks'] is True
path=next(x.split('=@',1)[1] for x in args if x.startswith('--additional-mcp-config=@'))
with open(path) as f: config=json.load(f)
server=config['mcpServers']['switchboard']; token=server['headers']['Authorization'][7:]
assert token not in '\0'.join(sys.argv) and token not in '\0'.join(os.environ.values())
expected=['switchboard_send','switchboard_read_inbox','switchboard_ack','switchboard_message_status','switchboard_session_info']
if mode=='manager': expected+=['switchboard_management_scopes','switchboard_approval_requests','switchboard_decide_connection','switchboard_revoke_connection']
assert sorted(server['tools'])==sorted(expected)
allowed=next(x.split('=',1)[1] for x in args if x.startswith('--available-tools='))
assert sorted(allowed.split(','))==sorted('switchboard/'+x for x in server['tools'])
for directory, dirs, files in os.walk(os.environ['HOME']):
    for name in files: assert token.encode() not in open(os.path.join(directory,name),'rb').read()
with open(prompt['marker'],'w') as marker: marker.write(str(os.getpid()))
print('STATE:'+os.environ['HOME'],flush=True)
print('MANAGEMENT_OPT_IN' if mode=='manager' else 'FIVE_TOOLS_ONLY',flush=True)
if mode in ('manager','approved-worker'):
    def call(name,arguments):
        params={'name':name,'arguments':arguments,'_meta':{'io.modelcontextprotocol/protocolVersion':'2026-07-28','io.modelcontextprotocol/clientCapabilities':{},'io.modelcontextprotocol/clientInfo':{'name':'synthetic-native-manager','version':'1'}}}
        data=json.dumps({'jsonrpc':'2.0','id':1,'method':'tools/call','params':params}).encode()
        req=urllib.request.Request(server['url'],data=data,headers={'Authorization':'Bearer '+token,'Content-Type':'application/json','Accept':'application/json, text/event-stream','MCP-Protocol-Version':'2026-07-28','Mcp-Method':'tools/call','Mcp-Name':name})
        with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req,timeout=5) as response:
            raw=response.read().decode()
            if response.headers.get_content_type()=='text/event-stream': raw=next(line[5:].strip() for line in raw.splitlines() if line.startswith('data:'))
        result=json.loads(raw)['result']; assert not result.get('isError',False)
        return json.loads(result['content'][0]['text'])
if mode=='manager':
    scopes=call('switchboard_management_scopes',{}); assert len(scopes)==1
    scope=scopes[0]['scope']['id']
    requests=call('switchboard_approval_requests',{'scope_id':scope}); assert len(requests)==1
    request=requests[0]
    decision=call('switchboard_decide_connection',{'scope_id':scope,'request_id':request['id'],'fingerprint':request['fingerprint'],'policy_revision':request['policyRevision'],'approve':True})
    assert decision['state']=='approved'
    print('MANAGER_APPROVED',flush=True)
if mode=='approved-worker':
    info=call('switchboard_session_info',{}); assert len(info['recipients'])==1
    call('switchboard_send',{'recipient':info['recipients'][0]['id'],'dedupe_key':'native-approved-send','body':'synthetic approved worker message','ttl_seconds':3600})
    print('APPROVED_NATIVE_SENT',flush=True)
if mode=='sleep': time.sleep(60)
if mode=='kill': os.kill(os.getpid(),signal.SIGKILL)
if mode=='fail': sys.exit(23)
if mode=='echo':
    for raw in [token,os.environ['COPILOT_PROVIDER_API_KEY']]:
      for secret in [raw,json.dumps(raw,ensure_ascii=False)[1:-1]]:
        for sink in [sys.stdout,sys.stderr]:
            sink.write(secret[:7]); sink.flush(); time.sleep(.03)
            sink.write(secret[7:]+'\n'); sink.flush()
print('FAKE_NATIVE_OK',flush=True)
print('FAKE_STDERR_OK',file=sys.stderr,flush=True)
""";
}
