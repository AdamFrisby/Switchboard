using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Client;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Switchboard;

if (args is ["--storage-fault-child", var operation, var faultInput, var faultOutput, var faultMarker])
{ StorageFailureCases.Child(operation, faultInput, faultOutput, faultMarker); return; }

if (args is ["--publish-fixture", var stage, var destination, var gate])
{
    var until = DateTime.UtcNow.AddSeconds(20);
    while (!File.Exists(gate)) { if (DateTime.UtcNow >= until) { Environment.ExitCode = 20; return; } await Task.Delay(10); }
    try { NewFilePublication.Publish(stage, destination); Environment.ExitCode = 0; }
    catch (IOException) { Environment.ExitCode = 17; }
    finally { File.Delete(stage); }
    return;
}
var root = Path.Combine(Environment.CurrentDirectory, "artifacts", "specs-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
if (args is ["--sizing"]) { SizingAssessment.Run(root); return; }
if (args is ["--sustained-sizing"]) { SustainedCapacitySizing.Run(root); return; }
if (args is ["--combined-sizing"]) { CombinedCapacitySizing.Run(root); return; }
var passed = 0;
void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL: " + label); Console.WriteLine("PASS " + label); passed++; }
void Denied(Action action, string code, string label) { try { action(); } catch (SwitchboardException e) when (e.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
if (args is ["--storage-failure-check"]) { await StorageFailureCases.RunAsync(root, Check); Console.WriteLine($"{passed} storage failure checks passed"); return; }
if (args is ["--isolated-group-check"]) { await IsolatedGroupCases.RunAsync(root, Check); Console.WriteLine($"{passed} isolated group checks passed"); return; }
if (args is ["--capacity-check"])
{
    await CapacityCases.RunAsync(root, Check); Console.WriteLine($"{passed} capacity checks passed"); return;
}
if (args is ["--publication-check"])
{
    await NewFilePublicationCases.RunAsync(root, Check); Console.WriteLine($"{passed} atomic publication checks passed"); return;
}
if (args is ["--backup-check"])
{
    await BackupCases.RunAsync(Check, root); Console.WriteLine($"{passed} focused backup checks passed"); return;
}
if (args is ["--containment-check"])
{
    await ContainmentAuditCases.RunAsync(root, Check); Console.WriteLine($"{passed} focused containment checks passed"); return;
}
var clock = new FakeClock(DateTimeOffset.UtcNow);
string Token(string id) => "synthetic-test-only-credential-" + id + "-" + new string('x', 32);
SessionBinding Binding(string id, string project = "project-one", string workspace = "/synthetic/workspace") => new(id, "codex", project, workspace, QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddDays(2).ToUnixTimeSeconds());
QueueStore Fresh(string name, QueueLimits? limits = null) => new(Path.Combine(root, name + ".db"), clock, limits);
var store = Fresh("main");
foreach (var id in new[] { "a", "b", "c", "b2" }) store.RegisterSession(Binding(id));
store.RegisterSession(Binding("other-project", "project-two", "/synthetic/other"));
Check(store.Authenticate(Token("a")) == "a", "trusted credential resolves exact session");
Denied(() => store.Authenticate(Token("unknown")), "unauthorized", "unknown credential denied");
Denied(() => store.RegisterSession(Binding("a", "project-two")), "immutable_binding", "model cannot rebind existing identity");
Denied(() => store.Send("a", new("b", "denied", "hello")), "route_denied", "default-deny route");
store.SetRoute("a", "b", true); store.SetRoute("b", "a", true);
var sent = store.Send("a", new("b", "one", "hello"));
Denied(() => store.Send("c", new("b", "one", "hello")), "route_denied", "same harness different session has different rights");
var duplicate = store.Send("a", new("b", "one", "hello"));
Check(sent.MessageId == duplicate.MessageId && duplicate.Duplicate, "send dedupe stable identifier");
Denied(() => store.Send("a", new("b", "one", "tampered")), "dedupe_conflict", "same key changed payload rejected");
store = Fresh("main");
Check(store.Send("a", new("b", "one", "hello")).MessageId == sent.MessageId, "dedupe survives restart");
var inbox = store.ReadInbox("b"); Check(inbox.Count == 1 && inbox[0].Body == "hello", "recipient leases durable message after restart");
Check(store.ReadInbox("b").Count == 0, "lease prevents concurrent processing claim");
Denied(() => store.Acknowledge("c", sent.MessageId, inbox[0].LeaseReceipt), "not_found", "other session cannot acknowledge");
Denied(() => store.Acknowledge("b", sent.MessageId, "wrong"), "stale_lease", "ack requires current lease receipt");
clock.Advance(TimeSpan.FromSeconds(61));
var retry = store.ReadInbox("b").Single(); Check(retry.Attempt == 2 && retry.LeaseReceipt != inbox[0].LeaseReceipt, "expired processing lease redelivers at least once");
Denied(() => store.Acknowledge("b", sent.MessageId, inbox[0].LeaseReceipt), "stale_lease", "old lease fenced after redelivery");
store.Acknowledge("b", sent.MessageId, retry.LeaseReceipt); store.Acknowledge("b", sent.MessageId, retry.LeaseReceipt);
Check(store.Status("a", sent.MessageId).Processed, "successful processing ack is idempotent");
var held = store.Send("a", new("b", "held", "policy change")); store.SetRoute("a", "b", false);
Check(store.ReadInbox("b").Count == 0, "policy rechecked at delivery"); store.SetRoute("a", "b", true);
Check(store.Handover("b", "b2") == 1, "explicit successor transfers only pending work");
Denied(() => store.Authenticate(Token("b")), "unauthorized", "handover revokes predecessor credential");
Check(store.ReadInbox("b2").Count == 0, "successor does not inherit routing grants");
store.SetRoute("a", "b2", true);
var transferred = store.ReadInbox("b2").Single(); Check(transferred.OriginalRecipient == "b" && transferred.Recipient == "b2", "handover preserves original recipient audit identity");
Denied(() => store.Handover("b2", "other-project"), "invalid_handover", "cross-project successor forbidden");
store.Revoke("a"); Check(store.ReadInbox("b2").Count == 0, "revocation blocks outstanding messages");
Denied(() => store.Acknowledge("b2", held.MessageId, transferred.LeaseReceipt), "unauthorized", "revocation checked again at processing ack");

var exhausted = Fresh("exhausted-handover", new(MaxProcessingAttempts: 1));
foreach (var id in new[] { "a", "b", "b2" }) exhausted.RegisterSession(Binding(id));
exhausted.SetRoute("a", "b", true); exhausted.SetRoute("a", "b2", true);
var exhaustedMessage = exhausted.Send("a", new("b", "last-attempt", "last attempt")); exhausted.ReadInbox("b");
Check(exhausted.Handover("b", "b2") == 1 && exhausted.ReadInbox("b2").Count == 0 && exhausted.Status("a", exhaustedMessage.MessageId).State == "dead", "handover preserves attempt budget and dead-letters exhausted work");

var race = Fresh("race"); race.RegisterSession(Binding("a")); race.RegisterSession(Binding("b")); race.SetRoute("a", "b", true);
var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => race.Send("a", new("b", "same", "concurrent")))));
Check(results.Select(x => x.MessageId).Distinct().Count() == 1 && results.Count(x => !x.Duplicate) == 1, "concurrent duplicate sends create exactly one queue row");
var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => race.ReadInbox("b"))));
Check(reads.Sum(x => x.Count) == 1, "concurrent readers acquire one processing lease");

