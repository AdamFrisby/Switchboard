using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace Switchboard.Standalone;

/// <summary>
/// Explicit, operator-provided inputs for one fresh native prompt-mode run. This object never reads
/// environment variables or credential files and deliberately has no arbitrary CLI-argument surface.
/// Only existing provider configuration is accepted; obtaining permission to use it belongs to the caller.
/// </summary>
public sealed class NativeCopilotOptions
{
    public string ExecutablePath { get; }
    public TrustedLaunch Launch { get; }
    public string SessionId { get; }
    public Uri BrokerEndpoint { get; }
    public TimeSpan StartupTimeout { get; }
    public TimeSpan RunTimeout { get; }
    public bool EnableManagementTools { get; }
    public NativeApprovalRequirement? ApprovalRequirement { get; }
    internal string Credential { get; }
    internal string Prompt { get; }
    internal IReadOnlyDictionary<string, string> ProviderEnvironment { get; }

    public NativeCopilotOptions(string executablePath, TrustedLaunch launch, string sessionId,
        string credential, Uri brokerEndpoint, string prompt, IReadOnlyDictionary<string, string> providerEnvironment,
        TimeSpan? startupTimeout = null, TimeSpan? runTimeout = null, bool enableManagementTools = false,
        NativeApprovalRequirement? approvalRequirement = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(providerEnvironment);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The native launcher currently requires Linux inherited file descriptors");
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || executablePath.Any(char.IsControl))
            throw Invalid("An absolute, explicitly approved Copilot executable is required");
        RejectKnownNpmLoader(executablePath);
        if (!Guid.TryParseExact(sessionId, "D", out var id) || id == Guid.Empty || id.ToString("D") != sessionId)
            throw Invalid("A canonical lowercase nonempty UUID is required for a fresh native session");
        if (credential is null || credential.Length is < 24 or > 512 || credential.Any(char.IsControl))
            throw Invalid("An existing approved session credential is required");
        if (brokerEndpoint is null || !LiteralLoopback(brokerEndpoint) || brokerEndpoint.AbsolutePath != "/mcp" || brokerEndpoint.AbsoluteUri.Length > 1024)
            throw Invalid("The broker must use exact /mcp on a literal loopback-IP HTTP endpoint without user info, query or fragment");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32768 || prompt.Contains('\0'))
            throw Invalid("A nonempty bounded prompt is required");
        if (approvalRequirement is not null && (string.IsNullOrWhiteSpace(approvalRequirement.RequestId) ||
            approvalRequirement.RequestId.Length > 160 || approvalRequirement.RequestId.Any(char.IsControl) ||
            approvalRequirement.Fingerprint is null || approvalRequirement.Fingerprint.Length != 64 || !approvalRequirement.Fingerprint.All(Uri.IsHexDigit)))
            throw Invalid("Approval admission requires the saved exact request ID and 64-character fingerprint");
        StartupTimeout = startupTimeout ?? TimeSpan.FromSeconds(30);
        RunTimeout = runTimeout ?? TimeSpan.FromMinutes(10);
        if (StartupTimeout < TimeSpan.FromSeconds(1) || StartupTimeout > TimeSpan.FromMinutes(1) ||
            RunTimeout < TimeSpan.FromSeconds(1) || RunTimeout > TimeSpan.FromHours(1))
            throw Invalid("Startup timeout must be 1–60 seconds and run timeout 1 second–1 hour");
        ProviderEnvironment = ValidateProvider(providerEnvironment);
        var secrets = ProviderEnvironment.Where(p => SecretProviderKey(p.Key)).Select(p => p.Value).Append(credential).ToArray();
        if (new[] { executablePath, launch.Workspace, launch.Project, prompt, brokerEndpoint.AbsoluteUri }.Any(value => secrets.Any(value.Contains)) ||
            ProviderEnvironment.Values.Any(value => value.Contains(credential, StringComparison.Ordinal)))
            throw Invalid("Credentials must not appear in launch arguments, binding fields, or provider configuration values");
        ExecutablePath = Path.GetFullPath(executablePath);
        Launch = launch; SessionId = sessionId; Credential = credential; BrokerEndpoint = brokerEndpoint; Prompt = prompt;
        EnableManagementTools = enableManagementTools;
        ApprovalRequirement = approvalRequirement;
    }

    private static readonly HashSet<string> ProviderKeys = new(StringComparer.Ordinal)
    {
        "COPILOT_PROVIDER_BASE_URL", "COPILOT_PROVIDER_TYPE", "COPILOT_PROVIDER_WIRE_API",
        "COPILOT_PROVIDER_API_KEY", "COPILOT_PROVIDER_BEARER_TOKEN", "COPILOT_MODEL",
        "COPILOT_PROVIDER_MODEL_ID", "COPILOT_PROVIDER_WIRE_MODEL", "COPILOT_PROVIDER_MAX_PROMPT_TOKENS",
        "COPILOT_PROVIDER_MAX_OUTPUT_TOKENS", "COPILOT_PROVIDER_AZURE_API_VERSION"
    };
    internal static bool SecretProviderKey(string name) => name is "COPILOT_PROVIDER_API_KEY" or "COPILOT_PROVIDER_BEARER_TOKEN";
    internal static bool LiteralLoopback(Uri endpoint) => endpoint.IsAbsoluteUri && endpoint.Scheme == "http" &&
        endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0 &&
        IPAddress.TryParse(endpoint.IdnHost, out var ip) && IPAddress.IsLoopback(ip);
    private static IReadOnlyDictionary<string, string> ValidateProvider(IReadOnlyDictionary<string, string> input)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in input)
        {
            if (!ProviderKeys.Contains(pair.Key) || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 4096 || pair.Value.Any(char.IsControl))
                throw Invalid("Only explicit, bounded BYOK provider values are supported; commands, custom headers and inherited environment are not accepted");
            copy.Add(pair.Key, pair.Value);
        }
        if (!copy.TryGetValue("COPILOT_PROVIDER_BASE_URL", out var raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == "https" || LiteralLoopback(uri))) throw Invalid("An explicit HTTPS or literal-loopback BYOK provider URL is required");
        if (!copy.TryGetValue("COPILOT_PROVIDER_TYPE", out var type) || type is not ("openai" or "azure" or "anthropic") ||
            !copy.TryGetValue("COPILOT_PROVIDER_WIRE_API", out var wire) || wire is not ("completions" or "responses") ||
            (!copy.ContainsKey("COPILOT_MODEL") && !copy.ContainsKey("COPILOT_PROVIDER_MODEL_ID")))
            throw Invalid("Explicit BYOK type, wire API and model are required");
        var credentials = copy.Count(p => SecretProviderKey(p.Key));
        if (credentials > 1 || (uri.Scheme == "https" && credentials != 1))
            throw Invalid("Provide one existing BYOK credential for HTTPS; a literal-loopback provider may omit it");
        foreach (var field in new[] { "COPILOT_PROVIDER_MAX_PROMPT_TOKENS", "COPILOT_PROVIDER_MAX_OUTPUT_TOKENS" })
            if (!copy.TryGetValue(field, out var value) || !int.TryParse(value, out var number) || number is < 1 or > 2_000_000)
                throw Invalid("Explicit positive bounded provider prompt and output token limits are required");
        return copy;
    }
    private static BridgeException Invalid(string message) => new("invalid_native_options", message);
    internal static void RejectKnownNpmLoader(string executablePath)
    {
        var file = new FileInfo(executablePath);
        if (file.LinkTarget is not null) file = new FileInfo(file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? executablePath);
        if (string.Equals(file.Name, "npm-loader.js", StringComparison.Ordinal))
            throw new BridgeException("native_executable_wrapper",
                "The selected executable resolves to the npm-loader.js wrapper, which does not provide the supported extra-descriptor handoff. Select the official Linux binary inside @github/copilot-linux-x64/copilot from the same approved installation. See docs/copilot-native.md.");
    }
    public override string ToString() => $"Native Copilot fresh prompt ({SessionId})";
}

