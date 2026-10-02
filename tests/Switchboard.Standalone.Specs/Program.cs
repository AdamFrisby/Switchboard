using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Switchboard;
using Switchboard.Standalone;

var passed = 0;
if (args is ["--runner-growth-sizing"]) { await RunnerGrowthSizing.RunAsync(); return; }
void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL: " + label); Console.WriteLine("PASS " + label); passed++; }
if (args is ["--runner-publication-check"])
{
    await RunnerPublicationCases.RunAsync(Check); Console.WriteLine($"{passed} runner publication checks passed"); return;
}
async Task Denied(Func<Task> action, string code, string label)
{
    try { await action(); }
    catch (BridgeException e) when (e.Code == code) { Check(true, label); return; }
    throw new Exception("Expected " + code + ": " + label);
}
var workspace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "switchboard-synthetic-workspace"));
JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
JsonElement Start(string thread, long id = 1, string? root = null, string? fork = null) => Json(new
{ id, result = new { thread = new { id = thread, sessionId = root ?? thread, forkedFromId = fork }, cwd = workspace } });
JsonElement Call(string thread = "thread-a", string tool = "switchboard_send", object? arguments = null, string call = "call-1", string turn = "turn-1", object? id = null) => Json(new
{
    id = id ?? 10, method = "item/tool/call", @params = new
    {
        threadId = thread, turnId = turn, callId = call, tool,
        arguments = arguments ?? new { recipient = "b", dedupe_key = "stable-key", body = "synthetic hello" }
    }
});
bool Succeeded(JsonElement reply) => reply.TryGetProperty("result", out var result) && result.GetProperty("success").GetBoolean();
string Text(JsonElement reply) => reply.GetProperty("result").GetProperty("contentItems")[0].GetProperty("text").GetString()!;
string FailureCode(JsonElement reply) => JsonDocument.Parse(Text(reply)).RootElement.GetProperty("code").GetString()!;
var launch = new TrustedLaunch("synthetic-project", workspace);
using (var handler = BrokerToolClient.CreateTransportHandler())
    Check(!handler.UseProxy && !handler.AllowAutoRedirect && !handler.UseCookies, "credentialed broker transport disables proxies, redirects and cookies explicitly");
foreach (var allowed in new[] { "http://127.0.0.1:5080/mcp", "http://[::1]:5080/mcp", "https://broker.example/mcp" })
    BrokerToolClient.ValidateEndpoint(new Uri(allowed));
Check(true, "literal IPv4/IPv6 loopback HTTP and HTTPS endpoints are accepted");
foreach (var denied in new[] { "http://localhost:5080/mcp", "http://127.0.0.1.example/mcp", "http://192.0.2.1/mcp" })
{
    var rejected = false;
    try { BrokerToolClient.ValidateEndpoint(new Uri(denied)); }
    catch (ArgumentException) { rejected = true; }
    Check(rejected, "plain HTTP requires a literal loopback address: " + new Uri(denied).Host);
}
Check(new TrustedLaunch("synthetic-project", workspace + Path.DirectorySeparatorChar).Workspace == launch.Workspace &&
    launch.MatchesReportedWorkspace(workspace + Path.DirectorySeparatorChar), "equivalent trailing directory separators normalize without changing the trusted workspace");