var bounded = Fresh("bounded", new(InboxCapacity: 1, MaxHops: 1, MaxProcessingAttempts: 2));
bounded.RegisterSession(Binding("a")); bounded.RegisterSession(Binding("b")); bounded.SetRoute("a", "b", true); bounded.SetRoute("b", "a", true);
var first = bounded.Send("a", new("b", "1", "one"));
Denied(() => bounded.Send("a", new("b", "2", "two")), "backpressure", "bounded inbox applies backpressure");
var leased = bounded.ReadInbox("b").Single(); bounded.Acknowledge("b", first.MessageId, leased.LeaseReceipt);
var reply = bounded.Send("b", new("a", "reply", "response", first.MessageId));
Denied(() => bounded.Send("a", new("b", "loop", "loop", reply.MessageId)), "loop_budget", "server-derived hop limit prevents conversation loop");
Denied(() => bounded.Send("b", new("a", "fake-parent", "body", reply.MessageId)), "invalid_parent", "sender cannot claim another inbox as parent");
var doomed = bounded.Send("a", new("b", "doomed", "unprocessed")); bounded.ReadInbox("b"); clock.Advance(TimeSpan.FromSeconds(61)); bounded.ReadInbox("b"); clock.Advance(TimeSpan.FromSeconds(61)); bounded.ReadInbox("b");
Check(bounded.Status("a", doomed.MessageId).State == "dead", "poison messages stop after bounded processing retries");
var expires = bounded.Send("a", new("b", "expiry", "short lived", TtlSeconds: 1)); clock.Advance(TimeSpan.FromSeconds(2));
Check(bounded.ReadInbox("b").Count == 0 && bounded.Status("a", expires.MessageId).State == "expired", "TTL prevents stale delivery");

var portfolio = Fresh("portfolio");
for (var i = 0; i < 70; i++) portfolio.RegisterSession(Binding($"agent-{i}", $"project-{i % 15}", $"/synthetic/project-{i % 15}"));
for (var i = 0; i < 70; i++) portfolio.SetRoute($"agent-{i}", $"agent-{(i + 15) % 70}", true);
var portfolioReceipts = await Task.WhenAll(Enumerable.Range(0, 70).Select(i => Task.Run(() => portfolio.Send($"agent-{i}", new($"agent-{(i + 15) % 70}", "portfolio-check", "synthetic routing check")))));
Check(portfolioReceipts.Select(r => r.MessageId).Distinct().Count() == 70, "70 sessions across 15 project bindings can send on explicit routes");
Denied(() => portfolio.Send("agent-0", new("agent-1", "ungranted", "blocked")), "route_denied", "portfolio scale has no implicit project or harness broadcast");
var throttled = Fresh("throttle", new(MaxSendsPerMinute: 1, MaxStoredMessages: 2)); throttled.RegisterSession(Binding("a")); throttled.RegisterSession(Binding("b")); throttled.SetRoute("a", "b", true);
throttled.Send("a", new("b", "first", "first"));
Denied(() => throttled.Send("a", new("b", "second", "second")), "backpressure", "new root conversations cannot bypass sender rate bound");
clock.Advance(TimeSpan.FromSeconds(61)); throttled.Send("a", new("b", "second", "second")); clock.Advance(TimeSpan.FromSeconds(61));
Denied(() => throttled.Send("a", new("b", "third", "third")), "backpressure", "retained record cap prevents unbounded storage growth");

