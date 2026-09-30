using System.Text.Json;
using System.Collections.Concurrent;

namespace Switchboard;

public sealed class EventsEndpoint(QueueStore queue, IWebhookTransport transport, SecretProtector protector, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, long> _verified = new();
    private readonly SemaphoreSlim _verificationSlots = new(4);
    public const string EventName = "inbox.message_available";
    private static readonly object EmptySchema = new { type = "object", properties = new { session_id = new { type = "string", description = "Must equal the authenticated session ID" } }, required = new[] { "session_id" }, additionalProperties = false };
    public static object Catalog => new { events = new[] { new { name = EventName, description = "An inbox message is available for the authenticated session. Read with switchboard_read_inbox; receipt does not mean processing.", delivery = new[] { "webhook" }, inputSchema = EmptySchema,
        payloadSchema = new { type = "object", properties = new { message_id = new { type = "string" }, session_id = new { type = "string" } }, required = new[] { "message_id", "session_id" }, additionalProperties = false } } } };
    private static string String(JsonElement e, string key) => e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new SwitchboardException("invalid_argument", $"Require {key}");
    private static void RequireKeys(JsonElement e, params string[] allowed)
    {
        if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Any(p => !allowed.Contains(p.Name))) throw new SwitchboardException("invalid_argument", "Unknown or invalid argument");
    }
    public async Task<object> Handle(string method, string session, JsonElement parameters, CancellationToken ct)
    {
        if (method == "events/list") return Catalog;
        RequireKeys(parameters, "name", "arguments", "delivery", "cursor", "ttlMs", "_meta");
        if (String(parameters, "name") != EventName) throw new SwitchboardException("invalid_argument", "Unknown event");
        var arguments = parameters.GetProperty("arguments"); RequireKeys(arguments, "session_id");
        if (String(arguments, "session_id") != session) throw new SwitchboardException("unauthorized", "Cannot subscribe for another session");
        var delivery = parameters.GetProperty("delivery"); RequireKeys(delivery, "mode", "url", "secret");
        if (String(delivery, "mode") != "webhook") throw new SwitchboardException("invalid_argument", "Only webhook delivery supported");
        var url = String(delivery, "url");
        if (method == "events/unsubscribe") { queue.Unsubscribe(session, url); return new { }; }
        if (method != "events/subscribe") throw new SwitchboardException("method_not_found", "Unknown event method");
        if (parameters.TryGetProperty("cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
            throw new SwitchboardException("invalid_argument", "Events do not support replay; use the durable inbox");
        long ttlMs = 3600000;
        if (parameters.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
        { if (!ttl.TryGetInt64(out ttlMs) || ttlMs < 1000) throw new SwitchboardException("invalid_argument", "ttlMs must be at least 1000"); }
        var secret = String(delivery, "secret"); SafeWebhookTransport.DecodeSecret(secret);
        var id = QueueStore.SubscriptionId(session, url);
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
        var expires = clock.GetUtcNow().ToUnixTimeSeconds() + Math.Min(86400, ttlMs / 1000);
        queue.SaveVerifiedSubscription(session, url, secret, expires, protector);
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
                var delivery = queue.ClaimEvent(protector);
                if (delivery is null) { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); continue; }
                var outcome = await transport.SendAsync(delivery, stoppingToken);
                queue.CompleteEvent(delivery, outcome);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError("Event dispatch failed: {ErrorType}; leased work remains recoverable", e.GetType().Name); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
    }
}
