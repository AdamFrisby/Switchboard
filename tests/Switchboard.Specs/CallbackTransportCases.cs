using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Switchboard;

/// <summary>Actual loopback TLS/HTTP with ephemeral trust confined to this test client. Production
/// public DNS/address resolution is not bypassed or exercised by this isolated fixture.</summary>
internal static class CallbackTransportCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        const string host = "callbacks.switchboard.test", wrongHost = "wrong-name.switchboard.test";
        const string secret = "whsec_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        void Check(bool condition, string label) => check(condition, "HTTPS approval wake: " + label);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100)); var ct = deadline.Token;
        using var rootKey = RSA.Create(2048); using var leafKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Switchboard synthetic test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var leafRequest = new CertificateRequest("CN=" + host, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(host); leafRequest.CertificateExtensions.Add(names.Build());
        using var leafPublic = leafRequest.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
        using var certificate = leafPublic.CopyWithPrivateKey(leafKey);
        var callbacks = new ConcurrentQueue<Observed>(); var verifications = 0; var redirects = 0;
        Action? duringVerification = null;
        var receiptPath = Path.Combine(root, "callback-receipts.db");
        using (var db = ReceiptDb(receiptPath)) Execute(db, "CREATE TABLE receipts(id TEXT PRIMARY KEY,sha256 TEXT NOT NULL,attempts INTEGER NOT NULL,accepted INTEGER NOT NULL)");
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 16384;
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });
        await using var callback = builder.Build();
        callback.MapPost("/redirect", (HttpContext context) =>
        { Interlocked.Increment(ref redirects); context.Response.StatusCode = 302; context.Response.Headers.Location = "https://" + wrongHost + "/callback"; return Task.CompletedTask; });
        callback.MapPost("/callback", async (HttpContext context) =>
        {
            using var bytes = new MemoryStream(); await context.Request.Body.CopyToAsync(bytes, context.RequestAborted);
            var body = Encoding.UTF8.GetString(bytes.ToArray()); var id = context.Request.Headers["webhook-id"].ToString();
            var subscription = context.Request.Headers["X-MCP-Subscription-Id"].ToString();
            if (!long.TryParse(context.Request.Headers["webhook-timestamp"], out var timestamp) ||
                Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) > 60 ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(context.Request.Headers["webhook-signature"].ToString()),
                    Encoding.ASCII.GetBytes(SafeWebhookTransport.Sign(id, timestamp, body, secret))))
            { context.Response.StatusCode = 403; return; }
            if (!context.Request.IsHttps || context.Request.Host.Host != host || context.Request.Headers.Cookie.Count != 0 || subscription.Length == 0)
            { context.Response.StatusCode = 400; return; }
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "verification")
            {
                Interlocked.Increment(ref verifications); var action = duringVerification; duringVerification = null; action?.Invoke();
                context.Response.Headers.SetCookie = "synthetic-only=never-return; Secure; HttpOnly";
                await context.Response.WriteAsJsonAsync(new { challenge = json.RootElement.GetProperty("challenge").GetString() }, context.RequestAborted);
                return;
            }
            var hash = Convert.ToHexString(SHA256.HashData(bytes.ToArray())); int attempt;
            using (var db = ReceiptDb(receiptPath))
            using (var tx = db.BeginTransaction(deferred: false))
            {
                using var find = db.CreateCommand(); find.Transaction = tx; find.CommandText = "SELECT sha256 FROM receipts WHERE id=$id"; find.Parameters.AddWithValue("$id", id);
                if (find.ExecuteScalar() is string old && old != hash) { context.Response.StatusCode = 409; return; }
                using var write = db.CreateCommand(); write.Transaction = tx;
                write.CommandText = "INSERT INTO receipts VALUES($id,$hash,1,0) ON CONFLICT(id) DO UPDATE SET attempts=attempts+1 RETURNING attempts";
                write.Parameters.AddWithValue("$id", id); write.Parameters.AddWithValue("$hash", hash); attempt = Convert.ToInt32(write.ExecuteScalar());
                if (attempt > 1) { write.CommandText = "UPDATE receipts SET accepted=1 WHERE id=$id"; write.ExecuteNonQuery(); }
                tx.Commit();
            }
            callbacks.Enqueue(new(id, subscription, body, timestamp, attempt));
            context.Response.StatusCode = attempt == 1 ? 503 : 202;
        });
        await callback.StartAsync(ct);
        var callbackPort = new Uri(callback.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        HttpClient IsolatedClient()
        {
            var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true };
            chain.CustomTrustStore.Add(ca); // Ephemeral fixture CA, never installed in an OS or production trust store.
            return new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(3),
                SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chain },
                ConnectCallback = async (context, token) =>
                {
                    if (context.DnsEndPoint.Port != 443 || context.DnsEndPoint.Host is not (host or wrongHost))
                        throw new HttpRequestException("Unexpected synthetic destination");
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try { await socket.ConnectAsync(IPAddress.Loopback, callbackPort, token); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                }
            }) { Timeout = TimeSpan.FromSeconds(5) };
        }
        var wire = new SafeWebhookTransport(new HashSet<string>([host, wrongHost], StringComparer.Ordinal), IsolatedClient);
        var transport = new LoseFirstAcceptedCompletion(wire);
        WebApplication? broker = null; QueueStore? queue = null; Uri? endpoint = null;
        var database = Path.Combine(root, "callback-broker.db");
        string Credential(string session) => "synthetic-callback-session-000000-" + session;
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15) };
        long rpcId = 0;
        async Task StartBroker(bool worker = true)
        {
            broker = SwitchboardApp.Build([], new() { ["Switchboard:Database"] = database, ["Switchboard:EventsEnabled"] = "true",
                ["Switchboard:WorkerEnabled"] = worker ? "true" : "false", ["Switchboard:CallbackHosts"] = host,
                ["Switchboard:SecretEncryptionKey"] = Convert.ToBase64String(new byte[32]), ["Logging:LogLevel:Default"] = "Warning" }, transport);
            broker.Urls.Add("http://127.0.0.1:0"); await broker.StartAsync(ct);
            queue = broker.Services.GetRequiredService<QueueStore>();
            endpoint = new(broker.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/mcp");
        }
        async Task StopBroker()
        {
            if (broker is null) return;
            var owned = broker; broker = null;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await owned.StopAsync(cleanup.Token); }
            finally { await owned.DisposeAsync(); }
        }
        async Task<JsonElement> Rpc(string method, object values)
        {
            var id = ++rpcId; var parameters = JsonSerializer.SerializeToNode(values)!.AsObject();
            parameters["_meta"] = JsonSerializer.SerializeToNode(new Dictionary<string, object> {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new { name = "synthetic-https-manager", version = "1" },
                ["io.modelcontextprotocol/clientCapabilities"] = new { } });
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, method, @params = parameters }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Credential("manager"));
            request.Headers.Accept.ParseAdd("application/json"); request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28"); request.Headers.Add("Mcp-Method", method);
            if (parameters["name"] is { } name) request.Headers.Add("Mcp-Name", name.GetValue<string>());
            using var response = await client.SendAsync(request, ct); var body = await response.Content.ReadAsStringAsync(ct);
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream") body = body.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.GetProperty("id").GetInt64() != id) throw new Exception("Synthetic MCP response correlation failed");
            return json.RootElement.Clone();
        }
        async Task<JsonElement> Tool(string name, object arguments)
        {
            var rpc = await Rpc("tools/call", new { name, arguments }); var result = rpc.GetProperty("result");
            if (result.TryGetProperty("isError", out var error) && error.GetBoolean()) throw new Exception("Synthetic manager tool failed");
            using var json = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!); return json.RootElement.Clone();
        }
        async Task Until(Func<bool> condition)
        { while (!condition()) await Task.Delay(100, ct); }
        object Subscription(string scope = "scope") => new { name = EventsEndpoint.ApprovalEventName, arguments = new { scope_id = scope },
            delivery = new { mode = "webhook", url = "https://" + host + "/callback", secret }, ttlMs = 180000 };
        try
        {
            foreach (var url in new[] { "https://" + wrongHost + "/callback", "https://" + host + "/redirect" })
            {
                try { await wire.VerifyAsync("synthetic-verification", url, secret, ct); throw new Exception("Expected isolated TLS/redirect denial"); }
                catch (SwitchboardException error) when (error.Code == "challenge_failed") { Check(true, "actual TLS name mismatch or redirect cannot verify callback"); }
            }
            Check(verifications == 0 && callbacks.IsEmpty && redirects == 1, "failed TLS and redirect release no valid callback request");
            await StartBroker(worker: false);
            var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            foreach (var id in new[] { "worker", "recipient", "manager" }) queue!.RegisterSession(new(id, "synthetic", "p", "/synthetic/" + id, QueueStore.HashToken(Credential(id)), expiry));
            foreach (var id in new[] { "worker", "recipient" })
            { queue!.PutWorkerProfile(new(id, "synthetic", "p", "/synthetic/" + id), queue.PolicyStatus().Revision); queue.BindWorkerSession(id, id, queue.PolicyStatus().Revision); }
            queue!.SetProfileCeiling("worker", "recipient", true, queue.PolicyStatus().Revision);
            queue.CreateManagerScope(new("scope", "manager", "synthetic-manager-principal", "worker", ["recipient"], expiry), queue.PolicyStatus().Revision);
            var subscribed = await Rpc("events/subscribe", Subscription());
            var subscriptionId = subscribed.GetProperty("result").GetProperty("id").GetString();
            Check(verifications == 1 && subscriptionId is not null && callbacks.IsEmpty, "actual signed HTTPS challenge verifies before subscription becomes usable");
            var pending = queue.RequestConnections(new("https-request", "worker", ["recipient"], DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds(), queue.PolicyStatus().Revision));
            await StopBroker(); await StartBroker();
            var uncompleted = await transport.Accepted.WaitAsync(ct);
            Check(callbacks.Count == 2 && callbacks.Last().Attempt == 2 && queue!.EventState(uncompleted.Id) == "leased", "503 retries on real HTTP; accepted callback can precede durable broker completion");
            Check(queue!.ListRoutes().Count == 0 && queue.ListConnectionRequests().Single().State == "pending", "callback acknowledgement creates no approval or route");
            await StopBroker();
            Check(new QueueStore(database).EventState(uncompleted.Id) == "leased", "interrupted completion retains recoverable lease across broker shutdown");
            await StartBroker();
            Console.WriteLine("Waiting for the real 30-second event lease after synthetic accepted-before-completion interruption");
            await Until(() => queue!.EventState(uncompleted.Id) == "received");
            var attempts = callbacks.ToArray();
            Check(attempts.Length == 3 && attempts.All(x => x.Id == uncompleted.Id && x.Subscription == subscriptionId && x.Body == attempts[0].Body)
                && attempts[2].Timestamp > attempts[1].Timestamp, "restart redelivers exact stable event/body with a fresh verified signature");
            using (var receipts = ReceiptDb(receiptPath))
                Check(Count(receipts, "SELECT count(*) FROM receipts") == 1 && Count(receipts, "SELECT attempts FROM receipts") == 3 && Count(receipts, "SELECT accepted FROM receipts") == 1,
                    "durable synthetic callback receipt deduplicates acceptance across three transport attempts");
            queue!.CompleteEvent(uncompleted, new(false, false, 410));
            Check(queue.EventState(uncompleted.Id) == "received", "stale pre-restart completion cannot overwrite current receipt");
            using (var payload = JsonDocument.Parse(attempts[2].Body))
                Check(payload.RootElement.GetProperty("data").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] { "request_id", "scope_id", "session_id" }),
                    "wire wake contains only scoped IDs, never request or message source");
            var listed = await Tool("switchboard_approval_requests", new { scope_id = "scope" }); var reviewed = listed.EnumerateArray().Single();
            Check(reviewed.GetProperty("id").GetString() == pending.Id && reviewed.GetProperty("fingerprint").GetString() == pending.Fingerprint,
                "woken synthetic manager reads the current exact request over authenticated MCP");
            var decision = new { scope_id = "scope", request_id = pending.Id, fingerprint = pending.Fingerprint, policy_revision = pending.PolicyRevision, approve = true };
            Check((await Tool("switchboard_decide_connection", decision)).GetProperty("state").GetString() == "approved" && queue.ListRoutes().Count == 1,
                "only the explicit current scoped MCP decision creates the requested route");
            await Tool("switchboard_decide_connection", decision);
            Check(queue.ListRoutes().Count == 1, "duplicate manager decision does not duplicate authority");
            await StopBroker(); await StartBroker(worker: false);
            queue!.RequestConnections(new("revoked-before-dispatch", "worker", ["recipient"], pending.ExpiresAt, queue.PolicyStatus().Revision));
            queue.RevokeManagerScope("scope");
            var beforeRevocationDispatch = callbacks.Count;
            await StopBroker(); await StartBroker();
            await Until(() => queue!.Overview().EventDeliveries.TryGetValue("cancelled", out var count) && count == 1);
            Check(callbacks.Count == beforeRevocationDispatch && queue!.ListRoutes().Count == 0, "revoked scope cancels queued wake and routes after restart before any further HTTP delivery");

            queue!.CreateManagerScope(new("verification-race", "manager", "synthetic-manager-principal", "worker", ["recipient"], expiry), queue.PolicyStatus().Revision);
            duringVerification = () => queue.RevokeManagerScope("verification-race");
            var lostAuthority = await Rpc("events/subscribe", Subscription("verification-race"));
            Check(lostAuthority.TryGetProperty("error", out _) && queue.Overview().ActiveSubscriptions == 1,
                "scope revoked during actual verification round-trip cannot create its requested subscription");
        }
        finally { await StopBroker(); await callback.StopAsync(CancellationToken.None); }
    }

    private sealed record Observed(string Id, string Subscription, string Body, long Timestamp, int Attempt);
    private sealed class LoseFirstAcceptedCompletion(IWebhookTransport inner) : IWebhookTransport
    {
        private int held;
        private readonly TaskCompletionSource<EventDelivery> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<EventDelivery> Accepted => accepted.Task;
        public Task VerifyAsync(string id, string url, string secret, CancellationToken ct) => inner.VerifyAsync(id, url, secret, ct);
        public async Task<WebhookOutcome> SendAsync(EventDelivery delivery, CancellationToken ct)
        {
            var outcome = await inner.SendAsync(delivery, ct);
            if (outcome.Accepted && Interlocked.CompareExchange(ref held, 1, 0) == 0)
            { accepted.TrySetResult(delivery); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return outcome;
        }
    }
    private static SqliteConnection ReceiptDb(string path)
    { SQLitePCL.Batteries_V2.Init(); var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); db.Open(); return db; }
    private static void Execute(SqliteConnection db, string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
    private static long Count(SqliteConnection db, string sql) { using var command = db.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); }
}