public sealed record NativeCopilotResult(int ExitCode, string SessionId, bool RevocationConfirmed, bool ClosureConfirmed, bool SameInstanceConfirmed);

/// <summary>
/// Owns one explicitly approved existing broker principal for a single fresh native Copilot -p run.
/// No registration, route grants, hooks-as-authority, resume, attach, fleet, fork or subagent inheritance.
/// The caller must trust the approved CLI and workspace: CLI options are not an OS isolation boundary.
/// SIGKILL of this launcher cannot execute cleanup; mandatory finite registry expiry remains the fallback.
/// </summary>
public sealed class NativeCopilotLauncher : IAsyncDisposable
{
    public const string Harness = "copilot-native";
    private static readonly string[] ToolNames = ["switchboard_send", "switchboard_read_inbox", "switchboard_ack", "switchboard_message_status", "switchboard_session_info"];
    private readonly QueueStore _store;
    private readonly NativeCopilotOptions _options;
    private readonly SessionView _binding;
    private readonly long? _approvalExpiresAt;
    private readonly string[] _toolNames;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private string? _credential;
    private string? _brokerInstance;
    private bool _started, _closed, _authorityEnded, _successfulExit;
    private string? _terminalState;
    public string SessionId => _options.SessionId;
    public bool IsLocallyClosed => Volatile.Read(ref _closed);
    public bool RevocationConfirmed => Volatile.Read(ref _authorityEnded) && _terminalState == "revoked";
    public bool ClosureConfirmed => Volatile.Read(ref _authorityEnded) && _terminalState == "closed";
    public bool SameInstanceConfirmed => Volatile.Read(ref _authorityEnded) && _brokerInstance is not null;
    private NativeCopilotLauncher(QueueStore store, NativeCopilotOptions options, SessionView binding, long? approvalExpiresAt)
    {
        _store = store; _options = options; _binding = binding; _credential = options.Credential; _approvalExpiresAt = approvalExpiresAt;
        _toolNames = options.EnableManagementTools ? [.. ToolNames, .. NativeManagementPreflight.ToolNames] : ToolNames;
    }