var secret = "whsec_" + Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray());
var protector = new SecretProtector(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());
var events = Fresh("events"); events.RegisterSession(Binding("a")); events.RegisterSession(Binding("b")); events.SetRoute("a", "b", true);
var sub = events.SaveVerifiedSubscription("b", "https://callbacks.example.com/inbox", secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
Check(sub == events.SaveVerifiedSubscription("b", "https://callbacks.example.com/inbox", secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector), "subscription identity idempotent");
var eventMessage = events.Send("a", new("b", "event", "private body stays in inbox"));
var attempt = events.ClaimEvent(protector)!; Check(attempt is not null && !attempt.Body.Contains("private body"), "atomic outbox event carries IDs without message content");
events.CompleteEvent(attempt!, new(false, true, 503)); clock.Advance(TimeSpan.FromSeconds(3)); events = Fresh("events");
var afterRestart = events.ClaimEvent(protector)!; Check(afterRestart.Id == attempt!.Id && afterRestart.Attempts == 2, "outbox retry survives restart with stable event ID");
events.CompleteEvent(afterRestart, new(true, false, 202));
Check(events.EventState(afterRestart.Id) == "received" && !events.Status("a", eventMessage.MessageId).Processed, "webhook receipt distinct from recipient processing");
var plainDb = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, "events.db"))); Check(!plainDb.Contains(secret), "callback signing secret encrypted at rest");
var rotatedSecret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
events.SaveVerifiedSubscription("b", "https://callbacks.example.com/inbox", rotatedSecret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
events.SaveVerifiedSubscription("b", "https://callbacks.example.com/inbox", rotatedSecret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
events.Send("a", new("b", "rotated", "rotation")); var rotated = events.ClaimEvent(protector)!;
Check(rotated.Secret == rotatedSecret && rotated.PreviousSecret == secret && rotated.RotationUntil > clock.GetUtcNow().ToUnixTimeSeconds(), "secret rotation retains bounded dual-signature window");
events.CompleteEvent(rotated, new(false, false, 410));
events.Send("a", new("b", "gone", "no wake")); Check(events.ClaimEvent(protector) is null, "410 ends subscription without retry");
events.SaveVerifiedSubscription("b", "https://callbacks.example.com/inbox", secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
events.Send("a", new("b", "revocation", "no wake")); events.SetRoute("a", "b", false);
Check(events.ClaimEvent(protector) is null, "routing revocation cancels queued webhook dispatch");
var refreshed = Fresh("refresh-race"); refreshed.RegisterSession(Binding("a")); refreshed.RegisterSession(Binding("b")); refreshed.SetRoute("a", "b", true);
var callback = "https://callbacks.example.com/refresh";
refreshed.SaveVerifiedSubscription("b", callback, secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
refreshed.Send("a", new("b", "before-refresh", "old attempt")); var oldDelivery = refreshed.ClaimEvent(protector)!;
refreshed.SaveVerifiedSubscription("b", callback, rotatedSecret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
refreshed.CompleteEvent(oldDelivery, new(false, false, 410));
refreshed.Send("a", new("b", "after-refresh", "new attempt")); var currentDelivery = refreshed.ClaimEvent(protector);
Check(currentDelivery is not null && currentDelivery.SubscriptionRevision > oldDelivery.SubscriptionRevision, "old in-flight 410 cannot revoke a refreshed subscription");
refreshed.CompleteEvent(currentDelivery!, new(false, false, 410)); refreshed.Send("a", new("b", "after-current-410", "no wake"));
Check(refreshed.ClaimEvent(protector) is null, "current-revision 410 still disables its subscription");

var legacy = Fresh("legacy-subscription"); legacy.RegisterSession(Binding("a")); legacy.RegisterSession(Binding("b")); legacy.SetRoute("a", "b", true);
legacy.SaveVerifiedSubscription("b", callback, secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
legacy.Send("a", new("b", "migration", "pre-migration message"));
using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root, "legacy-subscription.db")}"))
{
    db.Open(); LegacyCapacityFixture.Remove(db); using var command = db.CreateCommand(); command.CommandText = "ALTER TABLE subscriptions DROP COLUMN revision"; command.ExecuteNonQuery();
}
legacy = Fresh("legacy-subscription"); var migratedDelivery = legacy.ClaimEvent(protector)!;
Check(migratedDelivery.SubscriptionRevision == 1 && migratedDelivery.Secret == secret, "additive migration preserves old subscriptions and durable outbox");
clock.Advance(TimeSpan.FromSeconds(31)); legacy = Fresh("legacy-subscription"); var reclaimedDelivery = legacy.ClaimEvent(protector)!;
legacy.CompleteEvent(migratedDelivery, new(true, false, 202));
Check(legacy.EventState(reclaimedDelivery.Id) == "leased", "old event lease cannot complete a reclaimed attempt after restart");
legacy.CompleteEvent(reclaimedDelivery, new(true, false, 202));
Check(legacy.EventState(reclaimedDelivery.Id) == "received", "current recovered event lease completes successfully");

var cipher = protector.Protect(secret, "purpose-a");
try { protector.Unprotect(cipher, "purpose-b"); throw new Exception("Purpose binding failed"); } catch (CryptographicException) { Check(true, "encrypted callback secret bound to subscription identity"); }
var expectedSignature = "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), Encoding.UTF8.GetBytes("event.123.{\"a\":1}")));
Check(SafeWebhookTransport.Sign("event", 123, "{\"a\":1}", secret) == expectedSignature, "Standard Webhooks exact bytes signature");
foreach (var ip in new[] { "127.0.0.1", "10.0.0.1", "169.254.169.254", "192.168.1.1", "100.64.0.1", "198.18.0.1", "192.0.2.1", "::1", "::ffff:127.0.0.1", "fc00::1", "fe80::1", "2001:db8::1", "2002:7f00:1::", "3fff::1" })
    Check(!SafeWebhookTransport.IsPublicAddress(IPAddress.Parse(ip)), "SSRF blocked " + ip);
Check(SafeWebhookTransport.IsPublicAddress(IPAddress.Parse("1.1.1.1")) && SafeWebhookTransport.IsPublicAddress(IPAddress.Parse("2606:4700:4700::1111")), "public address classification");
var safeTransport = new SafeWebhookTransport(new HashSet<string>(["callbacks.example.com"]));
Denied(() => safeTransport.ValidateUrl("http://callbacks.example.com/a"), "callback_denied", "non-HTTPS callback denied");
Denied(() => safeTransport.ValidateUrl("https://evil.example/a"), "callback_denied", "unapproved callback host denied");
Denied(() => SafeWebhookTransport.DecodeSecret("whsec_YQ=="), "invalid_argument", "undersized webhook key rejected");

OperatorCases.Run(Check, root);
await ApprovalCases.RunAsync(Check, root);
ApprovalMaintenanceCases.Run(Check, root);
RetentionCases.Run(Check, root);
ApprovalEventCases.Run(Check, root);
await ConversationRetentionCases.RunAsync(Check, root);
await FleetAcceptanceCases.RunAsync(Check, root);
await BackupCases.RunAsync(Check, root);
await RecoveryCases.RunAsync(Check, root);
await WorkerAdmissionCases.RunAsync(Check, root);
await CallbackTransportCases.RunAsync(Check, root);
await SessionRetirementCases.RunAsync(Check, root);
DeadlineCases.Run(Check, root);
TargetedCases.Run(Check, root);
{
    var time = new FakeClock(DateTimeOffset.UtcNow);
    var path = Path.Combine(root,"renewal.db");
    var renewalStore = new QueueStore(path,time);
    foreach (var name in new[]{"left","right"})
        renewalStore.RegisterPersistent(new(name,"test","fixture","synthetic",QueueStore.HashToken("fixture-"+name),long.MaxValue));
    renewalStore.SetRoute("left","right",true);
    var url = "https://callbacks.example.com/renew";
    var firstId = renewalStore.SaveVerifiedSubscription("right",url,secret,time.GetUtcNow().AddDays(1).ToUnixTimeSeconds(),protector);
    time.Advance(TimeSpan.FromHours(23));
    Check(firstId == renewalStore.SaveVerifiedSubscription("right",url,secret,time.GetUtcNow().AddDays(1).ToUnixTimeSeconds(),protector),"renewal preserves subscription identity");
    time.Advance(TimeSpan.FromHours(2));
    renewalStore = new QueueStore(path,time);
    var notice = renewalStore.Send("left",new("right","fresh","fixture"));
    Check(renewalStore.ClaimEvent(protector)?.MessageId == notice.MessageId,"renewal delivers beyond original deadline after restart");
    time.Advance(TimeSpan.FromDays(7));
    Check(renewalStore.DescribeSession("left").Recipients.Single().Id=="right","operator persistence survives downtime");
    renewalStore.Revoke("right");
    Check(renewalStore.DescribeSession("left").Recipients.Count==0,"revocation hides persistent recipient");
}
{
    var file = Path.Combine(root,"names.db");
    var names = new QueueStore(file);
    foreach (var id in new[]{"one","two","three"})
        names.RegisterSession(new(id,"test","sample","test",QueueStore.HashToken(id),DateTimeOffset.UtcNow.ToUnixTimeSeconds()+3600));
    names.SetFriendlyName("one","Project X");
    names.SetFriendlyName("two","Project X");
    names.SetRoute("one","two",true);
    Check(new QueueStore(file).DescribeSession("one").FriendlyNames.Count==2 && names.DescribeSession("three").FriendlyNames.Count==0,"Names persist and respect visibility even when equal");
    names.SetRoute("one","two",false);
    Check(names.DescribeSession("one").FriendlyNames.Count==1,"Route removal hides peer name");
    foreach (var badName in new[]{"a\nb","a\u202eb",new string('x',65)})
    {
        try { names.SetFriendlyName("one",badName); throw new Exception("Invalid name accepted"); }
        catch (SwitchboardException e) when (e.Code=="invalid_argument") {}
    }
    names.SetFriendlyName("one","");
    Check(names.DescribeSession("one").FriendlyNames.Count==0,"Empty name clears");
    names.Revoke("one");
    try { names.SetFriendlyName("one","bad"); throw new Exception("Revoked"); }
    catch (SwitchboardException e) when (e.Code=="unauthorized") {}
}
await AttachmentCases.Run(Check, root);

// In-memory HTTP handlers exercise the real request/challenge/signature code without external callbacks.
SafeWebhookTransport HttpTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) =>
    new(new HashSet<string>(["callbacks.example.com"]), () => new HttpClient(new CallbackHandler(handle)) { Timeout = TimeSpan.FromMilliseconds(250) }, clock);
async Task ChallengeDenied(SafeWebhookTransport transport, string code, string label)
{
    try { await transport.VerifyAsync("sub_synthetic", "https://callbacks.example.com/verify", secret, CancellationToken.None); }
    catch (SwitchboardException e) when (e.Code == code) { Check(true, label); return; }
    throw new Exception("Expected callback rejection: " + label);
}
var verificationCalls = 0;
var validCallback = HttpTransport(async (request, ct) =>
{
    verificationCalls++;
    var bytes = await request.Content!.ReadAsByteArrayAsync(ct); var text = Encoding.UTF8.GetString(bytes);
    var id = request.Headers.GetValues("webhook-id").Single(); var timestamp = request.Headers.GetValues("webhook-timestamp").Single();
    var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{text}")));
    Check(request.Headers.GetValues("webhook-signature").Single() == expected && request.Headers.GetValues("X-MCP-Subscription-Id").Single() == "sub_synthetic", "verification signs exact body bytes and subscription identity");
    using var payload = JsonDocument.Parse(bytes); Check(payload.RootElement.GetProperty("type").GetString() == "verification", "verification request contains protocol challenge");
    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { challenge = payload.RootElement.GetProperty("challenge").GetString() }) };
});
await validCallback.VerifyAsync("sub_synthetic", "https://callbacks.example.com/verify", secret, CancellationToken.None);
Check(verificationCalls == 1, "matching signed callback challenge activates verification");
await ChallengeDenied(HttpTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { challenge = "mismatch" }) })), "challenge_failed", "mismatched challenge rejected");
await ChallengeDenied(HttpTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid-json") })), "challenge_failed", "malformed callback response rejected");
await ChallengeDenied(HttpTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 4097)) })), "challenge_failed", "oversized callback response rejected");
await ChallengeDenied(HttpTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") })), "challenge_failed", "non-object callback JSON rejected as challenge failure");
var redirectCalls = 0;
await ChallengeDenied(HttpTransport((_, _) => { redirectCalls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://callbacks.example.com/redirected") } }); }), "challenge_failed", "redirect response cannot verify callback");
Check(redirectCalls == 1, "callback logic does not follow redirect responses");
await ChallengeDenied(HttpTransport((_, _) => throw new HttpRequestException("synthetic network failure")), "challenge_failed", "callback connection failure is categorized");
await ChallengeDenied(HttpTransport(async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return new(HttpStatusCode.OK); }), "timeout", "callback timeout is categorized");
var callbackInvoked = false;
await ChallengeDenied(HttpTransport((_, _) => { callbackInvoked = true; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }), "challenge_failed", "empty callback response rejected");
Check(callbackInvoked, "empty response test exercised HTTP path");

var testEvent = new EventDelivery("evt_synthetic", "sub_synthetic", "b", "msg_synthetic", "https://callbacks.example.com/notify", rotatedSecret,
    secret, clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), "{\"text\":\"synthetic \u2603\"}", "lease", 1, 1);
var observedBodies = new List<string>(); var observedSignatures = new List<string>();
var deliveryTransport = HttpTransport(async (request, ct) =>
{
    var text = await request.Content!.ReadAsStringAsync(ct); observedBodies.Add(text);
    var id = request.Headers.GetValues("webhook-id").Single(); var timestamp = request.Headers.GetValues("webhook-timestamp").Single();
    var signatures = request.Headers.GetValues("webhook-signature").Single(); observedSignatures.Add(signatures);
    var expectedCurrent = "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(rotatedSecret[6..]), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{text}")));
    var expectedPrevious = "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{text}")));
    Check(id == testEvent.Id && signatures == expectedCurrent + " " + expectedPrevious, "delivery includes independently verified current and rotation signatures");
    return new(HttpStatusCode.Accepted);
});
var accepted = await deliveryTransport.SendAsync(testEvent, CancellationToken.None); clock.Advance(TimeSpan.FromSeconds(1));
await deliveryTransport.SendAsync(testEvent, CancellationToken.None);
Check(accepted.Accepted && !accepted.Retryable && observedBodies.All(x => x == testEvent.Body) && observedSignatures[0] != observedSignatures[1], "delivery retries preserve exact body and event ID with fresh signatures");
foreach (var statusCode in new[] { 408, 429, 500, 410, 413, 400, 302 })
{
    var outcome = await HttpTransport((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode))).SendAsync(testEvent, CancellationToken.None);
    Check(!outcome.Accepted && outcome.Retryable == (statusCode is 408 or 429 or 500), "HTTP delivery classification " + statusCode);
}
var failedDelivery = await HttpTransport((_, _) => throw new HttpRequestException("synthetic failure")).SendAsync(testEvent, CancellationToken.None);
Check(!failedDelivery.Accepted && failedDelivery.Retryable, "delivery connection failure retries");
callbackInvoked = false;
var oversized = await HttpTransport((_, _) => { callbackInvoked = true; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }).SendAsync(testEvent with { Body = new string('x', 262145) }, CancellationToken.None);
Check(oversized.Status == 413 && !oversized.Retryable && !callbackInvoked, "oversized event rejected before network path");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { await deliveryTransport.SendAsync(testEvent, cancelled.Token); throw new Exception("Cancellation swallowed"); }
    catch (OperationCanceledException) { Check(true, "worker cancellation propagates so its durable lease remains recoverable"); }
}

