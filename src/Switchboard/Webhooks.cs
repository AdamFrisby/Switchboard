using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Switchboard;

public sealed class SecretProtector(byte[] key)
{
    private readonly byte[] _key = key.Length == 32 ? key.ToArray() : throw new ArgumentException("AES key must contain 32 bytes", nameof(key));
    public string Protect(string plaintext, string purpose)
    {
        var nonce = RandomNumberGenerator.GetBytes(12); var clear = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[clear.Length]; var tag = new byte[16];
        using var aes = new AesGcm(_key, 16); aes.Encrypt(nonce, clear, cipher, tag, Encoding.UTF8.GetBytes(purpose));
        return Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }
    public string Unprotect(string ciphertext, string purpose)
    {
        var all = Convert.FromBase64String(ciphertext); if (all.Length < 28) throw new CryptographicException("Invalid encrypted secret");
        var clear = new byte[all.Length - 28]; using var aes = new AesGcm(_key, 16);
        aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), clear, Encoding.UTF8.GetBytes(purpose));
        return Encoding.UTF8.GetString(clear);
    }
}
public sealed record WebhookOutcome(bool Accepted, bool Retryable, int Status);
public interface IWebhookTransport
{
    Task VerifyAsync(string subscriptionId, string url, string secret, CancellationToken cancellationToken);
    Task<WebhookOutcome> SendAsync(EventDelivery delivery, CancellationToken cancellationToken);
}
public sealed class SafeWebhookTransport : IWebhookTransport
{
    private readonly IReadOnlySet<string> _allowedHosts;
    private readonly TimeProvider _clock;
    private readonly Func<HttpClient> _clientFactory;
    public SafeWebhookTransport(IReadOnlySet<string> allowedHosts, TimeProvider? clock = null)
        : this(allowedHosts, CreateClient, clock) { }
    // The public constructor always selects the hardened socket transport; tests alone can supply an in-memory handler.
    internal SafeWebhookTransport(IReadOnlySet<string> allowedHosts, Func<HttpClient> clientFactory, TimeProvider? clock = null)
    { _allowedHosts = allowedHosts; _clientFactory = clientFactory; _clock = clock ?? TimeProvider.System; }
    public static byte[] DecodeSecret(string secret)
    {
        if (!secret.StartsWith("whsec_", StringComparison.Ordinal)) throw new SwitchboardException("invalid_argument", "Require whsec_ signing secret");
        byte[] key;
        try { key = Convert.FromBase64String(secret[6..]); } catch (FormatException) { throw new SwitchboardException("invalid_argument", "Invalid signing secret encoding"); }
        if (key.Length is < 24 or > 64) throw new SwitchboardException("invalid_argument", "Signing key must contain 24..64 bytes");
        return key;
    }
    public static string Sign(string id, long timestamp, string body, string secret)
    {
        var key = DecodeSecret(secret);
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));
    }
    public Uri ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port != 443 ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || url.Length > 2048 || !_allowedHosts.Contains(uri.IdnHost))
            throw new SwitchboardException("callback_denied", "Callback must use HTTPS on an operator-allowed host");
        return uri;
    }
    // Fail closed: allow only conventional global IPv4 and global-unicast IPv6, exclude special-purpose ranges.
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return IsPublicAddress(address.MapToIPv4());
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 100 && b[1] is >= 64 and <= 127 ||
                b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && (b[1] == 168 || b[1] == 0 || b[1] == 2 || b[1] == 88 && b[2] == 99) ||
                b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) || b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xe0) == 0x20 &&
            !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8)) &&
            !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x3f && b[1] == 0xff);
    }
    private static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, MaxResponseHeadersLength = 16,
        ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a))) throw new HttpRequestException("Callback address is not public");
            var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try { await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        }
    }) { Timeout = TimeSpan.FromSeconds(10) };
    private HttpRequestMessage Request(string id, string sub, string url, string body, string secret, string? previous = null)
    {
        var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Post, ValidateUrl(url)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("webhook-id", id); request.Headers.Add("webhook-timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", Sign(id, timestamp, body, secret) + (previous is null ? "" : " " + Sign(id, timestamp, body, previous)));
        request.Headers.Add("X-MCP-Subscription-Id", sub); return request;
    }
    public async Task VerifyAsync(string subscriptionId, string url, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DecodeSecret(secret); ValidateUrl(url);
        var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var body = JsonSerializer.Serialize(new { type = "verification", challenge });
        try
        {
            using var client = _clientFactory(); using var request = Request("verify_" + Guid.NewGuid().ToString("N"), subscriptionId, url, body, secret);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new SwitchboardException("challenge_failed", "Callback verification failed");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream(); var bytes = new byte[1024]; int n;
            while ((n = await stream.ReadAsync(bytes, timeout.Token)) > 0) { if (buffer.Length + n > 4096) throw new SwitchboardException("challenge_failed", "Callback response too large"); buffer.Write(bytes, 0, n); }
            using var json = JsonDocument.Parse(buffer.ToArray());
            var echoed = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("challenge", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(challenge), Encoding.UTF8.GetBytes(echoed)))
                throw new SwitchboardException("challenge_failed", "Callback challenge mismatch");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new SwitchboardException("timeout", "Callback verification timed out"); }
        catch (HttpRequestException) { throw new SwitchboardException("challenge_failed", "Callback connection failed"); }
        catch (JsonException) { throw new SwitchboardException("challenge_failed", "Callback response invalid"); }
    }
    public async Task<WebhookOutcome> SendAsync(EventDelivery delivery, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(delivery.Body) > 262144) return new(false, false, 413);
        try
        {
            using var client = _clientFactory();
            using var request = Request(delivery.Id, delivery.SubscriptionId, delivery.CallbackUrl, delivery.Body, delivery.Secret,
                delivery.RotationUntil > _clock.GetUtcNow().ToUnixTimeSeconds() ? delivery.PreviousSecret : null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            return new(response.IsSuccessStatusCode, status is 408 or 429 || status >= 500, status);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, true, 0); }
        catch (HttpRequestException) { return new(false, true, 0); }
        catch (SwitchboardException) { return new(false, false, 0); }
    }
}
