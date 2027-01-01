using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Switchboard;

// Operator-only Linux loopback bundle mode. Logical destinations are never resolved
// or passed to an HTTP client. All dispatch goes to a single private Unix socket.
internal sealed class LocalEventsTransport : IWebhookTransport
{
    private readonly Dictionary<string, string> destinations;
    private readonly UnixDomainSocketEndPoint endpoint;
    public SecretProtector Protector { get; }

    public LocalEventsTransport(string directory)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(directory) ||
            new DirectoryInfo(directory).LinkTarget != null ||
            ((int)File.GetUnixFileMode(directory) & 63) != 0)
            throw new InvalidOperationException("Private local event directory required");
        destinations = JsonSerializer.Deserialize<Dictionary<string,string>>(
            File.ReadAllText(Path.Combine(directory, "destinations.json"))) ?? throw new InvalidOperationException();
        if (destinations.Count == 0 || destinations.Values.Distinct().Count() != destinations.Count ||
            destinations.Values.Any(url => !url.StartsWith("https://local.invalid/", StringComparison.Ordinal)))
            throw new InvalidOperationException("Invalid local destinations");
        Protector = new SecretProtector(File.ReadAllBytes(Path.Combine(directory, "encryption.key")));
        endpoint = new UnixDomainSocketEndPoint(Path.Combine(directory, "delivery.sock"));
    }

    internal async Task<HashSet<string>> Connected(CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1500);
            using var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            await socket.ConnectAsync(endpoint,timeout.Token);
            using var stream=new NetworkStream(socket);
            await stream.WriteAsync("{\"presence\":true}\n"u8.ToArray(),timeout.Token);
            var data=new byte[8192]; int count=0;
            while(count<data.Length)
            {
                int n=await stream.ReadAsync(data.AsMemory(count),timeout.Token);
                if(n==0) return JsonSerializer.Deserialize<HashSet<string>>(data.AsSpan(0,count)) ?? [];
                count+=n;
            }
        }
        catch(Exception e) when(e is IOException or SocketException or JsonException or OperationCanceledException) {}
        return [];
    }

    public void Check(string session, string name, string url)
    {

        if (name != EventsEndpoint.EventName || !destinations.TryGetValue(session, out var pinned) || pinned != url)
            throw new SwitchboardException("callback_denied", "Unconfigured local destination");
    }

    private async Task<string> Exchange(string id, string sub, string body, string secret, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = SafeWebhookTransport.Sign(id, timestamp, body, secret);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, sub, timestamp, signature, body }) + "\n");
        if (bytes.Length > 8192) throw new IOException();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(endpoint, token);
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(bytes, token);
        byte[] response = new byte[128];
        var count = 0;
        while (count < response.Length)
        {
            var n = await stream.ReadAsync(response.AsMemory(count), token);
            if (n == 0) break;
            count += n;
        }
        if (count == response.Length) throw new IOException();
        return Encoding.ASCII.GetString(response, 0, count);
    }

    public async Task VerifyAsync(string subscriptionId, string url, string secret, CancellationToken ct)
    {
        if (!destinations.Any(p => p.Value == url && QueueStore.SubscriptionId(p.Key, url) == subscriptionId))
            throw new SwitchboardException("callback_denied", "Unknown subscription");
        var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var body = JsonSerializer.Serialize(new { type = "verification", challenge });
        try
        {
            var result = await Exchange("verify_" + Guid.NewGuid().ToString("N"), subscriptionId, body, secret, ct);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(result), Encoding.ASCII.GetBytes(challenge))) return;
        }
        catch (Exception ex) when (ex is IOException or SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested) { }
        throw new SwitchboardException("challenge_failed", "Local verification failed");
    }

    public async Task<WebhookOutcome> SendAsync(EventDelivery d, CancellationToken ct)
    {
        if (d.MessageId == null || d.ApprovalRequestId != null ||
            (!destinations.TryGetValue(d.Owner, out var url) || url != d.CallbackUrl) ||
            d.SubscriptionId != QueueStore.SubscriptionId(d.Owner, d.CallbackUrl)) return new(false, false, 403);
        try
        {
            if (await Exchange(d.Id, d.SubscriptionId, d.Body, d.Secret, ct) == "accepted")
                return new(true, false, 202);
        }
        catch (Exception ex) when (ex is IOException or SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested) { }
        return new(false, true, 503);
    }
}
