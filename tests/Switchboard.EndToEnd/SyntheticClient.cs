using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Switchboard.EndToEnd;

internal static class SyntheticClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static async Task<int> RunAsync()
    {
        // The controller injects exactly this process's synthetic credential, never argv/files.
        var token = Environment.GetEnvironmentVariable("SWITCHBOARD_E2E_TOKEN")!;
        Environment.SetEnvironmentVariable("SWITCHBOARD_E2E_TOKEN", null);
        var endpoint = new Uri(Environment.GetEnvironmentVariable("SWITCHBOARD_E2E_ENDPOINT")!);
        if (endpoint.Scheme != "http" || !endpoint.IsLoopback) return 2;
        var ledger = new ReceiverLedger(Environment.GetEnvironmentVariable("SWITCHBOARD_E2E_LEDGER")!);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false });
        await using var transport = new HttpClientTransport(new()
        {
            Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        }, http);
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: startup.Token);
        var tools = await client.ListToolsAsync(cancellationToken: startup.Token);
        await Reply(new { ready = true, tools = tools.Select(t => t.Name).Order().ToArray() });
        while (await Console.In.ReadLineAsync() is { } line)
        {
            try
            {
                using var request = JsonDocument.Parse(line); var root = request.RootElement;
                switch (root.GetProperty("operation").GetString())
                {
                    case "tool":
                        var parameters = JsonSerializer.Deserialize<Dictionary<string, object?>>(root.GetProperty("arguments"), Json)!;
                        await Reply(await Call(root.GetProperty("name").GetString()!, parameters)); break;
                    case "receive-commit":
                        var result = await Call("switchboard_read_inbox", new() { ["limit"] = 1 });
                        if (result.IsError || result.Payload.GetArrayLength() != 1) throw new InvalidOperationException("Expected one leased message");
                        var message = result.Payload[0].Clone();
                        var committed = ledger.Apply(message);
                        // No ack here. The controller kills this owned process after this durable signal.
                        await Reply(new { message, ledger = committed }); break;
                    case "apply": await Reply(ledger.Apply(root.GetProperty("message"))); break;
                    case "ledger": await Reply(ledger.Snapshot()); break;
                    default: throw new InvalidOperationException("Unknown synthetic client command");
                }
            }
            catch (Exception e)
            {
                // Never serialize exception messages, headers, bearer credentials, or SDK logs.
                await Reply(new { clientError = e.GetType().Name });
            }
        }
        return 0;

        async Task<ToolReply> Call(string name, Dictionary<string, object?> parameters)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await client.CallToolAsync(name, parameters, cancellationToken: timeout.Token);
            using var payload = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
            return new(result.IsError == true, payload.RootElement.Clone());
        }
    }
    private static async Task Reply(object value)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value, Json)); await Console.Out.FlushAsync();
    }
    private sealed record ToolReply(bool IsError, JsonElement Payload);
}
