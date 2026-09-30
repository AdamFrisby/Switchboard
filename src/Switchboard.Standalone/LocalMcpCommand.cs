using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Switchboard.Standalone;

/// <summary>Trusted terminal diagnostics, with no registration, route or lifecycle authority.</summary>
internal static class LocalMcpCommand
{
    internal const string Help = """
        Call a local broker as one existing approved session. No model or provider is started.

          switchboard-standalone mcp info   --broker http://127.0.0.1:5080/mcp --token-env VARIABLE
          switchboard-standalone mcp send   --broker URL --token-env VARIABLE
              --recipient SESSION --dedupe-key STABLE_KEY --body-file UTF8_FILE
              [--ttl-seconds 3600] [--expires-at UNIX_SECONDS] [--parent-message-id ID]
          switchboard-standalone mcp read   --broker URL --token-env VARIABLE [--limit 1]
          switchboard-standalone mcp ack    --broker URL --token-env VARIABLE --inbox-file JSON_FILE
          switchboard-standalone mcp status --broker URL --token-env VARIABLE --message-id ID

        Literal loopback HTTP /mcp only. Existing credential is read from the named environment variable.
        Output is JSON; failures return nonzero. No automatic retry, registration, close or revocation.
        Read LEASES work. Save output privately; ack requires exactly one saved inbox item, after processing.
        Send acceptance is not processing completion. Retry send with identical key, body and expiry options.
        A transport timeout may have committed: inspect status/retry the same send, never invent a new key.
        This trusted operator client is not a session-isolating launcher for model-accessible shells.
        """;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    internal static async Task<int> RunAsync(string[] args, TextWriter? output = null, TextWriter? error = null,
        Func<string, string?>? environment = null, Func<Uri, string, IBrokerTools>? connect = null)
    {
        output ??= Console.Out; error ??= Console.Error; environment ??= Environment.GetEnvironmentVariable;
        if (args is ["--help"] or ["help"]) { output.WriteLine(Help); return 0; }
        IBrokerTools? broker = null;
        try
        {
            var (operation, endpoint, variable, arguments) = Parse(args);
            var credential = environment(variable);
            if (credential is null || credential.Length is < 24 or > 512 || credential.Any(c => c < 33 || c > 126))
                throw new BridgeException("credential_unavailable", "The named variable must contain the existing approved session credential");
            broker = connect is null ? new BrokerToolClient(endpoint, credential) : connect(endpoint, credential);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var catalog = await ToolCatalog.DiscoverAsync(broker, timeout.Token);
            catalog.ValidateCall(operation, arguments);
            var response = await broker.CallAsync(operation, arguments, timeout.Token);
            if (response.Text.Count != 1) throw new BridgeException("invalid_result", "Expected one JSON broker result");
            var payload = JsonNode.Parse(response.Text[0]);
            // Decode JSON first, so escaped quotes/backslashes cannot hide an echoed credential.
            Scrub(payload, credential);
            var text = payload?.ToJsonString(Json) ?? "null";
            (response.IsError ? error : output).WriteLine(text);
            return response.IsError ? 1 : 0;
        }
        catch (BridgeException e) { Error(e.Code, e.Message); return 1; }
        catch (OperationCanceledException) { Error("transport_unconfirmed", "Request timed out; its processing outcome is unknown. Do not blindly retry a read or ACK"); return 1; }
        catch (HttpRequestException) { Error("transport_unconfirmed", "Broker transport failed; its processing outcome is unknown. Check the exact endpoint and durable state"); return 1; }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or JsonException)
        { Error("invalid_argument", "Invalid options or input file. Use mcp --help; acknowledgement needs exactly one saved inbox item"); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Error("input_unavailable", "Cannot read the selected input file; check its path, size and access"); return 2; }
        finally { (broker as IDisposable)?.Dispose(); }
        void Error(string code, string message) => error.WriteLine(JsonSerializer.Serialize(new { code, message }, Json));
    }

    internal static (string Operation, Uri Endpoint, string Variable, JsonElement Arguments) Parse(string[] args)
    {
        if (args.Length == 0) throw new ArgumentException("Choose a command");
        var allowed = args[0] switch
        {
            "info" => Array.Empty<string>(),
            "send" => ["recipient", "dedupe-key", "body-file", "ttl-seconds", "expires-at", "parent-message-id"],
            "read" => ["limit"], "ack" => ["inbox-file"], "status" => ["message-id"],
            _ => throw new ArgumentException("Unknown command")
        };
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Expected option pairs");
            var name = args[i][2..];
            if (!(name is "broker" or "token-env" || allowed.Contains(name)) || !values.TryAdd(name, args[i + 1])) throw new ArgumentException("Unknown/repeated option");
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("Missing option");
        var endpoint = new Uri(Required("broker"), UriKind.Absolute);
        BrokerToolClient.ValidateEndpoint(endpoint);
        if (endpoint.Scheme != "http" || !IPAddress.TryParse(endpoint.IdnHost, out var ip) || !IPAddress.IsLoopback(ip) || endpoint.AbsolutePath != "/mcp")
            throw new ArgumentException("Local /mcp endpoint required");
        var variable = Required("token-env");
        if (variable.Length > 128 || !(char.IsAsciiLetter(variable[0]) || variable[0] == '_') || variable.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("Environment variable name required");
        var parameters = new Dictionary<string, object?>();
        var operation = args[0] switch
        {
            "info" => "switchboard_session_info", "send" => "switchboard_send", "read" => "switchboard_read_inbox",
            "ack" => "switchboard_ack", _ => "switchboard_message_status"
        };
        if (args[0] == "send")
        {
            parameters["recipient"] = Required("recipient"); parameters["dedupe_key"] = Required("dedupe-key");
            parameters["body"] = ReadFile(Required("body-file"), 16384);
            parameters["ttl_seconds"] = values.TryGetValue("ttl-seconds", out var ttl) ? int.Parse(ttl, CultureInfo.InvariantCulture) : 3600;
            if (values.TryGetValue("expires-at", out var expiry)) parameters["expires_at"] = long.Parse(expiry, CultureInfo.InvariantCulture);
            if (values.TryGetValue("parent-message-id", out var parent)) parameters["parent_message_id"] = parent;
        }
        else if (args[0] == "read") parameters["limit"] = values.TryGetValue("limit", out var limit) ? int.Parse(limit, CultureInfo.InvariantCulture) : 1;
        else if (args[0] == "status") parameters["message_id"] = Required("message-id");
        else if (args[0] == "ack")
        {
            using var inbox = JsonDocument.Parse(ReadFile(Required("inbox-file"), 256 * 1024));
            if (inbox.RootElement.ValueKind != JsonValueKind.Array || inbox.RootElement.GetArrayLength() != 1) throw new ArgumentException("Need exactly one inbox item");
            var item = inbox.RootElement[0];
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("messageId", out var id) || id.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("leaseReceipt", out var receipt) || receipt.ValueKind != JsonValueKind.String) throw new ArgumentException("Invalid inbox item");
            parameters["message_id"] = id.GetString(); parameters["lease_receipt"] = receipt.GetString();
        }
        return (operation, endpoint, variable, JsonSerializer.SerializeToElement(parameters));
    }
    private static string ReadFile(string path, int maximum)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > maximum) throw new ArgumentException("Input exceeds command limit");
        var bytes = new byte[maximum + 1]; var count = 0;
        while (count < bytes.Length)
        {
            var n = stream.Read(bytes, count, bytes.Length - count); if (n == 0) break; count += n;
        }
        if (count > maximum) throw new ArgumentException("Input exceeds command limit");
        return new UTF8Encoding(false, true).GetString(bytes, 0, count);
    }
    private static void Scrub(JsonNode? node, string credential)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToArray())
            {
                if (pair.Key.Contains(credential, StringComparison.Ordinal)) throw new BridgeException("invalid_result", "Broker response contains credential material");
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text)) obj[pair.Key] = text.Replace(credential, "[REDACTED]", StringComparison.Ordinal);
                else Scrub(pair.Value, credential);
            }
        }
        else if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++)
                if (array[i] is JsonValue value && value.TryGetValue<string>(out var text)) array[i] = text.Replace(credential, "[REDACTED]", StringComparison.Ordinal);
                else Scrub(array[i], credential);
        else if (node is JsonValue value && value.TryGetValue<string>(out var text) && text.Contains(credential, StringComparison.Ordinal))
            throw new BridgeException("invalid_result", "Broker response contains credential material");
    }
}