Check(launch.MatchesReportedWorkspace(workspace.ToUpperInvariant()) == OperatingSystem.IsWindows(), "workspace case comparison follows the native platform, case-insensitive only on Windows");
Check(!launch.MatchesReportedWorkspace(Path.Combine(workspace, "different")) && !launch.MatchesReportedWorkspace("relative/path"), "different and relative reported workspaces remain denied");
var fake = new FakeBroker();
var catalog = await ToolCatalog.DiscoverAsync(fake);
Check(catalog.Names.Count == 5 && !catalog.Names.Contains("switchboard_admin_register"), "catalog permits optional own-session discovery but never operator tools");
var four = new FakeBroker(includeInfo: false);
Check((await ToolCatalog.DiscoverAsync(four)).Names.Count == 4, "catalog also supports the existing four messaging tools");
Check(catalog.DynamicTools().EnumerateArray().All(tool => tool.GetProperty("type").GetString() == "function" && tool.TryGetProperty("inputSchema", out _)), "canonical experimental DynamicToolSpec function shape");
var bridge = new ExactThreadBridge(launch, fake, catalog);
Check(bridge.InitializeRequest(0).GetProperty("params").GetProperty("capabilities").GetProperty("experimentalApi").GetBoolean(), "app-server initialization opts into experimental API explicitly");
var startSketch = bridge.ThreadStartRequest(1);
Check(startSketch.GetProperty("params").GetProperty("cwd").GetString() == launch.Workspace && !startSketch.GetRawText().Contains("credential", StringComparison.OrdinalIgnoreCase), "start sketch uses trusted launch workspace and has no credential");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call())) == "unbound_runtime", "callbacks before host binding fail closed");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Start("thread-a", id: 2)), "invalid_binding", "uncorrelated thread response cannot bind");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Start("fork-a", fork: "thread-a")), "invalid_binding", "a fork cannot borrow fresh-start registration");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { sessionId = "tree-root" } } })), "invalid_protocol", "session-tree root without exact host thread ID cannot bind");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { id = "thread-a" }, cwd = "/another/workspace" } })), "invalid_binding", "host workspace mismatch cannot replace trusted launch binding");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { id = "thread-a" } } })), "invalid_binding", "missing host cwd prevents activation");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { id = "thread-a" }, cwd = (string?)null } })), "invalid_binding", "null host cwd prevents activation");
await Denied(() => bridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { id = "thread-a" }, cwd = 123 } })), "invalid_binding", "non-string host cwd prevents activation");
Check(bridge.ThreadId is null, "invalid workspace evidence leaves dispatcher unbound");
var separatorBridge = new ExactThreadBridge(launch, fake, catalog);
await separatorBridge.BindThreadStartResponseAsync(1, Json(new { id = 1, result = new { thread = new { id = "separator-thread" }, cwd = workspace + Path.DirectorySeparatorChar } }));
Check(separatorBridge.ThreadId == "separator-thread" && separatorBridge.Launch.Workspace == workspace, "binding accepts an equivalent host path without adopting it as new provenance");
await separatorBridge.CloseAsync();
await bridge.BindThreadStartResponseAsync(1, Start("thread-a", root: "shared-tree"));
await Denied(() => bridge.BindThreadStartResponseAsync(1, Start("replacement")), "binding_closed", "runtime binding cannot silently switch to replacement thread");
var success = await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(id: "host-request"));
Check(Succeeded(success) && success.GetProperty("id").GetString() == "host-request" && success.GetProperty("result").GetProperty("contentItems")[0].GetProperty("type").GetString() == "inputText", "valid callback returns official response contentItems and echoes request ID");
var count = fake.Calls;
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call())) == "duplicate_callback", "duplicate callback fails closed without replaying previously authorized data");
Check(fake.Calls == count, "duplicate callback never re-leases an inbox or repeats a broker request");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(arguments: new { recipient = "b", dedupe_key = "different", body = "changed" }))) == "call_conflict", "changed payload under a callback ID is denied");
Check(FailureCode(await bridge.DispatchAsync(Guid.NewGuid(), Call(call: "old-generation"))) == "unbound_runtime", "stale or foreign runtime generation denied");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(thread: "shared-tree", call: "root"))) == "thread_denied", "shared thread.sessionId does not authenticate a callback");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(thread: "fork-a", call: "fork"))) == "thread_denied", "forked thread cannot borrow parent identity");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(thread: "unknown", call: "unknown"))) == "thread_denied", "unknown thread denied before broker dispatch");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(tool: "switchboard_admin_register", call: "admin"))) == "tool_denied", "operator tool denied even if advertised by broker");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(arguments: new { recipient = "b", dedupe_key = "x", body = "x", sender = "spoof" }, call: "spoof"))) == "invalid_arguments", "model-supplied sender cannot change authenticated identity");
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(arguments: new { recipient = "b", dedupe_key = "x", body = "x", expires_at = 2000000000L }, call: "unsupported-deadline"))) == "invalid_arguments", "absolute deadline cannot silently downgrade through a legacy broker schema");
var namespaced = JsonNode.Parse(Call(call: "namespaced").GetRawText())!;
namespaced["params"]!["namespace"] = "other";
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, JsonSerializer.SerializeToElement(namespaced))) == "tool_denied", "unexpected dynamic-tool namespace denied");
using (var duplicateProperties = JsonDocument.Parse("""{"id":10,"method":"item/tool/call","params":{"threadId":"fork-a","threadId":"thread-a"}}"""))
    Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, duplicateProperties.RootElement)) == "invalid_protocol", "duplicate attribution fields fail closed");
