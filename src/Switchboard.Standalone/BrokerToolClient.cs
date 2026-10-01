using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Switchboard.Standalone;

public sealed record BrokerTool(string Name, string Description, JsonElement InputSchema);
public sealed record BrokerResult(bool IsError, IReadOnlyList<string> Text);
public interface IBrokerTools
{
    Task<IReadOnlyList<BrokerTool>> ListToolsAsync(CancellationToken cancellationToken = default);
    Task<BrokerResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken = default);
}

/// <summary>A deliberately narrow, stateless MCP 2.0 client. Its bearer never enters a Codex payload.</summary>
public sealed class BrokerToolClient : IBrokerTools, IDisposable
{
    public const string ProtocolVersion = "2026-07-28";
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private string? _credential;
    private long _nextId;
    private readonly string? _expectedInstance;
    public string? InstanceId { get; private set; }
    public string? RejectedCredentialState { get; private set; }
    public bool SupportsSessionClose { get; private set; }

    public BrokerToolClient(Uri endpoint, string credential, string? expectedInstance = null)
    {
        ValidateEndpoint(endpoint);
        if (credential.Length is < 24 or > 512 || credential.Any(char.IsControl))
            throw new ArgumentException("Invalid session credential", nameof(credential));
        _endpoint = endpoint;
        _credential = credential;
        _expectedInstance = expectedInstance;
        _http = new(CreateTransportHandler())
        { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static HttpClientHandler CreateTransportHandler() => new()
    { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };

    public static void ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            !(endpoint.Scheme == "https" || (endpoint.Scheme == "http" && IPAddress.TryParse(endpoint.IdnHost, out var ip) && IPAddress.IsLoopback(ip))))
            throw new ArgumentException("Use an exact HTTPS MCP URL or literal loopback-IP HTTP, without user info, query or fragment");
    }

    public async Task<IReadOnlyList<BrokerTool>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var tools = new List<BrokerTool>();
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var result = await RequestAsync("tools/list", cursor is null ? new() : new() { ["cursor"] = cursor }, cancellationToken);
            if (!result.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new BridgeException("invalid_catalog", "Broker returned an invalid tool catalog");
            foreach (var tool in list.EnumerateArray())
            {
                if (tools.Count >= 128) throw new BridgeException("invalid_catalog", "Broker catalog exceeds the bridge limit");
                var name = Wire.RequiredString(tool, "name");
                if (!tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw new BridgeException("invalid_catalog", "Tool schema is missing");
                var description = tool.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : name;
                tools.Add(new(name, description, schema.Clone()));
            }
            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind != JsonValueKind.Null ? next.GetString() : null;
            if (cursor is not null && (!cursors.Add(cursor) || cursors.Count > 16))
                throw new BridgeException("invalid_catalog", "Broker catalog pagination did not terminate");
        } while (cursor is not null);
        return tools;
    }

