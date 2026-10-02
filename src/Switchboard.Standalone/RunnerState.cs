using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Switchboard.Standalone;

internal sealed record RunnerConfiguration(int Version, string Database, string Broker, string Copilot,
    WorkerProfileView Profile, int TimeoutSeconds, bool ManagementTools);
internal sealed record RunnerIntent(int Version, string ConfigurationSha256, string RequestId,
    SessionView Sender, SessionView[] Recipients, long ExpiresAt, long PolicyRevision);
internal sealed record RunnerProof(int Version, string IntentSha256, string Fingerprint);
internal sealed record RunnerLaunchAdmission(int Version, string IntentSha256, string Fingerprint, long AdmittedAt);
internal sealed record RunnerLaunchOutcome(int Version, int? ExitCode, string State);
internal sealed record RunnerStatus(string RequestId, string Preparation, string Launch, WorkerReadiness? Readiness,
    string[] CapacityWarnings);

/// <summary>Protected operator files, not a credential store, grant issuer, queue or scheduler.
/// The operator owns this stable directory and must not copy/reset it to repeat a native invocation.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class RunnerState
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    internal static readonly string[] CapacityWarnings =
    [
        "Pilot envelope only: 70 active workers/15 projects were tested functionally, not under sustained load.",
        "4096 requests remain seven days beyond expiry; 70 new requests/hour fills capacity in about 58 hours.",
        "10000 session/profile bindings are retained; about 142 full 70-worker rotations, with no binding archival.",
        "100000 retained messages; 70 messages/minute exceeds that cap in one day. Maintenance is explicit."
    ];
    internal string Root { get; }
    internal RunnerConfiguration Configuration { get; }
    internal string ConfigurationSha256 => Digest(Configuration);
    private string ConfigPath => Path.Combine(Root, "runner.json");
    private RunnerState(string root, RunnerConfiguration configuration) { Root = root; Configuration = configuration; }

    internal static RunnerState Configure(string root, string database, string broker, string copilot,
        string profileId, int timeoutSeconds = 600, bool managementTools = false)
    {
        if (!OperatingSystem.IsLinux()) throw Error("runner_platform", "This runner currently supports Linux only");
        root = FullPath(root); database = FullPath(database); copilot = FullPath(copilot);
        ExistingFile(database); NativeCopilotOptions.RejectKnownNpmLoader(copilot); ExistingFile(copilot);
        var endpoint = new Uri(broker, UriKind.Absolute);
        if (!NativeCopilotOptions.LiteralLoopback(endpoint) || endpoint.AbsolutePath != "/mcp" || endpoint.AbsoluteUri.Length > 1024)
            throw Error("runner_endpoint", "Use exact /mcp on a literal loopback HTTP endpoint");
        if (timeoutSeconds is < 1 or > 3600) throw Error("runner_configuration", "Runtime must be 1..3600 seconds");
        var profile = new QueueStore(database).PolicyStatus().Profiles.SingleOrDefault(x => x.Profile.Id == profileId)
            ?? throw Error("runner_profile", "Create the trusted worker profile first");
        if (!profile.Enabled || profile.Profile.Harness != NativeCopilotLauncher.Harness)
            throw Error("runner_profile", "Require an enabled copilot-native profile");
        var launch = new TrustedLaunch(profile.Profile.Project, profile.Profile.Workspace);
        if (launch.Workspace != profile.Profile.Workspace || !Directory.Exists(launch.Workspace))
            throw Error("runner_workspace", "The profile must contain the existing canonical actual workspace");
        NoLinks(launch.Workspace); OutsideWorkspace(root, launch.Workspace); OutsideWorkspace(database, launch.Workspace);
        var config = new RunnerConfiguration(1, database, endpoint.AbsoluteUri, copilot, profile, timeoutSeconds, managementTools);
        NoLinks(root);
        if (!Directory.Exists(root)) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        RequirePrivate(root);
        var state = new RunnerState(root, config);
        using var gate = state.Lock();
        if (File.Exists(state.ConfigPath))
        {
            if (Digest(Read<RunnerConfiguration>(state.ConfigPath)) != Digest(config))
                throw Error("runner_configuration_changed", "Existing runner configuration is immutable; use a separately reviewed new state directory");
        }
        else
        {
            if (Directory.EnumerateFileSystemEntries(root).Any(x => Path.GetFileName(x) != ".runner.lock"))
                throw Error("runner_configuration_missing", "Unconfigured nonempty state cannot be adopted");
            WriteOnce(state.ConfigPath, config);
        }
        return state;
    }

    internal static RunnerState Open(string root)
    {
        root = FullPath(root); RequirePrivate(root);
        var config = Read<RunnerConfiguration>(Path.Combine(root, "runner.json"));
        if (config.Version != 1 || config.Profile is null || config.Profile.Profile is null ||
            config.Database != FullPath(config.Database) || config.Copilot != FullPath(config.Copilot) ||
            config.TimeoutSeconds is < 1 or > 3600 || config.Profile.Profile.Harness != NativeCopilotLauncher.Harness || !config.Profile.Enabled)
            throw Error("runner_configuration", "Unsupported or malformed runner configuration");
        var endpoint = new Uri(config.Broker, UriKind.Absolute);
        if (!NativeCopilotOptions.LiteralLoopback(endpoint) || endpoint.AbsolutePath != "/mcp")
            throw Error("runner_endpoint", "Saved broker endpoint is unsupported");
        var launch = new TrustedLaunch(config.Profile.Profile.Project, config.Profile.Profile.Workspace);
        if (launch.Workspace != config.Profile.Profile.Workspace) throw Error("runner_workspace", "Saved workspace is not canonical");
        NoLinks(launch.Workspace); OutsideWorkspace(root, launch.Workspace); OutsideWorkspace(config.Database, launch.Workspace);
        ExistingFile(config.Database); ExistingFile(config.Copilot);
        return new(root, config);
    }

    internal ConnectionApproval Prepare(string requestId, string sessionId, string[] recipientIds,
        long sessionExpiresAt, long expiresAt, string credential)
    {
        ValidateId(requestId); ValidateSession(sessionId); ValidateCredential(credential);
        if (recipientIds.Length is < 1 or > 32 || recipientIds.Distinct(StringComparer.Ordinal).Count() != recipientIds.Length)
            throw Error("runner_request", "Require 1..32 distinct exact recipient sessions");
        foreach (var recipient in recipientIds) ValidateId(recipient);
        using var gate = Lock(); var store = CurrentStore();
        var requestDirectory = RequestDirectory(requestId); RunnerIntent intent;
        var intentPath = Path.Combine(requestDirectory, "intent.json");
        if (File.Exists(intentPath))
        {
            intent = RequireIntent(requestId);
            if (intent.Sender.Id != sessionId || intent.Sender.ExpiresAt != sessionExpiresAt || intent.ExpiresAt != expiresAt ||
                !intent.Recipients.Select(x => x.Id).Order(StringComparer.Ordinal).SequenceEqual(recipientIds.Order(StringComparer.Ordinal)))
                throw Error("runner_request_changed", "Retry must preserve the saved session, recipients and absolute deadlines");
        }
        else
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (sessionExpiresAt <= now || sessionExpiresAt > now + 86400 || expiresAt <= now || expiresAt > sessionExpiresAt)
                throw Error("runner_request", "Require fixed future deadlines within one day; route cannot outlive the session");
            var policy = store.PolicyStatus();
            var recipients = recipientIds.Order(StringComparer.Ordinal).Select(x => store.DescribeSession(x).Session).ToArray();
            if (recipients.Any(x => x.Status != "active")) throw Error("runner_request", "Recipients must be active exact sessions");
            var profile = Configuration.Profile.Profile;
            intent = new(1, ConfigurationSha256, requestId,
                new(sessionId, profile.Harness, profile.Project, profile.Workspace, sessionExpiresAt, "active"), recipients, expiresAt, policy.Revision);
            EnsureRequestDirectory(requestDirectory);
            WriteOnce(intentPath, intent); // Before the broker transaction: retry never recalculates authority inputs.
        }
        var existing = FindMatching(store, intent);
        ConnectionApproval approval;
        if (existing is not null)
        {
            // Exact binding replay verifies the supplied credential without renewing or reviving it.
            store.RegisterSession(new(intent.Sender.Id, intent.Sender.Harness, intent.Sender.Project, intent.Sender.Workspace,
                QueueStore.HashToken(credential), intent.Sender.ExpiresAt));
            approval = existing;
        }
        else
        {
            if (File.Exists(Path.Combine(requestDirectory, "proof.json")))
                throw Error("runner_record_unavailable", "A previously prepared request is no longer in the broker; it cannot be recreated from an old receipt");
            approval = store.PrepareWorker(Configuration.Profile.Profile.Id, intent.Sender.Id, QueueStore.HashToken(credential),
                intent.Sender.ExpiresAt, new(intent.RequestId, intent.Sender.Id, intent.Recipients.Select(x => x.Id).ToArray(), intent.ExpiresAt, intent.PolicyRevision));
        }
        SaveProof(intent, approval); return approval;
    }

    internal RunnerStatus Status(string requestId)
    {
        using var gate = Lock(); var store = CurrentStore(); var intent = RequireIntent(requestId);
        var approval = FindMatching(store, intent);
        if (approval is not null) SaveProof(intent, approval);
        var launchPath = Path.Combine(RequestDirectory(requestId), "launch.json");
        var outcomePath = Path.Combine(RequestDirectory(requestId), "outcome.json");
        var launch = File.Exists(launchPath) ? "admitted_unknown" : "not_started";
        if (File.Exists(outcomePath))
        {
            if (!File.Exists(launchPath)) throw Error("runner_receipt", "Outcome has no prior launch admission");
            var outcome = Read<RunnerLaunchOutcome>(outcomePath);
            if (outcome.Version != 1 || outcome.State is not ("completed" or "failed_or_unconfirmed")) throw Error("runner_receipt", "Unsupported outcome");
            launch = outcome.State;
        }
        var prepared = approval is null ? (File.Exists(Path.Combine(RequestDirectory(requestId), "proof.json")) ? "record_unavailable" : "not_prepared") : "prepared";
        return new(requestId, prepared, launch, approval is null ? null : store.InspectWorkerRequest(requestId, approval.Fingerprint), CapacityWarnings);
    }

    internal async Task<int> LaunchAsync(string requestId, string tokenVariable, string prompt,
        Func<string[], Task<int>>? invoke = null)
    {
        string[] arguments;
        using (var gate = Lock())
        {
            var store = CurrentStore(); var intent = RequireIntent(requestId);
            if (File.Exists(Path.Combine(RequestDirectory(requestId), "launch.json")))
                throw Error("runner_launch_already_admitted", "A prior invocation was admitted. Inspect status and the broker; never retry an unknown model run. Use a fresh approved session");
            if (File.Exists(Path.Combine(RequestDirectory(requestId), "outcome.json")))
                throw Error("runner_receipt", "An outcome without its launch admission is inconsistent; inspect protected state and do not repeat the invocation");
            var approval = FindMatching(store, intent) ?? throw Error("runner_not_prepared", "Reconcile or complete the saved preparation first");
            SaveProof(intent, approval);
            NativeApprovalPreflight.RequireLocal(store, new(requestId, approval.Fingerprint), intent.Sender.Id);
            ValidateEnvironmentName(tokenVariable);
            var credential = Environment.GetEnvironmentVariable(tokenVariable) ?? throw Error("credential_unavailable", "Supply the existing session credential in the named variable");
            ValidateCredential(credential);
            if (store.Authenticate(credential) != intent.Sender.Id) throw Error("runner_credential", "Credential must belong to the saved exact session");
            if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32768 || prompt.Contains('\0')) throw Error("runner_prompt", "Require a nonempty prompt of at most32768 characters");
            var c = Configuration;
            arguments = ["--database", c.Database, "--copilot", c.Copilot, "--session", intent.Sender.Id,
                "--project", intent.Sender.Project, "--workspace", intent.Sender.Workspace, "--broker", c.Broker,
                "--token-env", tokenVariable, "--prompt", prompt, "--timeout-seconds", c.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--management-tools", c.ManagementTools ? "true" : "false", "--approval-request", requestId, "--approval-fingerprint", approval.Fingerprint];
            NativeCopilotCommand.Parse(arguments);
            // Persist before invoking anything that could create a child. A failed/unknown invocation
            // cannot be retried through this state. No prompt, token or provider configuration is saved.
            WriteOnce(Path.Combine(RequestDirectory(requestId), "launch.json"), new RunnerLaunchAdmission(1, Digest(intent), approval.Fingerprint, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }
        try
        {
            var exitCode = await (invoke ?? NativeCopilotCommand.RunAsync)(arguments);
            WriteOnce(Path.Combine(RequestDirectory(requestId), "outcome.json"), new RunnerLaunchOutcome(1, exitCode, exitCode == 0 ? "completed" : "failed_or_unconfirmed"));
            return exitCode;
        }
        catch
        {
            // Failure to record is uncertainty too. Never replace the original exception with raw IO detail.
            try { WriteOnce(Path.Combine(RequestDirectory(requestId), "outcome.json"), new RunnerLaunchOutcome(1, null, "failed_or_unconfirmed")); } catch { }
            throw;
        }
    }

    private QueueStore CurrentStore()
    {
        if (Digest(Read<RunnerConfiguration>(ConfigPath)) != ConfigurationSha256) throw Error("runner_configuration_changed", "Saved configuration changed; stop and review it");
        ExistingFile(Configuration.Database);
        var store = new QueueStore(Configuration.Database);
        var current = store.PolicyStatus().Profiles.SingleOrDefault(x => x.Profile.Id == Configuration.Profile.Profile.Id);
        if (current != Configuration.Profile) throw Error("runner_profile_changed", "Trusted profile changed; review a new runner configuration and fresh sessions");
        return store;
    }
    private RunnerIntent RequireIntent(string requestId)
    {
        ValidateId(requestId);
        var intent = Read<RunnerIntent>(Path.Combine(RequestDirectory(requestId), "intent.json"));
        if (intent.Version != 1 || intent.ConfigurationSha256 != ConfigurationSha256 || intent.RequestId != requestId ||
            intent.Sender is null || intent.Recipients is null || intent.Recipients.Length is < 1 or > 32 ||
            intent.Sender.Harness != Configuration.Profile.Profile.Harness || intent.Sender.Project != Configuration.Profile.Profile.Project ||
            intent.Sender.Workspace != Configuration.Profile.Profile.Workspace || intent.Sender.Status != "active" ||
            intent.Recipients.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != intent.Recipients.Length)
            throw Error("runner_receipt", "Saved preparation does not match this runner configuration");
        ValidateSession(intent.Sender.Id); return intent;
    }
    private ConnectionApproval? FindMatching(QueueStore store, RunnerIntent intent)
    {
        string? after = null;
        for (var scanned = 0; scanned < 4200; scanned += 100)
        {
            var page = store.ListConnectionRequests(limit: 100, afterId: after);
            var found = page.FirstOrDefault(x => x.Id == intent.RequestId);
            if (found is not null)
            {
                if (found.Sender != intent.Sender || found.SenderProfile != Configuration.Profile.Profile.Id || found.PolicyRevision != intent.PolicyRevision ||
                    found.ExpiresAt != intent.ExpiresAt || !found.Recipients.OrderBy(x => x.Id, StringComparer.Ordinal).SequenceEqual(intent.Recipients.OrderBy(x => x.Id, StringComparer.Ordinal)))
                    throw Error("runner_request_changed", "Existing request differs from the immutable saved preparation");
                return found;
            }
            if (page.Count < 100) return null;
            after = page[^1].Id;
        }
        throw Error("runner_capacity", "Request reconciliation exceeds the supported policy bound");
    }
    private void SaveProof(RunnerIntent intent, ConnectionApproval approval)
        => WriteOnce(Path.Combine(RequestDirectory(intent.RequestId), "proof.json"), new RunnerProof(1, Digest(intent), approval.Fingerprint));
    private string RequestDirectory(string requestId) => Path.Combine(Root, "requests", Digest(requestId));
    private void EnsureRequestDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path)!; NoLinks(parent);
        if (!Directory.Exists(path) && Directory.Exists(parent) && Directory.EnumerateDirectories(parent).Take(4096).Count() >= 4096)
            throw Error("runner_capacity", "Runner retains4096 preparation receipts; use a reviewed new operator state, never reset admitted runs");
        Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        RequirePrivate(parent); RequirePrivate(path);
    }
    private FileStream Lock()
    {
        RequirePrivate(Root); var path = Path.Combine(Root, ".runner.lock"); NoLinks(path);
        try { return new FileStream(path, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }); }
        catch (IOException) { throw Error("runner_busy", "Another operator command is using this state; reconcile after it finishes"); }
    }
    private static void WriteOnce<T>(string path, T value)
    {
        NoLinks(path); RequirePrivate(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > 65536) throw Error("runner_receipt", "Operator record exceeds65536 bytes");
        if (File.Exists(path))
        {
            if (Digest(Read<T>(path)) != Digest(value)) throw Error("runner_receipt_changed", "An existing immutable operator record differs");
            return;
        }
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(stage, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            NewFilePublication.Publish(stage, path);
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* A private stage may need cleanup; a successfully published receipt remains authoritative. */ }
        }
    }
    private static T Read<T>(string path)
    {
        ExistingFile(path); RequirePrivate(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 65536) throw Error("runner_receipt", "Invalid operator record size");
        try
        {
            using var document = JsonDocument.Parse(stream); Wire.UniqueProperties(document.RootElement);
            return document.RootElement.Deserialize<T>(Json) ?? throw Error("runner_receipt", "Operator record is empty");
        }
        catch (JsonException) { throw Error("runner_receipt", "Malformed or unsupported operator record"); }
    }
    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private static string FullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl)) throw Error("runner_path", "Use an absolute operator-controlled path");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static void ExistingFile(string path) { NoLinks(path); if (!File.Exists(path)) throw Error("runner_file_missing", "A required operator file does not exist; no replacement was created"); }
    private static void NoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current) || new FileInfo(current).LinkTarget is not null) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw Error("runner_path", "Symbolic links are unsupported in operator state paths");
    }
    private static void RequirePrivate(string path)
    {
        NoLinks(path);
        if (!OperatingSystem.IsLinux() || (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw Error("runner_state_permissions", "Operator state must already be owner-only; existing permissions are never changed");
    }
    private static void OutsideWorkspace(string path, string workspace)
    {
        var relative = Path.GetRelativePath(workspace, path);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw Error("runner_path", "Keep operator state and database outside the actual worker workspace");
    }
    private static void ValidateId(string value)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl)) throw Error("runner_request", "Use a bounded nonempty exact ID"); }
    private static void ValidateSession(string value)
    { if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty || id.ToString("D") != value) throw Error("runner_request", "Use a fresh canonical lowercase UUID session"); }
    private static void ValidateCredential(string value)
    { if (value is null || value.Length is < 24 or > 512 || value.Any(char.IsControl)) throw Error("runner_credential", "Require an existing bounded session credential"); }
    internal static void ValidateEnvironmentName(string value)
    { if (string.IsNullOrEmpty(value) || value.Length > 128 || !(char.IsAsciiLetter(value[0]) || value[0] == '_') || value.Any(x => !char.IsAsciiLetterOrDigit(x) && x != '_')) throw Error("runner_credential", "Provide an environment variable name, not a credential"); }
    private static BridgeException Error(string code, string message) => new(code, message);
}