Check(fake.Calls == count, "all unauthorized callbacks made zero broker requests");
var approval = await bridge.DispatchAsync(bridge.RuntimeGeneration, Json(new { id = 99, method = "item/commandExecution/requestApproval", @params = new { threadId = "thread-a" } }));
Check(approval.GetProperty("error").GetProperty("code").GetInt32() == -32601 && !approval.GetRawText().Contains("accept", StringComparison.Ordinal), "approval requests are unsupported, never silently approved");
fake.Fail = true;
var failed = await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(call: "ambiguous"));
Check(!Succeeded(failed) && !failed.GetRawText().Contains(FakeBroker.Secret, StringComparison.Ordinal), "ambiguous broker failure does not leak exception details or claim success");
var afterFailure = fake.Calls;
await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(call: "ambiguous"));
Check(fake.Calls == afterFailure, "ambiguous callback is not automatically retried");
fake.Fail = false;
await bridge.CloseAsync();
Check(FailureCode(await bridge.DispatchAsync(bridge.RuntimeGeneration, Call(call: "after-close"))) == "unbound_runtime", "closed runtime cannot dispatch");
var replacement = new ExactThreadBridge(launch, fake, catalog);
await replacement.BindThreadStartResponseAsync(1, Start("thread-a"));
Check(replacement.RuntimeGeneration != bridge.RuntimeGeneration && FailureCode(await replacement.DispatchAsync(bridge.RuntimeGeneration, Call())) == "unbound_runtime", "same thread ID on replacement runtime does not inherit old generation");
var missing = new FakeBroker(omitRequired: true);
await Denied(async () => { await ToolCatalog.DiscoverAsync(missing); }, "invalid_catalog", "missing required broker tool fails setup");
var badSchema = new FakeBroker(badSchema: true);
await Denied(async () => { await ToolCatalog.DiscoverAsync(badSchema); }, "invalid_catalog", "catalog cannot introduce model-callable sender argument");

// The remainder uses only an ephemeral loopback broker and synthetic credentials. No real Codex process exists.
var root = Path.Combine(Environment.CurrentDirectory, "artifacts", "standalone-specs-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
await using var app = SwitchboardApp.Build([], new()
{
    ["Switchboard:Database"] = Path.Combine(root, "synthetic.db"),
    ["Switchboard:EventsEnabled"] = "false", ["Logging:LogLevel:Default"] = "Warning"
});
var observed = new ConcurrentBag<(string Method, string? Name, bool Valid)>();
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/mcp")
    {
        context.Request.EnableBuffering();
        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        context.Request.Body.Position = 0;
        var rpc = body.RootElement;
        var p = rpc.GetProperty("params");
        var method = rpc.GetProperty("method").GetString()!;
        var name = p.TryGetProperty("name", out var n) ? n.GetString() : null;
        var valid = context.Request.Headers["MCP-Protocol-Version"] == BrokerToolClient.ProtocolVersion &&
            context.Request.Headers["Mcp-Method"] == method &&
            (name is null || context.Request.Headers["Mcp-Name"] == name) &&
            p.GetProperty("_meta").GetProperty(MetaKeys.ProtocolVersion).GetString() == BrokerToolClient.ProtocolVersion &&
            p.GetProperty("_meta").TryGetProperty(MetaKeys.ClientInfo, out _) && p.GetProperty("_meta").TryGetProperty(MetaKeys.ClientCapabilities, out _);
        observed.Add((method, name, valid));
    }
    await next();
});
var redirectTargetHits = 0;
app.MapPost("/redirect", () => Results.Redirect("/capture"));
app.MapPost("/capture", () => { Interlocked.Increment(ref redirectTargetHits); return Results.Json(new { }); });
app.MapPost("/bad-correlation", () => Results.Json(new { jsonrpc = "2.0", id = -1, result = new { tools = Array.Empty<object>() } }));
app.Urls.Add("http://127.0.0.1:0");
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
var endpoint = new Uri(address + "/mcp");
var queue = app.Services.GetRequiredService<QueueStore>();
string Token(string id) => "synthetic-standalone-only-" + id + new string('x', 32);
foreach (var id in new[] { "a", "b", "c" })
    queue.RegisterSession(new(id, "synthetic-codex", launch.Project, launch.Workspace, QueueStore.HashToken(Token(id)), DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));