    public async Task<BrokerResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!ToolCatalog.IsAllowed(name)) throw new BridgeException("tool_denied", "Tool is outside the bridge allowlist");
        return await CallCoreAsync(name, arguments, cancellationToken);
    }

    // Trusted native-launch preflight only. Generic bridge callers retain the five-tool allowlist.
    internal Task<BrokerResult> ManagementScopesAsync(CancellationToken cancellationToken = default)
        => CallCoreAsync("switchboard_management_scopes", Wire.Json(new { }), cancellationToken);

    private async Task<BrokerResult> CallCoreAsync(string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        var result = await RequestAsync("tools/call", new() { ["name"] = name, ["arguments"] = JsonNode.Parse(arguments.GetRawText()) }, cancellationToken);
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new BridgeException("invalid_result", "Broker tool returned unsupported content");
        var texts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (Wire.RequiredString(item, "type") != "text")
                throw new BridgeException("invalid_result", "This bridge only accepts broker text results");
            texts.Add(Wire.RequiredString(item, "text", allowEmpty: true));
        }
        return new(result.TryGetProperty("isError", out var error) && error.GetBoolean(), texts);
    }

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = timeout.Token;
        var credential = _credential ?? throw new ObjectDisposedException(nameof(BrokerToolClient));
        parameters["_meta"] = JsonSerializer.SerializeToNode(new Dictionary<string, object>
        {
            [MetaKeys.ProtocolVersion] = ProtocolVersion,
            [MetaKeys.ClientCapabilities] = new { },
            [MetaKeys.ClientInfo] = new { name = "switchboard-standalone", version = "0.1.0" }
        });
        var id = Interlocked.Increment(ref _nextId);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        { Content = JsonContent.Create(new { jsonrpc = "2.0", id, method, @params = parameters }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (parameters["name"] is JsonNode name) request.Headers.Add("Mcp-Name", name.GetValue<string>());
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var instanceValues = response.Headers.TryGetValues("Switchboard-Instance", out var instanceHeader) ? instanceHeader.ToArray() : [];
        InstanceId = instanceValues.Length == 1 && Guid.TryParseExact(instanceValues[0], "N", out _) ? instanceValues[0] : null;
        if (_expectedInstance is not null && InstanceId != _expectedInstance)
            throw new BridgeException("broker_instance_changed", "Configured broker instance changed or did not identify itself");
        var states = response.Headers.TryGetValues("Switchboard-Credential-State", out var stateHeader) ? stateHeader.ToArray() : [];
        RejectedCredentialState = states.Length == 1 && states[0] is "closed" or "revoked" ? states[0] : null;
        var lifecycle = response.Headers.TryGetValues("Switchboard-Session-Lifecycle", out var lifecycleHeader) ? lifecycleHeader.ToArray() : [];
        SupportsSessionClose = lifecycle.Length == 1 && lifecycle[0] == "close-v1";
        // Do not relay raw transport bodies or exception text into the model: they may contain secrets.
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new BridgeException("broker_unauthorized", "Broker rejected the session credential (HTTP 401)");
        if (!response.IsSuccessStatusCode)
            throw new BridgeException("broker_http_error", $"Broker refused the request (HTTP {(int)response.StatusCode})");
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, cancellationToken)) != 0)
        {
            if (buffer.Length + count > MaxResponseBytes) throw new BridgeException("invalid_result", "Broker response exceeds bridge limit");
            buffer.Write(bytes, 0, count);
        }
        var text = Encoding.UTF8.GetString(buffer.ToArray());
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType == "text/event-stream")
        {
            // Stateless Switchboard emits a finite SSE response. Select the matching JSON-RPC response,
            // never an unrelated notification or the first arbitrary data line.
            foreach (var frame in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                var data = string.Join('\n', frame.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal)).Select(line => line[5..].TrimStart(' ')));
                if (data.Length == 0) continue;
                using var document = JsonDocument.Parse(data);
                if (Matches(document.RootElement, id)) return Result(document.RootElement);
            }
            throw new BridgeException("invalid_result", "Broker response correlation failed");
        }
        if (mediaType != "application/json") throw new BridgeException("invalid_result", "Unsupported broker response type");
        using var json = JsonDocument.Parse(text);
        if (!Matches(json.RootElement, id)) throw new BridgeException("invalid_result", "Broker response correlation failed");
        return Result(json.RootElement);
    }
    private static bool Matches(JsonElement root, long id) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("id", out var actual) && actual.ValueKind == JsonValueKind.Number && actual.TryGetInt64(out var n) && n == id;
    private static JsonElement Result(JsonElement root)
    {
        Wire.UniqueProperties(root);
        if (root.TryGetProperty("error", out _)) throw new BridgeException("broker_rpc_error", "Broker rejected the MCP request");
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new BridgeException("invalid_result", "Broker returned no result");
        return result.Clone();
    }
    public void Dispose() { _credential = null; _http.Dispose(); }
}