// Real loopback MCP HTTP transport with synthetic sessions; no external agents or callbacks.
var policyPath = Path.Combine(root, "synthetic.policy.json");
await File.WriteAllTextAsync(policyPath, JsonSerializer.Serialize(new OperatorPolicy([Binding("http-a"), Binding("http-b")], [new("http-a", "http-b")], [])));
var fake = new FakeWebhook();
await using var app = SwitchboardApp.Build([], new()
{
    ["Switchboard:Database"] = Path.Combine(root, "http.db"), ["Switchboard:Policy"] = policyPath,
    ["Switchboard:EventsEnabled"] = "true", ["Switchboard:WorkerEnabled"] = "false",
    ["Switchboard:SecretEncryptionKey"] = Convert.ToBase64String(new byte[32]),
    ["Switchboard:CallbackHosts"] = "callbacks.example.com", ["Logging:LogLevel:Default"] = "Warning"
}, fake);
app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using (var sdkHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }))
await using (var sdkTransport = new HttpClientTransport(new()
{
    Endpoint = new Uri(address + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false,
    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Token("http-a") }
}, sdkHttp))
{
    using var sdkTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await using var sdk = await McpClient.CreateAsync(sdkTransport, cancellationToken: sdkTimeout.Token);
    var catalog = await sdk.ListToolsAsync(cancellationToken: sdkTimeout.Token);
    Check(catalog.Count == 11 && catalog.Any(t => t.Name == "switchboard_read_message") && catalog.Any(t => t.Name == "switchboard_session_info") && catalog.Any(t => t.Name == "switchboard_decide_connection"), "official C# SDK discovers messaging and explicitly scoped manager tools");
    var sdkReply = await sdk.CallToolAsync("switchboard_session_info", new Dictionary<string, object?>(), cancellationToken: sdkTimeout.Token);
    using var identity = JsonDocument.Parse(sdkReply.Content.OfType<TextContentBlock>().Single().Text);
    Check(sdkReply.IsError != true && identity.RootElement.GetProperty("session").GetProperty("id").GetString() == "http-a", "official C# SDK round-trip preserves authenticated session binding");
}
using var client = new HttpClient { BaseAddress = new Uri(address) }; client.DefaultRequestHeaders.Accept.ParseAdd("application/json"); client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
async Task<JsonElement> Rpc(string token, string method, object? parameters = null, bool v2 = false, bool mismatch = false)
{
    var argsNode = parameters is null ? new JsonObject() : JsonSerializer.SerializeToNode(parameters)!;
    if (v2) argsNode["_meta"] = JsonSerializer.SerializeToNode(new Dictionary<string, object> { [MetaKeys.ProtocolVersion] = "2026-07-28", [MetaKeys.ClientCapabilities] = new { }, [MetaKeys.ClientInfo] = new { name = "synthetic-spec", version = "1" } });
    using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = argsNode }) };
    if (v2)
    {
        request.Headers.Add("MCP-Protocol-Version", mismatch ? "2025-11-25" : "2026-07-28"); request.Headers.Add("Mcp-Method", method);
        if (argsNode["name"] is JsonNode name) request.Headers.Add("Mcp-Name", name.GetValue<string>());
    }
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var response = await client.SendAsync(request); var text = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode && !mismatch) throw new Exception($"HTTP {(int)response.StatusCode} {method}: {text}");
    if (text.StartsWith("event:", StringComparison.Ordinal) || text.StartsWith("data:", StringComparison.Ordinal)) text = text.Split('\n').First(x => x.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
    return JsonDocument.Parse(text).RootElement.Clone();
}
using (var unauthorized = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" })) Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "HTTP missing authentication denied");
var discovered = await Rpc(Token("http-a"), "server/discover", v2: true); Check(discovered.GetProperty("result").GetProperty("capabilities").TryGetProperty("events", out _), "MCP2 discovery advertises event support");
var initialized = await Rpc(Token("http-a"), "initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "synthetic-spec", version = "1" } });
Check(initialized.TryGetProperty("result", out _), "official MCP SDK legacy initialization");
var toolList = await Rpc(Token("http-a"), "tools/list", new { }); Check(toolList.GetProperty("result").GetProperty("tools").GetArrayLength() == 11, "MCP exposes seven worker and four scoped management tools without raw operator tools");
var forgedManager = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_approval_requests", arguments = new { scope_id = "invented-owner-scope" } });
using (var refused = JsonDocument.Parse(forgedManager.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(forgedManager.GetProperty("result").GetProperty("isError").GetBoolean() && refused.RootElement.GetProperty("code").GetString() == "management_denied", "actual MCP caller cannot invent management authority");
var httpQueue = app.Services.GetRequiredService<QueueStore>();
httpQueue.PutWorkerProfile(new("http-builders", "codex", "project-one", "/synthetic/workspace"), httpQueue.PolicyStatus().Revision);
httpQueue.PutWorkerProfile(new("http-reviewers", "codex", "project-one", "/synthetic/workspace"), httpQueue.PolicyStatus().Revision);
httpQueue.RegisterSession(Binding("http-managed-a")); httpQueue.RegisterSession(Binding("http-managed-b"));
httpQueue.BindWorkerSession("http-managed-a", "http-builders", httpQueue.PolicyStatus().Revision);
httpQueue.BindWorkerSession("http-managed-b", "http-reviewers", httpQueue.PolicyStatus().Revision);
httpQueue.SetProfileCeiling("http-builders", "http-reviewers", true, httpQueue.PolicyStatus().Revision);
httpQueue.CreateManagerScope(new("http-scope", "http-a", "synthetic-owner-pinned-manager", "http-builders", ["http-reviewers"], DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()), httpQueue.PolicyStatus().Revision);
var httpApproval = httpQueue.RequestConnections(new("http-request", "http-managed-a", ["http-managed-b"], DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), httpQueue.PolicyStatus().Revision));
var reviewable = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_approval_requests", arguments = new { scope_id = "http-scope" } }, v2: true);
using (var review = JsonDocument.Parse(reviewable.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(review.RootElement.GetArrayLength() == 1 && review.RootElement[0].GetProperty("fingerprint").GetString() == httpApproval.Fingerprint,
        "actual MCP manager receives the exact trusted request fingerprint");
var acceptedApproval = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_decide_connection", arguments = new
    { scope_id = "http-scope", request_id = httpApproval.Id, fingerprint = httpApproval.Fingerprint, policy_revision = httpApproval.PolicyRevision, approve = true } }, v2: true);
using (var decision = JsonDocument.Parse(acceptedApproval.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(decision.RootElement.GetProperty("state").GetString() == "approved", "actual MCP manager approves inside its owner-issued scope");
var managedSend = await Rpc(Token("http-managed-a"), "tools/call", new { name = "switchboard_send", arguments = new { recipient = "http-managed-b", dedupe_key = "approved-wire", body = "synthetic scoped work" } });
Check(!managedSend.GetProperty("result").TryGetProperty("isError", out var managedError) || !managedError.GetBoolean(), "wire-approved exact worker route carries a durable message");
await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_revoke_connection", arguments = new { scope_id = "http-scope", request_id = httpApproval.Id } }, v2: true);
Check(httpQueue.ReadInbox("http-managed-b").Count == 0 && httpQueue.ListRoutes().Any(x => x.Sender == "http-a" && x.Recipient == "http-b"),
    "wire revocation cancels derived work while preserving independent owner routing");
var pastDeadline = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_send", arguments = new { recipient = "http-b", dedupe_key = "past-deadline-http", body = "must never enqueue", expires_at = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() } });
using (var rejectedDeadline = JsonDocument.Parse(pastDeadline.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(pastDeadline.GetProperty("result").GetProperty("isError").GetBoolean() && rejectedDeadline.RootElement.GetProperty("code").GetString() == "deadline_exceeded", "MCP optional absolute deadline rejects a late first acceptance");
var toolSend = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_send", arguments = new { recipient = "http-b", dedupe_key = "http-one", body = "hello over MCP" } });
Check(!toolSend.GetProperty("result").TryGetProperty("isError", out var toolError) || !toolError.GetBoolean(), "MCP authenticated tool invokes durable queue");
var sessionInfoResponse = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_session_info", arguments = new { } });
using (var info = JsonDocument.Parse(sessionInfoResponse.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(info.RootElement.GetProperty("session").GetProperty("id").GetString() == "http-a" && info.RootElement.GetProperty("recipients").GetArrayLength() == 1, "session info discovers own identity and only explicitly allowed recipients");
await Rpc(Token("http-b"), "tools/call", new { name = "switchboard_set_friendly_name", arguments = new { name = "Build — Linux" } });
var named = await Rpc(Token("http-a"), "tools/call", new { name = "switchboard_session_info", arguments = new { } });
using (var data = JsonDocument.Parse(named.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
    Check(data.RootElement.GetProperty("friendlyNames").GetProperty("http-b").GetString()=="Build — Linux","Friendly name belongs to authenticated peer");
var concurrentAllowed = Enumerable.Range(0, 8).Select(i => Rpc(Token("http-a"), "tools/call", new { name = "switchboard_send", arguments = new { recipient = "http-b", dedupe_key = "parallel-http-" + i, body = "allowed" } }));
var concurrentDenied = Enumerable.Range(0, 8).Select(i => Rpc(Token("http-b"), "tools/call", new { name = "switchboard_send", arguments = new { recipient = "http-a", dedupe_key = "parallel-http-" + i, body = "denied" } }));
var simultaneous = await Task.WhenAll(concurrentAllowed.Concat(concurrentDenied));
Check(simultaneous.Take(8).All(r => !r.GetProperty("result").TryGetProperty("isError", out var e) || !e.GetBoolean()) &&
    simultaneous.Skip(8).All(r => r.GetProperty("result").GetProperty("isError").GetBoolean()), "concurrent HTTP calls keep authenticated session identities isolated");
using (var originRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }) })
{
    originRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("http-a")); originRequest.Headers.Add("Origin", "https://untrusted.example");
    using var response = await client.SendAsync(originRequest); Check(response.StatusCode == HttpStatusCode.Forbidden, "browser-origin request denied even with a valid session credential");
}
using (var hostRequest = new HttpRequestMessage(HttpMethod.Get, "/health"))
{
    hostRequest.Headers.Host = "untrusted.example"; using var response = await client.SendAsync(hostRequest);
    Check(response.StatusCode == HttpStatusCode.BadRequest, "unapproved HTTP Host rejected by default host filtering");
}
var spoofed = await Rpc(Token("http-a"), "events/subscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/x", secret } });
Check(spoofed.TryGetProperty("error", out _) && fake.Verifications == 0, "event ownership checked before callback verification");
var subscribed = await Rpc(Token("http-b"), "events/subscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/x", secret } });
Check(subscribed.TryGetProperty("result", out _) && fake.Verifications == 1, "MCP Events subscription verifies callback before persistence");
var stopped = await Rpc(Token("http-b"), "events/unsubscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/x" } });
Check(stopped.TryGetProperty("result", out _), "MCP Events unsubscribe succeeds without signing secret");
var v2List = await Rpc(Token("http-a"), "tools/list", new { }, v2: true);
Check(v2List.GetProperty("result").GetProperty("tools").GetArrayLength() == 11, "MCP2 per-request metadata includes the same scoped manager catalog");
var v2Subscription = await Rpc(Token("http-b"), "events/subscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/v2", secret } }, v2: true);
Check(v2Subscription.TryGetProperty("result", out _), "MCP2 event custom handler accepts per-request metadata");
var headerMismatch = await Rpc(Token("http-b"), "events/subscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/v2", secret } }, v2: true, mismatch: true);
Check(headerMismatch.TryGetProperty("error", out _), "SDK rejects MCP2 header/body protocol mismatch on Events");
fake.FailNext = true;
var failedVerification = await Rpc(Token("http-b"), "events/subscribe", new { name = EventsEndpoint.EventName, arguments = new { session_id = "http-b" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/failure", secret } }, v2: true);
Check(failedVerification.GetProperty("error").GetProperty("code").GetInt32() == -32015 && failedVerification.GetProperty("error").GetProperty("data").GetProperty("reason").GetString() == "challenge_failed", "SDK preserves categorized callback verification error");
var ordinaryEvents = await Rpc(Token("http-b"), "events/list", v2: true);
var managerEvents = await Rpc(Token("http-a"), "events/list", v2: true);
Check(ordinaryEvents.GetProperty("result").GetProperty("events").GetArrayLength() == 1 &&
    managerEvents.GetProperty("result").GetProperty("events").GetArrayLength() == 2,
    "MCP2 approval event discovery is available only to a currently delegated manager");
var beforeVerification = fake.Verifications;
var deniedApprovalSubscription = await Rpc(Token("http-b"), "events/subscribe", new { name = EventsEndpoint.ApprovalEventName,
    arguments = new { scope_id = "http-scope" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/manager", secret } }, v2: true);
Check(deniedApprovalSubscription.TryGetProperty("error", out _) && fake.Verifications == beforeVerification,
    "foreign manager scope cannot trigger callback verification");
var managerSubscription = await Rpc(Token("http-a"), "events/subscribe", new { name = EventsEndpoint.ApprovalEventName,
    arguments = new { scope_id = "http-scope" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/manager", secret }, ttlMs = 86400000 }, v2: true);
Check(managerSubscription.TryGetProperty("result", out _) && DateTimeOffset.Parse(managerSubscription.GetProperty("result").GetProperty("refreshBefore").GetString()!).ToUnixTimeSeconds() ==
    httpQueue.ApprovalSubscriptionCeiling("http-a", "http-scope"), "actual MCP2 manager subscription caps requested TTL at owner-issued scope expiry");
var availableApproval = httpQueue.RequestConnections(new("http-wake-request", "http-managed-a", ["http-managed-b"],
    DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), httpQueue.PolicyStatus().Revision));
var wake = httpQueue.ClaimEvent(new SecretProtector(new byte[32]))!;
// Existing inbox events may precede this wake; consume only synthetic callback receipts.
for (var i = 0; wake is not null && wake.ApprovalRequestId is null && i < 10; i++)
{ httpQueue.CompleteEvent(wake, new(true, false, 202)); wake = httpQueue.ClaimEvent(new SecretProtector(new byte[32])); }
Check(wake?.ApprovalRequestId == availableApproval.Id && wake.Owner == "http-a" && httpQueue.RevalidateEvent(wake),
    "actual scoped subscription creates the manager's durable ID-only approval wake");
httpQueue.RevokeManagerScope("http-scope");
Check(!httpQueue.RevalidateEvent(wake!), "delegation revocation fences a previously claimed actual MCP approval wake");
var managerUnsubscribe = await Rpc(Token("http-a"), "events/unsubscribe", new { name = EventsEndpoint.ApprovalEventName,
    arguments = new { scope_id = "http-scope" }, delivery = new { mode = "webhook", url = "https://callbacks.example.com/manager" } }, v2: true);
Check(managerUnsubscribe.TryGetProperty("result", out _), "former manager can idempotently stop its exact subscription after scope revocation");
await app.StopAsync();
await ClosureCases.RunAsync(root, Check);
await IsolatedGroupCases.RunAsync(root, Check);
await ContainmentAuditCases.RunAsync(root, Check);
await NewFilePublicationCases.RunAsync(root, Check);
await CapacityCases.RunAsync(root, Check);
Console.WriteLine($"\n{passed} executable specifications passed. Synthetic data: {root}");

sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan amount) => now += amount;
}
sealed class FakeWebhook : IWebhookTransport
{
    public int Verifications { get; private set; }
    public bool FailNext { get; set; }
    public Task VerifyAsync(string subscriptionId, string url, string secret, CancellationToken cancellationToken) { Verifications++; if (FailNext) { FailNext = false; throw new SwitchboardException("challenge_failed", "Synthetic mismatch"); } return Task.CompletedTask; }
    public Task<WebhookOutcome> SendAsync(EventDelivery delivery, CancellationToken cancellationToken) => Task.FromResult(new WebhookOutcome(true, false, 202));
}

sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request, cancellationToken);
}