using var clientA = new BrokerToolClient(endpoint, Token("a"));
using var clientB = new BrokerToolClient(endpoint, Token("b"));
var liveCatalog = await ToolCatalog.DiscoverAsync(clientA);
var a = new ExactThreadBridge(launch, clientA, liveCatalog);
var b = new ExactThreadBridge(launch, clientB, await ToolCatalog.DiscoverAsync(clientB));
await a.BindThreadStartResponseAsync(1, Start("host-a", root: "common-session-tree"));
await b.BindThreadStartResponseAsync(1, Start("host-b", root: "common-session-tree"));
var deniedSend = await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", call: "no-route"));
Check(!Succeeded(deniedSend) && FailureCode(deniedSend) == "route_denied", "loopback broker enforces default-deny routes through bridge");
queue.SetRoute("a", "b", true);
var sent = await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", call: "send"));
using var sentPayload = JsonDocument.Parse(Text(sent));
var messageId = sentPayload.RootElement.GetProperty("messageId").GetString()!;
Check(Succeeded(sent), "exact sender bridge sends through actual MCP2 broker");
var duplicate = await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", call: "send-retry"));
using var duplicatePayload = JsonDocument.Parse(Text(duplicate));
Check(duplicatePayload.RootElement.GetProperty("duplicate").GetBoolean() && duplicatePayload.RootElement.GetProperty("messageId").GetString() == messageId, "new callback with stable dedupe key preserves broker message identity");
var crossCallback = await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-b", call: "borrow-a"));
Check(FailureCode(crossCallback) == "thread_denied", "two concurrent exact threads sharing session tree cannot borrow sender credentials");
var bDenied = await b.DispatchAsync(b.RuntimeGeneration, Call(thread: "host-b", arguments: new { recipient = "a", dedupe_key = "not-granted", body = "synthetic" }, call: "reverse"));
Check(!Succeeded(bDenied) && FailureCode(bDenied) == "route_denied", "reverse route is not inferred from shared project or successful send");
var inbox = await b.DispatchAsync(b.RuntimeGeneration, Call(thread: "host-b", tool: "switchboard_read_inbox", arguments: new { limit = 1 }, call: "read"));
using var inboxPayload = JsonDocument.Parse(Text(inbox));
var message = inboxPayload.RootElement[0];
Check(message.GetProperty("sender").GetString() == "a" && message.GetProperty("body").GetString() == "synthetic hello", "recipient reads actual leased inbox under its own credential");
var ack = await b.DispatchAsync(b.RuntimeGeneration, Call(thread: "host-b", tool: "switchboard_ack", arguments: new { message_id = messageId, lease_receipt = message.GetProperty("leaseReceipt").GetString() }, call: "ack"));
Check(Succeeded(ack), "recipient explicitly acknowledges current lease");
var status = await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", tool: "switchboard_message_status", arguments: new { message_id = messageId }, call: "status"));
using var statusPayload = JsonDocument.Parse(Text(status));
Check(statusPayload.RootElement.GetProperty("processed").GetBoolean(), "sender sees processed status through actual MCP2");
queue.SetRoute("a", "b", false);
Check(FailureCode(await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", call: "route-revoked", arguments: new { recipient = "b", dedupe_key = "after-route-revoke", body = "synthetic" }))) == "route_denied", "route revocation is checked on subsequent broker operation");
queue.Revoke("a");
Check(!Succeeded(await a.DispatchAsync(a.RuntimeGeneration, Call(thread: "host-a", call: "credential-revoked"))), "broker credential revocation is enforced after binding");
Check(observed.Count >= 10 && observed.All(x => x.Valid) && observed.Any(x => x.Name == "switchboard_ack"), "every loopback request has official MCP2 metadata and matching method/name headers");
using (var redirectClient = new BrokerToolClient(new Uri(address + "/redirect"), Token("c")))
    await Denied(async () => { await redirectClient.ListToolsAsync(); }, "broker_http_error", "credentialed MCP redirect fails closed");
Check(redirectTargetHits == 0, "no redirected request can receive broker bearer");
using (var badCorrelation = new BrokerToolClient(new Uri(address + "/bad-correlation"), Token("c")))
    await Denied(async () => { await badCorrelation.ListToolsAsync(); }, "invalid_result", "MCP response ID mismatch is rejected");
var owned = StandaloneSession.Register(queue, launch, TimeSpan.FromMinutes(5));
var ownedId = owned.SessionId;
Check(queue.ListRoutes().All(route => route.Sender != ownedId && route.Recipient != ownedId), "operator-only registration starts with no grants");
var ownedBridge = await owned.ConnectAsync(endpoint);
await ownedBridge.BindThreadStartResponseAsync(1, Start("owned-thread"));
Check(queue.ListSessions().Single(session => session.Id == ownedId).Project == launch.Project && !owned.ToString().Contains("Bearer", StringComparison.Ordinal), "operator helper registers immutable trusted provenance without printing credential");
await owned.DisposeAsync();
Check(queue.ListSessions().Single(session => session.Id == ownedId).Status == "revoked" && FailureCode(await ownedBridge.DispatchAsync(ownedBridge.RuntimeGeneration, Call(thread: "owned-thread"))) == "unbound_runtime", "runtime cleanup revokes owned session and closes dispatcher");
var failedStartup = StandaloneSession.Register(queue, launch, TimeSpan.FromMinutes(5));
await Denied(async () => { await failedStartup.ConnectAsync(new Uri(address + "/redirect")); }, "broker_http_error", "failed catalog startup reports failure");
Check(queue.ListSessions().Single(session => session.Id == failedStartup.SessionId).Status == "revoked", "startup failure revokes newly registered session");
await failedStartup.DisposeAsync();
// A reversible synthetic SQLite fault exercises failure after local shutdown, without a runtime-configurable test seam.
var retryCleanup = StandaloneSession.Register(queue, launch, TimeSpan.FromMinutes(5));
var retryStartupCleanup = StandaloneSession.Register(queue, launch, TimeSpan.FromMinutes(5));
var retryBridge = await retryCleanup.ConnectAsync(endpoint);
await retryBridge.BindThreadStartResponseAsync(1, Start("retry-cleanup-thread"));
using (var faultDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "synthetic.db") }.ToString()))
{
    faultDb.Open();
    using var command = faultDb.CreateCommand();
    command.CommandText = "CREATE TRIGGER synthetic_revoke_failure BEFORE UPDATE OF revoked ON sessions BEGIN SELECT RAISE(ABORT, 'synthetic retryable database failure'); END";
    command.ExecuteNonQuery();
    try
    {
        await Denied(() => retryCleanup.DisposeAsync().AsTask(), "revocation_unconfirmed", "database revocation failure is exposed distinctly");
        await Denied(async () => { await retryStartupCleanup.ConnectAsync(new Uri(address + "/redirect")); }, "revocation_unconfirmed", "startup cleanup exposes an unconfirmed revocation distinctly");
        Check(retryStartupCleanup.IsLocallyClosed && !retryStartupCleanup.RevocationConfirmed, "failed startup closes local transport even when revocation fails");
        Check(retryCleanup.IsLocallyClosed && !retryCleanup.RevocationConfirmed && queue.ListSessions().Single(session => session.Id == retryCleanup.SessionId).Status == "active", "local closure is separate from unconfirmed registry revocation");
        Check(FailureCode(await retryBridge.DispatchAsync(retryBridge.RuntimeGeneration, Call(thread: "retry-cleanup-thread"))) == "unbound_runtime", "failed database revocation still closes local callback dispatch");
    }
    finally { command.CommandText = "DROP TRIGGER synthetic_revoke_failure"; command.ExecuteNonQuery(); }
}
await retryStartupCleanup.DisposeAsync();
Check(retryStartupCleanup.RevocationConfirmed && queue.ListSessions().Single(session => session.Id == retryStartupCleanup.SessionId).Status == "revoked", "failed startup revocation is retryable after database recovery");
await retryCleanup.DisposeAsync();
Check(retryCleanup.IsLocallyClosed && retryCleanup.RevocationConfirmed && queue.ListSessions().Single(session => session.Id == retryCleanup.SessionId).Status == "revoked", "disposal retries revocation after the recoverable database fault clears");
await retryCleanup.DisposeAsync();
Check(retryCleanup.RevocationConfirmed, "confirmed revocation disposal is idempotent");
await a.CloseAsync(); await b.CloseAsync(); await replacement.CloseAsync();
await app.StopAsync();
await NativeCopilotCases.RunAsync(Check);
await LocalMcpCases.RunAsync(Check);
await RunnerCases.RunAsync(Check);
await RunnerPublicationCases.RunAsync(Check);
var nativeArgs = new[] { "--database", "/synthetic/db", "--copilot", "/synthetic/copilot", "--session", Guid.NewGuid().ToString("D"),
    "--project", "synthetic", "--workspace", "/synthetic/workspace", "--broker", "http://127.0.0.1:1/mcp",
    "--token-env", "APPROVED_SESSION_CREDENTIAL", "--prompt", "synthetic" };
