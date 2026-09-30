using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Switchboard.Standalone;

/// <summary>Operator-supplied provenance; never construct this from model arguments or hook payloads.</summary>
public sealed record TrustedLaunch
{
    public string Project { get; }
    public string Workspace { get; }
    public TrustedLaunch(string project, string workspace)
    {
        if (string.IsNullOrWhiteSpace(project) || project.Length > 160 || project.Any(char.IsControl))
            throw new ArgumentException("A trusted project ID is required", nameof(project));
        if (string.IsNullOrWhiteSpace(workspace) || workspace.Length > 4096 || workspace.Any(char.IsControl) || !Path.IsPathFullyQualified(workspace))
            throw new ArgumentException("An absolute trusted workspace is required", nameof(workspace));
        Project = project;
        Workspace = NormalizeWorkspace(workspace);
    }
    private static string NormalizeWorkspace(string workspace) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
    internal bool MatchesReportedWorkspace(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || workspace.Length > 4096 || workspace.Any(char.IsControl) || !Path.IsPathFullyQualified(workspace)) return false;
        try
        {
            return string.Equals(Workspace, NormalizeWorkspace(workspace),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}

/// <summary>
/// One trusted app-server connection generation, one exact host-confirmed thread, one broker principal.
/// This is an in-process boundary, not a network server, identity issuer, approval UI or Codex launcher.
/// </summary>
public sealed class ExactThreadBridge(TrustedLaunch launch, IBrokerTools broker, ToolCatalog catalog)
{
    private const int MaxRememberedCalls = 4096;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string Turn, string Call), string> _completed = new();
    private string? _threadId;
    private int _closed;
    public Guid RuntimeGeneration { get; } = Guid.NewGuid();
    public TrustedLaunch Launch { get; } = launch;
    public string? ThreadId => _threadId;

    public JsonElement InitializeRequest(long requestId) => Wire.Json(new
    {
        id = requestId, method = "initialize", @params = new
        {
            clientInfo = new { name = "switchboard-standalone", version = "0.1.0" },
            capabilities = new { experimentalApi = true }
        }
    });

    /// <summary>A sketch to inspect, not a transport or an instruction to launch real Codex.</summary>
    public JsonElement ThreadStartRequest(long requestId) => Wire.Json(new
    {
        id = requestId, method = "thread/start", @params = new
        {
            cwd = Launch.Workspace, sandbox = "read-only", approvalPolicy = "untrusted",
            dynamicTools = catalog.DynamicTools()
        }
    });

    /// <summary>
    /// Call only with the correlated thread/start response read from the trusted host transport.
    /// thread.sessionId and model-provided cwd/project are intentionally never identity evidence.
    /// Fresh starts only: resume/fork/replacement need separately reviewed lifecycle integration.
    /// </summary>
    public async Task BindThreadStartResponseAsync(long expectedRequestId, JsonElement response, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _closed) != 0 || _threadId is not null)
                throw new BridgeException("binding_closed", "This runtime cannot be bound or rebound");
            Wire.UniqueProperties(response);
            if (response.ValueKind != JsonValueKind.Object || response.TryGetProperty("error", out _) || response.TryGetProperty("method", out _) ||
                !response.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number != expectedRequestId ||
                !response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("thread", out var thread) || thread.ValueKind != JsonValueKind.Object)
                throw new BridgeException("invalid_binding", "A correlated successful thread/start response is required");
            var threadId = Wire.RequiredString(thread, "id");
            if (threadId.Length > 160 || threadId.Any(char.IsControl) ||
                (thread.TryGetProperty("forkedFromId", out var fork) && fork.ValueKind != JsonValueKind.Null))
                throw new BridgeException("invalid_binding", "Forked or invalid host thread cannot use this fresh-start binding");
            // Require host evidence that it honored the workspace. Never adopt a reported replacement.
            if (!result.TryGetProperty("cwd", out var cwd) ||
                cwd.ValueKind != JsonValueKind.String || !Launch.MatchesReportedWorkspace(cwd.GetString()))
                throw new BridgeException("invalid_binding", "Host response must report the approved trusted launch workspace");
            _threadId = threadId;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The transport owner supplies generation out of band. Never read it from callback JSON.
    /// Only item/tool/call is handled. All other server requests fail without granting any approval.
    /// </summary>
    public async Task<JsonElement> DispatchAsync(Guid transportGeneration, JsonElement request, CancellationToken cancellationToken = default)
    {
        var id = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("id", out var found) &&
            found.ValueKind is JsonValueKind.String or JsonValueKind.Number ? found.Clone() : Wire.Json(null);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Wire.UniqueProperties(request);
            if (id.ValueKind == JsonValueKind.Null) return RpcError(id, -32600, "A server request ID is required");
            if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("method", out var method) ||
                method.ValueKind != JsonValueKind.String || method.GetString() != "item/tool/call")
                return RpcError(id, -32601, "Unsupported server request; this bridge grants no approvals");
            if (Volatile.Read(ref _closed) != 0 || _threadId is null || transportGeneration != RuntimeGeneration)
                return Failure(id, "unbound_runtime", "No active exact-thread binding for this transport generation");
            if (!request.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
                return Failure(id, "invalid_protocol", "Missing tool call parameters");
            if (Wire.RequiredString(p, "threadId") != _threadId)
                return Failure(id, "thread_denied", "Tool callback is not from the bound exact thread");
            if (p.TryGetProperty("namespace", out var ns) && ns.ValueKind != JsonValueKind.Null)
                return Failure(id, "tool_denied", "Namespaced calls are not registered by this bridge");
            var turn = Wire.RequiredString(p, "turnId");
            var call = Wire.RequiredString(p, "callId");
            var name = Wire.RequiredString(p, "tool");
            if (turn.Length > 256 || call.Length > 256 || turn.Any(char.IsControl) || call.Any(char.IsControl))
                return Failure(id, "invalid_protocol", "Invalid callback attribution");
            if (!p.TryGetProperty("arguments", out var arguments))
                return Failure(id, "invalid_arguments", "Missing arguments");
            catalog.ValidateCall(name, arguments);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + arguments.GetRawText())));
            var key = (turn, call);
            if (_completed.TryGetValue(key, out var prior))
                return prior == fingerprint ? Failure(id, "duplicate_callback", "This callback was already dispatched; no operation or cached data is replayed") : Failure(id, "call_conflict", "A callback ID was reused with different arguments");
            if (_completed.Count >= MaxRememberedCalls)
                return Failure(id, "runtime_limit", "Bridge callback limit reached; stop this runtime before creating a new approved session");
            BrokerResult result;
            try { result = await broker.CallAsync(name, arguments, cancellationToken); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or BridgeException)
            {
                // Outcome may be unknown (e.g. response lost after a send or inbox lease). Never auto-retry.
                // A new send callback must reuse the stable dedupe key; inbox/ack recovery uses broker fencing.
                result = new(true, ["{\"code\":\"broker_unavailable\",\"message\":\"Broker call failed or outcome is unknown; do not assume processing succeeded\"}"]);
            }
            _completed.Add(key, fingerprint);
            return SuccessEnvelope(id, result);
        }
        catch (BridgeException e) { return Failure(id, e.Code, e.Message); }
        catch (Exception e) when (e is InvalidOperationException or JsonException)
        { return Failure(id, "invalid_protocol", "Malformed host callback"); }
        finally { _gate.Release(); }
    }

    public async Task CloseAsync()
    {
        Interlocked.Exchange(ref _closed, 1); // Reject queued calls immediately; an accepted in-flight operation is not undone.
        await _gate.WaitAsync();
        try { _threadId = null; _completed.Clear(); }
        finally { _gate.Release(); }
    }
    private static JsonElement SuccessEnvelope(JsonElement id, BrokerResult result) => Wire.Json(new
    { id, result = new { contentItems = result.Text.Select(text => new { type = "inputText", text }).ToArray(), success = !result.IsError } });
    private static JsonElement Failure(JsonElement id, string code, string message) =>
        SuccessEnvelope(id, new(true, [JsonSerializer.Serialize(new { code, message })]));
    private static JsonElement RpcError(JsonElement id, int code, string message) => Wire.Json(new { id, error = new { code, message } });
}
