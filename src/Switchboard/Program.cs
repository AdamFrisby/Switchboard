using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Switchboard;

if (args.Length > 0 && args[0] == "admin")
{
    if (args.Length < 4) throw new ArgumentException("admin DATABASE revoke SESSION | route SENDER RECIPIENT allow|deny | handover OLD NEW");
    var store = new QueueStore(args[1]);
    switch (args[2])
    {
        case "revoke" when args.Length == 4: store.Revoke(args[3]); break;
        case "route" when args.Length == 6 && args[5] is "allow" or "deny": store.SetRoute(args[3], args[4], args[5] == "allow"); break;
        case "handover" when args.Length == 5: Console.WriteLine($"Moved {store.Handover(args[3], args[4])} messages; successor routes require explicit grants"); break;
        default: throw new ArgumentException("Unknown admin command");
    }
}
else await SwitchboardApp.Build(args).RunAsync();

namespace Switchboard
{
    public sealed record OperatorPolicy(SessionBinding[] Sessions, RouteBinding[] Routes, string[]? Revoke);
    public sealed record RouteBinding(string Sender, string Recipient);
    public static class SwitchboardApp
    {
        public static WebApplication Build(string[] args, Dictionary<string, string?>? settings = null, IWebhookTransport? testTransport = null)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Configuration["AllowedHosts"] = builder.Configuration["Switchboard:AllowedHosts"] ?? "localhost;127.0.0.1;[::1]";
            if (settings is not null) builder.Configuration.AddInMemoryCollection(settings);
            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 65536);
            var config = builder.Configuration;
            var database = config["Switchboard:Database"] ?? "switchboard.db";
            var policyFile = config["Switchboard:Policy"] ?? throw new InvalidOperationException("Set Switchboard__Policy to an operator-owned policy file. No default credentials exist.");
            var policy = JsonSerializer.Deserialize<OperatorPolicy>(File.ReadAllText(policyFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("Invalid operator policy");
            var store = new QueueStore(database);
            foreach (var session in policy.Sessions) store.RegisterSession(session);
            foreach (var route in policy.Routes) store.SetRoute(route.Sender, route.Recipient, true);
            foreach (var revoked in policy.Revoke ?? []) store.Revoke(revoked);
            builder.Services.AddSingleton(store); builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = 429;
                options.AddPolicy("session", context => RateLimitPartition.GetFixedWindowLimiter(
                    (string)context.Items["switchboard.session"]!, _ => new FixedWindowRateLimiterOptions
                    { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
            });
            var mcp = builder.Services.AddMcpServer(o => { o.ServerInfo = new() { Name = "Switchboard", Version = "0.1.0" }; })
                .WithHttpTransport(o => o.Stateless = true).WithTools<McpTools>();
            var eventsEnabled = bool.TryParse(config["Switchboard:EventsEnabled"], out var enabled) && enabled;
            if (eventsEnabled)
            {
                var keyText = config["Switchboard:SecretEncryptionKey"] ?? throw new InvalidOperationException("Events require an operator-provided encryption key");
                builder.Services.AddSingleton(new SecretProtector(Convert.FromBase64String(keyText)));
                var hosts = (config["Switchboard:CallbackHosts"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (hosts.Count == 0) throw new InvalidOperationException("Events require an operator callback host allowlist");
                builder.Services.AddSingleton<IWebhookTransport>(testTransport ?? new SafeWebhookTransport(hosts));
                builder.Services.AddSingleton<EventsEndpoint>();
                // Preserve SDK discovery validation/metadata; add only the draft capability to its successful result.
                mcp.WithMessageFilters(filters => filters.AddOutgoingFilter(next => async (context, ct) =>
                {
                    if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result } &&
                        result["supportedVersions"] is JsonArray && result["capabilities"] is JsonObject capabilities)
                        capabilities["events"] = new JsonObject();
                    await next(context, ct);
                }));
                #pragma warning disable MCPEXP002 // Narrowly reviewed SDK extension point for draft MCP Events.
                builder.Services.AddOptions<McpServerOptions>().Configure<IHttpContextAccessor, EventsEndpoint>((options, http, events) =>
                {
                    options.RequestHandlers = [.. new[] { "events/list", "events/subscribe", "events/unsubscribe" }.Select(method => new McpServerRequestHandler
                    {
                        Method = method,
                        RoutingNameParameter = method is "events/subscribe" or "events/unsubscribe" ? "name" : null,
                        Handler = async (request, ct) =>
                        {
                            try
                            {
                                var session = http.HttpContext?.Items["switchboard.session"] as string ?? throw new SwitchboardException("unauthorized", "No authenticated session");
                                var result = await events.Handle(method, session, JsonSerializer.SerializeToElement(request.Params), ct);
                                var node = JsonSerializer.SerializeToNode(result)!;
                                node["_meta"] = JsonSerializer.SerializeToNode(new Dictionary<string, object> { [MetaKeys.ServerInfo] = new { name = "Switchboard", version = "0.1.0" } });
                                return node;
                            }
                            catch (SwitchboardException e)
                            {
                                var code = e.Code is "challenge_failed" or "timeout" or "callback_denied" ? -32015 : -32602;
                                var error = new McpProtocolException(e.Message, (McpErrorCode)code); error.Data["reason"] = e.Code; throw error;
                            }
                            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
                            { throw new McpProtocolException("Invalid event parameters", McpErrorCode.InvalidParams); }
                        }
                    })];
                });
                #pragma warning restore MCPEXP002
                if (config["Switchboard:WorkerEnabled"] != "false") builder.Services.AddHostedService<EventWorker>();
            }
            var app = builder.Build();
            app.MapGet("/health", () => new { status = "ok", eventsEnabled });
            app.Use(async (context, next) =>
            {
                if (!context.Request.Path.StartsWithSegments("/mcp")) { await next(); return; }
                if (context.Request.Headers.ContainsKey("Origin")) { context.Response.StatusCode = 403; return; }
                var authorization = context.Request.Headers.Authorization.ToString();
                try
                {
                    if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) throw new SwitchboardException("unauthorized", "Bearer token required");
                    context.Items["switchboard.session"] = store.Authenticate(authorization[7..]);
                }
                catch (SwitchboardException) { context.Response.StatusCode = 401; context.Response.Headers.WWWAuthenticate = "Bearer"; return; }
                await next();
            });
            app.UseRateLimiter();
            app.MapMcp("/mcp").RequireRateLimiting("session");
            return app;
        }
    }
}