Check(NativeCopilotCommand.Parse(nativeArgs)["token-env"] == "APPROVED_SESSION_CREDENTIAL", "native CLI accepts an environment variable name without credential argv");
Check(!NativeCopilotCommand.Parse(nativeArgs).ContainsKey("management-tools") &&
    NativeCopilotCommand.Parse([.. nativeArgs, "--management-tools", "true"])["management-tools"] == "true" &&
    NativeCopilotCommand.Parse([.. nativeArgs, "--management-tools", "false"])["management-tools"] == "false",
    "native CLI manager exposure is an explicit boolean opt-in and defaults off");
Check(!NativeCopilotCommand.Parse(nativeArgs).ContainsKey("approval-request") &&
    NativeCopilotCommand.Parse([.. nativeArgs, "--approval-request", "saved-request", "--approval-fingerprint", new string('A', 64)])["approval-request"] == "saved-request",
    "native CLI approval admission requires an explicit saved request and fingerprint");
await Denied(() => { NativeCopilotCommand.ValidateProviderVariableNames(["COPILOT_PROVIDER_API_KEY", "COPILOT_PROVIDER_API_KEY_COMMAND"]); return Task.CompletedTask; },
    "unsupported_provider_configuration", "native CLI rejects unsupported provider identity overrides instead of silently falling back to a static key");