    /// <summary>
    /// Transfers cleanup responsibility only after credential, UUID, harness, project, workspace and
    /// bounded expiry match. Invalid/mismatched inputs never revoke an unrelated operator principal.
    /// The operator must provision a fresh unique UUID and must not run it concurrently elsewhere.
    /// </summary>
    public static NativeCopilotLauncher AdoptApprovedSession(QueueStore store, NativeCopilotOptions options)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(options);
        SessionView session;
        try
        {
            if (store.Authenticate(options.Credential) != options.SessionId) throw BindingMismatch();
            session = store.DescribeSession(options.SessionId).Session;
        }
        catch (SwitchboardException) { throw BindingMismatch(); }
        var now = DateTimeOffset.UtcNow;
        if (session.Id != options.SessionId || session.Harness != Harness || session.Project != options.Launch.Project ||
            !options.Launch.MatchesReportedWorkspace(session.Workspace) || session.Status != "active" ||
            session.ExpiresAt > now.AddDays(1).ToUnixTimeSeconds() ||
            session.ExpiresAt <= now.Add(options.StartupTimeout + options.RunTimeout + TimeSpan.FromSeconds(10)).ToUnixTimeSeconds())
            throw BindingMismatch();
        if (options.EnableManagementTools)
            NativeManagementPreflight.RequireLocalScopes(store.ManagementScopes(options.SessionId), options.SessionId);
        var approval = options.ApprovalRequirement is { } requirement
            ? NativeApprovalPreflight.RequireLocal(store, requirement, options.SessionId) : null;
        return new(store, options, session, approval?.ExpiresAt);
    }
    private static BridgeException BindingMismatch() => new("native_binding_mismatch", "The credential must match the approved UUID, native harness, project, workspace and bounded unexpired lifetime");

    public async Task<NativeCopilotResult> RunAsync(TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output); ArgumentNullException.ThrowIfNull(error);
        // Do not allow a canceled token to bypass cleanup after this object acquired ownership.
        await _gate.WaitAsync();
        try
        {
            if (_started || _closed) throw new BridgeException("binding_closed", "This native registration supports one fresh invocation only");
            _started = true;
            Process? child = null;
            string? state = null;
            Exception? failure = null;
            int exitCode = -1;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            try
            {
                using (var startup = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                {
                    var startupRemaining = RemainingAuthority();
                    if (startupRemaining <= TimeSpan.Zero) throw new BridgeException("native_session_expired", "The approved native execution lifetime has expired");
                    startup.CancelAfter(startupRemaining < _options.StartupTimeout ? startupRemaining : _options.StartupTimeout);
                    try
                    {
                        ValidateWorkspace(_options.Launch.Workspace);
                        using var broker = new BrokerToolClient(_options.BrokerEndpoint, _credential!);
                        var catalog = await ToolCatalog.DiscoverAsync(broker, startup.Token);
                        _brokerInstance = broker.InstanceId ?? throw new BridgeException("native_instance_missing", "Native mode requires an instance-identifying Switchboard broker");
                        if (!broker.SupportsSessionClose) throw new BridgeException("native_lifecycle_unsupported", "Native mode requires a broker advertising close-v1 lifecycle support; upgrade the actual running broker before launch");
                        if (!ToolNames.Order(StringComparer.Ordinal).SequenceEqual(catalog.Names.Where(name => name != "switchboard_set_friendly_name")))
                            throw new BridgeException("invalid_catalog", "All five Switchboard tools are required for native mode");
                        var info = await broker.CallAsync("switchboard_session_info", Wire.Json(new { }), startup.Token);
                        if (broker.InstanceId != _brokerInstance || !broker.SupportsSessionClose) throw new BridgeException("broker_instance_changed", "Broker changed during authenticated preflight");
                        VerifyRemoteBinding(info);
                        BrokerResult? managementScopes = null;
                        if (_options.EnableManagementTools)
                        {
                            NativeManagementPreflight.VerifyCatalog(await broker.ListToolsAsync(startup.Token));
                            managementScopes = await broker.ManagementScopesAsync(startup.Token);
                            if (broker.InstanceId != _brokerInstance || !broker.SupportsSessionClose)
                                throw new BridgeException("broker_instance_changed", "Broker changed during authenticated management preflight");
                        }
                        state = Directory.CreateTempSubdirectory("switchboard-native-").FullName;
                        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        await File.WriteAllTextAsync(Path.Combine(state, "config.json"),
                            """{"disableAllHooks":true,"trustedFolders":[],"ide":{"autoConnect":false},"telemetry":{"enabled":false}}""", startup.Token);
                        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                        var start = BuildStartInfo(state, pipe.GetClientHandleAsString());
                        // Filesystem setup is complete. Recheck after all awaited preparation and
                        // immediately before process launch/credential release. This is not a lease.
                        if (_store.Authenticate(_credential!) != SessionId) throw BindingMismatch();
                        if (managementScopes is not null)
                            NativeManagementPreflight.VerifyScopes(managementScopes, _store.ManagementScopes(SessionId), SessionId);
                        if (_options.ApprovalRequirement is { } approval)
                            NativeApprovalPreflight.VerifyRemote(info, NativeApprovalPreflight.RequireLocal(_store, approval, SessionId));
                        startup.Token.ThrowIfCancellationRequested();
                        child = new Process { StartInfo = start };
                        if (!child.Start()) throw new BridgeException("native_start_failed", "The approved native Copilot process did not start");
                        child.StandardInput.Close();
                        pipe.DisposeLocalCopyOfClientHandle();
                        var config = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            mcpServers = new { switchboard = new { type = "http", url = _options.BrokerEndpoint.AbsoluteUri,
                                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + _credential }, tools = _toolNames } }
                        });
                        if (config.Length > 4096) throw new BridgeException("native_config_invalid", "Native MCP configuration exceeds the anonymous-pipe bound");
                        await pipe.WriteAsync(config, startup.Token);
                        await pipe.FlushAsync(startup.Token);
                        Array.Clear(config);
                    }
                    catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                    { throw new BridgeException("native_startup_timeout", "Native startup exceeded its timeout or original approved lifetime"); }
                }
                using var runtime = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                var remaining = RemainingAuthority();
                if (remaining <= TimeSpan.Zero) throw new BridgeException("native_session_expired", "The approved native execution lifetime has expired");
                runtime.CancelAfter(remaining < _options.RunTimeout ? remaining : _options.RunTimeout);
                var secrets = _options.ProviderEnvironment.Where(p => NativeCopilotOptions.SecretProviderKey(p.Key)).Select(p => p.Value).Append(_credential!).ToArray();
                var stdout = RelayAsync(child!.StandardOutput, output, secrets, runtime.Token);
                var stderr = RelayAsync(child.StandardError, error, secrets, runtime.Token);
                var wait = child.WaitForExitAsync(runtime.Token);
                try
                {
                    // A broken output sink or overflow must stop the child instead of waiting for the run limit.
                    var pending = new List<Task> { stdout, stderr, wait };
                    while (pending.Count > 0)
                    {
                        var completed = await Task.WhenAny(pending).WaitAsync(runtime.Token);
                        await completed;
                        pending.Remove(completed);
                    }
                    exitCode = child.ExitCode;
                }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                { throw new BridgeException("native_run_timeout", "Native execution exceeded its approved timeout or broker lifetime"); }
                finally
                {
                    runtime.Cancel();
                    try { await Task.WhenAll(stdout, stderr, wait).WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (Exception) { /* The primary failure is reported after independent teardown. */ }
                }
            }
            catch (OperationCanceledException) { failure = new OperationCanceledException("Native execution was canceled", cancellationToken); }
            catch (BridgeException e) { failure = e; }
            catch (Exception) { failure = new BridgeException("native_launch_failed", "Native setup or execution failed; raw process and transport exceptions are suppressed"); }
            finally
            {
                // Teardown is independent of the caller's canceled token, and every later cleanup step
                // executes even if an earlier one fails. Revocation failure takes precedence over success.
                var stopped = await StopChildAsync(child);
                _credential = null;
                Volatile.Write(ref _closed, true);
                _successfulExit = failure is null && exitCode == 0 && stopped && !linked.IsCancellationRequested;
                try { await ConfirmTerminationAsync(); }
                catch (BridgeException e) { failure = e; }
                var removed = RemoveState(state);
                child?.Dispose();
                if (failure is null && !stopped) failure = new BridgeException("native_shutdown_unconfirmed", "Broker credential rejection is confirmed, but child termination was not confirmed");
                if (failure is null && !removed) failure = new BridgeException("native_state_cleanup_unconfirmed", "Broker credential rejection is confirmed, but isolated native-state removal was not confirmed");
            }
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return new(exitCode, SessionId, RevocationConfirmed, ClosureConfirmed, SameInstanceConfirmed);
        }
        finally { _gate.Release(); }
    }

    private void VerifyRemoteBinding(BrokerResult result)
    {
        if (result.IsError || result.Text.Count != 1) throw BindingMismatch();
        try
        {
            using var parsed = JsonDocument.Parse(result.Text[0]);
            Wire.UniqueProperties(parsed.RootElement);
            var session = parsed.RootElement.GetProperty("session");
            if (session.GetProperty("id").GetString() != SessionId || session.GetProperty("harness").GetString() != Harness ||
                session.GetProperty("project").GetString() != _options.Launch.Project ||
                !_options.Launch.MatchesReportedWorkspace(session.GetProperty("workspace").GetString()) ||
                session.GetProperty("expiresAt").GetInt64() != _binding.ExpiresAt || session.GetProperty("status").GetString() != "active")
                throw BindingMismatch();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { throw BindingMismatch(); }
    }

    private TimeSpan RemainingAuthority() =>
        DateTimeOffset.FromUnixTimeSeconds(Math.Min(_binding.ExpiresAt, _approvalExpiresAt ?? long.MaxValue)) - DateTimeOffset.UtcNow;

    private ProcessStartInfo BuildStartInfo(string state, string descriptor)
    {
        var start = new ProcessStartInfo(_options.ExecutablePath)
        {
            UseShellExecute = false, WorkingDirectory = _options.Launch.Workspace,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (var pair in _options.ProviderEnvironment) start.Environment.Add(pair.Key, pair.Value);
        foreach (var pair in new Dictionary<string, string>
        {
            ["PATH"] = "/usr/bin:/bin", ["HOME"] = state, ["COPILOT_HOME"] = state,
            ["XDG_CONFIG_HOME"] = state, ["XDG_CACHE_HOME"] = Path.Combine(state, "cache"),
            ["COPILOT_OFFLINE"] = "true", ["NO_COLOR"] = "1", ["USE_TGREP"] = "false",
            ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = "/dev/null"
        }) start.Environment.Add(pair.Key, pair.Value);
        foreach (var argument in new[]
        {
            "--no-custom-instructions", "--no-auto-update", "--disable-builtin-mcps", "--no-remote", "--no-remote-export",
            "--no-bash-env", "--no-ask-user", "--log-level=none", "--session-id=" + SessionId,
            "--additional-mcp-config=@/proc/self/fd/" + descriptor,
            "--available-tools=" + string.Join(',', _toolNames.Select(name => "switchboard/" + name)),
            "--allow-tool=switchboard", "--secret-env-vars=COPILOT_PROVIDER_API_KEY,COPILOT_PROVIDER_BEARER_TOKEN", "-p", _options.Prompt
        }) start.ArgumentList.Add(argument);
        return start;
    }

    private static void ValidateWorkspace(string workspace)
    {
        if (!Directory.Exists(workspace)) throw new BridgeException("native_workspace_invalid", "The approved workspace must exist");
        // This is deliberately conservative. No claim of protection against a malicious same-user
        // process or workspace mutation is made. Use an approved OS sandbox for adversarial repositories.
        for (var current = new DirectoryInfo(workspace); current is not null; current = current.Parent)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new BridgeException("native_workspace_invalid", "Symlinked workspace ancestry is unsupported in the first native mode");
            foreach (var relative in new[] { ".copilot", ".claude", ".mcp.json", ".github/hooks", ".github/skills", ".github/agents", ".github/plugins", ".github/mcp.json", ".github/copilot/settings.json", ".github/copilot/settings.local.json", ".agents/skills" })
                if (Path.Exists(Path.Combine(current.FullName, relative)))
                    throw new BridgeException("native_workspace_configuration", "Unsupported auto-loaded configuration source: " + Path.Combine(current.FullName, relative) + ". Use a clean dedicated messaging workspace with its own approved binding; do not alter project configuration.");
        }
    }

    private static async Task RelayAsync(StreamReader reader, TextWriter writer, string[] secrets, CancellationToken token)
    {
        var minimalJson = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var patterns = secrets.SelectMany(s => new[] { s, JsonSerializer.Serialize(s)[1..^1],
            JsonSerializer.Serialize(s, minimalJson)[1..^1] }).Distinct().OrderByDescending(s => s.Length).ToArray();
        var reserve = patterns.Max(s => s.Length) - 1;
        var pending = "";
        var buffer = new char[4096];
        long count = 0;
        while (true)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(), token);
            if (n == 0) break;
            count += n;
            if (count > 8 * 1024 * 1024) throw new BridgeException("native_output_limit", "Native output exceeded the fixed safety bound");
            pending += new string(buffer, 0, n);
            foreach (var secret in patterns) pending = pending.Replace(secret, "[redacted]", StringComparison.Ordinal);
            var length = Math.Max(0, pending.Length - reserve);
            if (length == 0) continue;
            await writer.WriteAsync(pending.AsMemory(0, length), token).WaitAsync(token);
            await writer.FlushAsync(token).WaitAsync(token);
            pending = pending[length..];
        }
        foreach (var secret in patterns) pending = pending.Replace(secret, "[redacted]", StringComparison.Ordinal);
        await writer.WriteAsync(pending.AsMemory(), token).WaitAsync(token);
        await writer.FlushAsync(token).WaitAsync(token);
    }

    private static async Task<bool> StopChildAsync(Process? child)
    {
        if (child is null) return true;
        try
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync(bound.Token);
            return child.HasExited;
        }
        catch (InvalidOperationException) { return true; } // Process.Start failed before a child existed.
        catch (Exception) { return false; }
    }
    private static bool RemoveState(string? state)
    {
        if (state is null) return true;
        try { Directory.Delete(state, recursive: true); return !Directory.Exists(state); }
        catch (Exception) { return false; }
    }
    private async Task ConfirmTerminationAsync()
    {
        if (_authorityEnded) return;
        try
        {
            if (_successfulExit) _store.CloseSession(SessionId); else _store.Revoke(SessionId);
            _terminalState = _store.ListSessions().Single(s => s.Id == SessionId).Status;
            // A copied database can contain the same UUID/token/profile while the configured broker
            // still serves the original. Local success alone cannot prove that broker lost authority.
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var broker = new BrokerToolClient(_options.BrokerEndpoint, _options.Credential, _brokerInstance);
            try { await broker.ListToolsAsync(bound.Token); }
            catch (BridgeException e) when (e.Code == "broker_unauthorized")
            {
                if (broker.InstanceId is null) throw new InvalidOperationException();
                if (broker.RejectedCredentialState is null || (!_successfulExit && broker.RejectedCredentialState != "revoked"))
                    throw new InvalidOperationException();
                _terminalState = broker.RejectedCredentialState;
                Volatile.Write(ref _authorityEnded, true); return;
            }
            throw new InvalidOperationException();
        }
        catch (Exception)
        {
            throw new BridgeException(_successfulExit ? "closure_unconfirmed" : "revocation_unconfirmed",
                "Local native execution is stopped, but its broker credential rejection was not confirmed. Verify the exact broker/database and session with the protected operator CLI; finite credential expiry remains active. Explicit revoke also cancels accepted messages.");
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _gate.WaitAsync();
        try { _credential = null; Volatile.Write(ref _closed, true); await ConfirmTerminationAsync(); }
        finally { _gate.Release(); }
    }
    public override string ToString() => $"Native Copilot session {SessionId}";
}
