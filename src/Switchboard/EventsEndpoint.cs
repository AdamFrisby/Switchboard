using System.Text.Json;
using System.Collections.Concurrent;

namespace Switchboard;

public sealed class EventsEndpoint(QueueStore queue, IWebhookTransport transport, SecretProtector protector, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, long> _verified = new();
    private readonly SemaphoreSlim _verificationSlots = new(4);
    public const string EventName = "inbox.message_available";
    public const string ApprovalEventName = "approval.request_available";
    private static readonly object EmptySchema = new { type = "object", properties = new { session_id = new { type = "string", description = "Must equal the authenticated session ID" } }, required = new[] { "session_id" }, additionalProperties = false };
    private static object InboxDefinition => new { name = EventName, description = "An inbox message is available for the authenticated session. Read with switchboard_read_inbox; receipt does not mean processing.", delivery = new[] { "webhook" }, inputSchema = EmptySchema,
        payloadSchema = new { type = "object", properties = new { message_id = new { type = "string" }, session_id = new { type = "string" } }, required = new[] { "message_id", "session_id" }, additionalProperties = false } };
    private static object ApprovalDefinition => new { name = ApprovalEventName,
        description = "A pending connection request is available inside this authenticated manager's owner-issued scope. Inspect it with switchboard_approval_requests before deciding; this wake never grants permission. Subscription includes current eligible pending requests; no historical replay.",
        delivery = new[] { "webhook" },
        inputSchema = new { type = "object", properties = new { scope_id = new { type = "string", description = "Exact current owner-issued scope from switchboard_management_scopes" } }, required = new[] { "scope_id" }, additionalProperties = false },
        payloadSchema = new { type = "object", properties = new { request_id = new { type = "string" }, scope_id = new { type = "string" }, session_id = new { type = "string" } }, required = new[] { "request_id", "scope_id", "session_id" }, additionalProperties = false } };
    public static object Catalog => new { events = new[] { InboxDefinition } };
    private static string String(JsonElement e, string key) => e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new SwitchboardException("invalid_argument", $"Require {key}");
    private static void RequireKeys(JsonElement e, params string[] allowed)
    {
        if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Any(p => !allowed.Contains(p.Name))) throw new SwitchboardException("invalid_argument", "Unknown or invalid argument");
    }
    public async Task<object> Handle(string method, string session, JsonElement parameters, CancellationToken ct)
    {
        if (method == "events/list") return new { events = queue.ManagementScopes(session).Count > 0 ? new[] { InboxDefinition, ApprovalDefinition } : [InboxDefinition] };
        RequireKeys(parameters, "name", "arguments", "delivery", "cursor", "ttlMs", "_meta");
        var name = String(parameters, "name");
        if (name is not (EventName or ApprovalEventName)) throw new SwitchboardException("invalid_argument", "Unknown event");
        var arguments = parameters.GetProperty("arguments");
        string? scopeId = null;
        if (name == EventName)
        {
            RequireKeys(arguments, "session_id");
            if (String(arguments, "session_id") != session) throw new SwitchboardException("unauthorized", "Cannot subscribe for another session");
        }
        else { RequireKeys(arguments, "scope_id"); scopeId = String(arguments, "scope_id"); }
        var delivery = parameters.GetProperty("delivery"); RequireKeys(delivery, "mode", "url", "secret");
        if (String(delivery, "mode") != "webhook") throw new SwitchboardException("invalid_argument", "Only webhook delivery supported");
        var url = String(delivery, "url");
        if (transport is LocalEventsTransport local)
            local.Check(session, name, url);
        if (method == "events/unsubscribe") { queue.Unsubscribe(session, url, scopeId); return new { }; }
        if (method != "events/subscribe") throw new SwitchboardException("method_not_found", "Unknown event method");
        if (parameters.TryGetProperty("cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
            throw new SwitchboardException("invalid_argument", name == ApprovalEventName
                ? "Events do not support replay; inspect current work with switchboard_approval_requests"
                : "Events do not support replay; use the durable inbox");
        long ttlMs = 3600000;
        if (parameters.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
        { if (!ttl.TryGetInt64(out ttlMs) || ttlMs < 1000) throw new SwitchboardException("invalid_argument", "ttlMs must be at least 1000"); }
        // Check manager authority before contacting any callback, and again inside the final save.
        var ceiling = scopeId is null ? long.MaxValue : queue.ApprovalSubscriptionCeiling(session, scopeId);
        if (transport is LocalEventsTransport)
        {
            var deadline = queue.DescribeSession(session).Session.ExpiresAt;
            // A client can unsubscribe, never re-enable a retired operator subscription
            // or replace it with a shorter one. Existing signed outbox state survives restart.
            if (deadline == QueueStore.OperatorPersistent)
                throw new SwitchboardException("callback_denied", "Local persistent subscriptions are operator managed");
            ceiling = Math.Min(ceiling, deadline);
        }
        var secret = String(delivery, "secret"); SafeWebhookTransport.DecodeSecret(secret);
        var id = scopeId is null ? QueueStore.SubscriptionId(session, url) : QueueStore.ApprovalSubscriptionId(session, url, scopeId);
        var cacheKey = id + ":" + QueueStore.HashToken(secret);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (!_verified.TryGetValue(cacheKey, out var validUntil) || validUntil <= now)
        {
            if (!await _verificationSlots.WaitAsync(0, ct)) throw new SwitchboardException("backpressure", "Callback verification capacity reached; retry later");
            try
            {
                foreach (var pair in _verified.Where(p => p.Value <= now)) _verified.TryRemove(pair.Key, out _);
                if (_verified.Count >= 256) throw new SwitchboardException("backpressure", "Callback verification cache capacity reached; retry later");
                await transport.VerifyAsync(id, url, secret, ct);
                _verified[cacheKey] = clock.GetUtcNow().ToUnixTimeSeconds() + 300;
            }
            finally { _verificationSlots.Release(); }
        }
        var expires = Math.Min(ceiling, clock.GetUtcNow().ToUnixTimeSeconds() + Math.Min(86400, ttlMs / 1000));
        queue.SaveVerifiedSubscription(session, url, secret, expires, protector, scopeId);
        return new { id, refreshBefore = DateTimeOffset.FromUnixTimeSeconds(expires).ToString("O"), cursor = (string?)null, truncated = false };
    }
}
public sealed class EventWorker(QueueStore queue, IWebhookTransport transport, SecretProtector protector, ILogger<EventWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delivery = queue.ClaimEvent(protector, out var moreDueWork);
                if (delivery is null)
                {
                    if (moreDueWork) await Task.Yield(); // Bound each transaction without mistaking backlog cleanup for idle time.
                    else await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }
                if (!queue.RevalidateEvent(delivery)) continue;
                var outcome = await transport.SendAsync(delivery, stoppingToken);
                queue.CompleteEvent(delivery, outcome);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError("Event dispatch failed: {ErrorType}; leased work remains recoverable", e.GetType().Name); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
    }
}