foreach (var suffix in new[] { new[] { "--resume", "previous" }, new[] { "--session", "replacement" }, new[] { "--timeout-seconds", "3601" }, new[] { "--management-tools", "any-scope" },
    new[] { "--approval-request", "saved-request" }, new[] { "--approval-fingerprint", new string('A', 64) } })
{
    var denied = false;
    try { NativeCopilotCommand.Parse([.. nativeArgs, .. suffix]); } catch (ArgumentException) { denied = true; }
    Check(denied, "native CLI refuses unsupported, repeated or unbounded argument: " + suffix[0]);
}
Console.WriteLine($"{passed} standalone assertions passed. Fake host and synthetic loopback only; no real Codex, model quota, production grants, or external callbacks.");

sealed class FakeBroker(bool includeInfo = true, bool omitRequired = false, bool badSchema = false) : IBrokerTools
{
    public const string Secret = "DO-NOT-LEAK-SYNTHETIC-CREDENTIAL";
    public int Calls { get; private set; }
    public bool Fail { get; set; }
    public Task<IReadOnlyList<BrokerTool>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var schemas = new Dictionary<string, string[]>
        {
            ["switchboard_send"] = ["recipient", "dedupe_key", "body", "parent_message_id", "ttl_seconds"],
            ["switchboard_read_inbox"] = ["limit"], ["switchboard_ack"] = ["message_id", "lease_receipt"],
            ["switchboard_message_status"] = ["message_id"], ["switchboard_admin_register"] = ["credential"]
        };
        if (includeInfo) schemas["switchboard_session_info"] = [];
        if (omitRequired) schemas.Remove("switchboard_ack");
        if (badSchema) schemas["switchboard_send"] = ["sender"];
        return Task.FromResult<IReadOnlyList<BrokerTool>>(schemas.Select(pair => new BrokerTool(pair.Key, "Synthetic " + pair.Key,
            JsonSerializer.SerializeToElement(new { type = "object", properties = pair.Value.ToDictionary(field => field, _ => new { type = "string" }) }))).ToArray());
    }
    public Task<BrokerResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        Calls++;
        if (Fail) throw new HttpRequestException(Secret);
        return Task.FromResult(new BrokerResult(false, ["{\"synthetic\":true}"]));
    }
}
