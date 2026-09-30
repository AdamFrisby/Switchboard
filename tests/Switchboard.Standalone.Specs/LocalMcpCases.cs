using System.Text.Json;
using Switchboard.Standalone;

internal static class LocalMcpCases
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        const string secret = "synthetic-only-quoted-\"-slash-\\-credential";
        var directory = Path.Combine(Path.GetTempPath(), "switchboard-local-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var stdout = new StringWriter(); var stderr = new StringWriter(); var fake = new LocalFake();
        string[] Args(string command, params string[] options) => [command, "--broker", "http://127.0.0.1:12345/mcp", "--token-env", "SYNTHETIC_TOKEN", .. options];
        async Task<int> Run(params string[] args)
        {
            stdout.GetStringBuilder().Clear(); stderr.GetStringBuilder().Clear();
            return await LocalMcpCommand.RunAsync(args, stdout, stderr, name => name == "SYNTHETIC_TOKEN" ? secret : null, (_, _) => fake);
        }
        void Check(bool value, string label) => check(value, "local MCP command: " + label);
        try
        {
            Check(await Run("--help") == 0 && stdout.ToString().Contains("Read LEASES work"), "help explains leasing and no automatic retry");
            Check(await Run(Args("info")) == 0 && fake.LastTool == "switchboard_session_info", "info uses the existing read-only session tool");
            var body = Path.Combine(directory, "body.txt"); await File.WriteAllTextAsync(body, "synthetic hello");
            Check(await Run(Args("send", "--recipient", "b", "--dedupe-key", "stable", "--body-file", body, "--expires-at", "1900000000")) == 0
                && fake.LastArguments.GetProperty("expires_at").GetInt64() == 1900000000 && fake.LastArguments.GetProperty("body").GetString() == "synthetic hello",
                "send uses a body file and forwards a frozen absolute deadline");
            Check(await Run(Args("read")) == 0 && fake.LastArguments.GetProperty("limit").GetInt32() == 1, "read defaults to one leased item");
            Check(await Run(Args("status", "--message-id", "m1")) == 0 && fake.LastTool == "switchboard_message_status", "status checks only caller-sent work");
            var inbox = Path.Combine(directory, "inbox.json");
            await File.WriteAllTextAsync(inbox, "[{\"messageId\":\"m1\",\"leaseReceipt\":\"receipt1\",\"body\":\"untrusted data\"}]");
            Check(await Run(Args("ack", "--inbox-file", inbox)) == 0 && fake.LastArguments.GetProperty("lease_receipt").GetString() == "receipt1"
                && !fake.LastArguments.TryGetProperty("body", out _), "ack reads exactly the ID and receipt from a saved single-item inbox");
            foreach (var invalid in new[] { "[]", "[{},{}]", "{}", "[{\"messageId\":\"m1\"}]" })
            {
                await File.WriteAllTextAsync(inbox, invalid); var before = fake.Calls;
                Check(await Run(Args("ack", "--inbox-file", inbox)) == 2 && fake.Calls == before, "invalid/ambiguous ack file fails before any MCP call");
            }
            var badArgs = new[]
            {
                new[] { "info", "--broker", "https://example.com/mcp", "--token-env", "SYNTHETIC_TOKEN" },
                new[] { "info", "--broker", "http://localhost:1/mcp", "--token-env", "SYNTHETIC_TOKEN" },
                new[] { "info", "--broker", "http://127.0.0.1:1/wrong", "--token-env", "SYNTHETIC_TOKEN" },
                Args("register"), Args("info", "--sender", "borrowed"), Args("info", "--token-env", "OTHER"),
                new[] { "info", "--broker", "http://127.0.0.1:1/mcp", "--token-env", "token-not-variable" }
            };
            foreach (var args in badArgs) { var before = fake.Calls; Check(await Run(args) == 2 && fake.Calls == before, "unsupported endpoint, authority or option fails before transport"); }
            Check(await Run("info", "--broker", "http://127.0.0.1:1/mcp", "--token-env", "MISSING") == 1 && stderr.ToString().Contains("credential_unavailable"), "missing credential has actionable safe error");
            await File.WriteAllBytesAsync(body, new byte[16385]);
            Check(await Run(Args("send", "--recipient", "b", "--dedupe-key", "stable", "--body-file", body)) == 2, "oversized file is rejected before transport");
            fake.Response = new(true, ["{\"code\":\"route_denied\",\"message\":\"Route is denied\"}"]);
            Check(await Run(Args("info")) == 1 && stdout.ToString() == "" && stderr.ToString().Contains("route_denied"), "MCP tool error is nonzero JSON on stderr");
            fake.Response = new(false, [JsonSerializer.Serialize(new { body = secret, nested = new[] { secret } })]);
            Check(await Run(Args("info")) == 0 && !stdout.ToString().Contains("synthetic-only-quoted") && stdout.ToString().Contains("[REDACTED]"), "JSON-decoded echoed credential and nested strings are redacted");
            fake.ThrowTransport = true; var count = fake.Calls;
            Check(await Run(Args("info")) == 1 && stderr.ToString().Contains("transport_unconfirmed") && !stderr.ToString().Contains(secret)
                && fake.Calls == count + 1, "transport failure is uncertain, sanitized and never retried");
        }
        finally { Directory.Delete(directory, true); }
    }
    private sealed class LocalFake : IBrokerTools
    {
        private readonly FakeBroker _catalog = new();
        public int Calls { get; private set; }
        public string? LastTool { get; private set; }
        public JsonElement LastArguments { get; private set; }
        public BrokerResult Response { get; set; } = new(false, ["{\"ok\":true}"]);
        public bool ThrowTransport { get; set; }
        public async Task<IReadOnlyList<BrokerTool>> ListToolsAsync(CancellationToken cancellationToken = default)
        {
            var tools = (await _catalog.ListToolsAsync(cancellationToken)).ToList();
            var i = tools.FindIndex(t => t.Name == "switchboard_send");
            tools[i] = tools[i] with { InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { recipient = new { }, dedupe_key = new { }, body = new { }, ttl_seconds = new { }, expires_at = new { }, parent_message_id = new { } } }) };
            return tools;
        }
        public Task<BrokerResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken = default)
        {
            Calls++; LastTool = name; LastArguments = arguments;
            if (ThrowTransport) throw new HttpRequestException("synthetic-only-quoted-\"-slash-\\-credential");
            return Task.FromResult(Response);
        }
    }
}
