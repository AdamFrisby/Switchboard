using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Switchboard;

if (args.Length > 0 && args[0] == "admin") Environment.ExitCode = OperatorCli.Run(args[1..]);
else if (args.Length > 0 && args[0] is "help" or "--help") Console.WriteLine(OperatorCli.Help);
else await SwitchboardApp.Build(args.Length > 0 && args[0] == "serve" ? args[1..] : args).RunAsync();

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
            var store = new QueueStore(database);
            var policyFile = config["Switchboard:Policy"];
            if (!string.IsNullOrWhiteSpace(policyFile) && !store.RegistryConfigured())
            {
                var policy = JsonSerializer.Deserialize<OperatorPolicy>(File.ReadAllText(policyFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidOperationException("Invalid operator policy");
                store.Bootstrap(policy);
            }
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
                .WithHttpTransport(o => o.Stateless = true).WithTools<McpTools>().WithTools<ManagerTools>();
            if (config["Switchboard:ProjectGroups"] == "true")
            {
                store.InitializeProjectGroups();
                mcp.WithTools<ProjectGroupTools>();
            }
            var eventsEnabled = bool.TryParse(config["Switchboard:EventsEnabled"], out var enabled) && enabled;
            if (eventsEnabled)
            {
                if (config["Switchboard:LocalEventsDirectory"] is string directory)
                {
                    if (testTransport is not null || !string.IsNullOrEmpty(config["Switchboard:CallbackHosts"]))
                        throw new InvalidOperationException("Local delivery is exclusive");
                    var local = new LocalEventsTransport(directory);
                    builder.Services.AddSingleton(local.Protector);
                    builder.Services.AddSingleton<IWebhookTransport>(local);
                }
                else
                {
                    var keyText = config["Switchboard:SecretEncryptionKey"] ?? throw new InvalidOperationException("Events require an operator-provided encryption key");
                    builder.Services.AddSingleton(new SecretProtector(Convert.FromBase64String(keyText)));
                    var hosts = (config["Switchboard:CallbackHosts"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (hosts.Count == 0) throw new InvalidOperationException("Events require an operator callback host allowlist");
                    builder.Services.AddSingleton<IWebhookTransport>(testTransport ?? new SafeWebhookTransport(hosts));
                }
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
            var scratch = config["Switchboard:AttachmentDirectory"];
            if (scratch is not null)
            {
                builder.Services.AddSingleton(sp => new AttachmentStorage(scratch, store, sp.GetRequiredService<TimeProvider>()));
                builder.Services.AddHostedService(sp => sp.GetRequiredService<AttachmentStorage>());
                mcp.WithTools<AttachmentTools>();
            }
            var app = builder.Build();
            // Public correlation nonce, not a credential or durable database identity. Native cleanup
            // must not mistake a replacement process's denial for the authenticated instance it used.
            var instanceId = Guid.NewGuid().ToString("N");
            app.MapGet("/health", () => new { status = "ok", configured = store.RegistryConfigured(), eventsEnabled });
            app.Use(async (context, next) =>
            {
                if (!context.Request.Path.StartsWithSegments("/mcp")) { await next(); return; }
                context.Response.Headers["Switchboard-Instance"] = instanceId;
                context.Response.Headers["Switchboard-Session-Lifecycle"] = "close-v1";
                if (context.Request.Headers.ContainsKey("Origin")) { context.Response.StatusCode = 403; return; }
                var authorization = context.Request.Headers.Authorization.ToString();
                try
                {
                    if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) throw new SwitchboardException("unauthorized", "Bearer token required");
                    context.Items["switchboard.session"] = store.Authenticate(authorization[7..]);
                }
                catch (SwitchboardException)
                {
                    context.Response.StatusCode = 401; context.Response.Headers.WWWAuthenticate = "Bearer";
                    if (authorization.StartsWith("Bearer ", StringComparison.Ordinal) && store.RejectedCredentialState(authorization[7..]) is { } terminal)
                        context.Response.Headers["Switchboard-Credential-State"] = terminal;
                    return;
                }
                await next();
            });
            app.UseRateLimiter();
            if (scratch is not null)
            {
                var files = app.Services.GetRequiredService<AttachmentStorage>();
                app.MapPut("/mcp/files/{digest}", files.Upload).RequireRateLimiting("session");
                app.MapGet("/mcp/files/{id}", files.Download).RequireRateLimiting("session");
            }
            app.MapMcp("/mcp").RequireRateLimiting("session");
            return app;
        }
    }
}
