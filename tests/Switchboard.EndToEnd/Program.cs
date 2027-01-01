using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Switchboard.EndToEnd;

if (args is ["--client"])
{
    try { return await SyntheticClient.RunAsync(); }
    catch { return 2; } // Child stderr/stdout must never leak an SDK credential or response header.
}
if (args.Length != 0 && args is not ["--dotnet", _])
{
    Console.Error.WriteLine("Usage: Switchboard.EndToEnd [--dotnet /path/to/dotnet]"); return 2;
}
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
var clock = Stopwatch.StartNew();
try
{
    await Journey(args.Length == 2 ? args[1] : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", deadline.Token);
    Console.WriteLine($"PASS: complete synthetic MCP journey in {clock.Elapsed.TotalSeconds:F1}s; owned processes stopped and temporary fixture removed");
    return 0;
}
catch (JourneyFailure e) { Console.Error.WriteLine("FAIL: " + e.Message); return 1; }
catch (OperationCanceledException) { Console.Error.WriteLine("FAIL: journey cancelled or exceeded its three-minute safety deadline"); return 1; }
catch (Exception e) { Console.Error.WriteLine($"FAIL: {e.GetType().Name}; raw process/SDK diagnostics withheld to protect credentials"); return 1; }

static async Task Journey(string dotnet, CancellationToken cancellation)
{
    var checks = 0;
    void Check(bool condition, string label)
    {
        if (!condition) throw new JourneyFailure(label); checks++;
    }
    void Stage(int number, string label) => Console.WriteLine($"[{number}/9] {label}");
    static string Text(JsonElement value, string property) => value.GetProperty(property).GetString()!;
    static bool Flag(JsonElement value, string property) => value.GetProperty(property).GetBoolean();
    static object Send(string recipient, string key, string body, string? parent = null) =>
        new { recipient, dedupe_key = key, body, parent_message_id = parent, ttl_seconds = 600 };
    static object Ack(JsonElement message) => new { message_id = Text(message, "messageId"), lease_receipt = Text(message, "leaseReceipt") };
    async Task<JsonElement> One(ClientProcess client, string id)
    {
        var inbox = await client.Tool("read_inbox", new { limit = 1 });
        Check(inbox.GetArrayLength() == 1 && Text(inbox[0], "messageId") == id, "Expected the exact message in the receiving SDK client's inbox");
        return inbox[0].Clone();
    }
    async Task ProcessAndAck(ClientProcess client, JsonElement message)
    {
        var committed = await client.Command(new { operation = "apply", message });
        Check(Flag(committed, "applied"), "Fresh message must commit exactly one new synthetic effect");
        await client.Tool("ack", Ack(message));
    }
    await using var fixture = new ProcessFixture(dotnet, cancellation);
    var aIdentity = fixture.Session("synthetic-a", "project-alpha", "workspace-alpha");
    var bIdentity = fixture.Session("synthetic-b", "project-beta", "workspace-beta");
    var cIdentity = fixture.Session("synthetic-c", "project-alpha", "workspace-other-alpha");
    var successorIdentity = fixture.Session("synthetic-b-successor", "project-beta", "workspace-beta");
    var initialized = await fixture.Admin("init");
    Check(Flag(initialized, "initialized") && initialized.GetProperty("status").GetProperty("activeSessions").GetInt32() == 0,
        "CLI init must create an empty default-deny registry");
    foreach (var identity in new[] { aIdentity, bIdentity, cIdentity, successorIdentity }) await fixture.Register(identity);
    var sessions = await fixture.Admin("sessions");
    Check(sessions.GetArrayLength() == 4 && sessions.EnumerateArray().All(s => Text(s, "harness") == SessionIdentity.Harness),
        "CLI must register four independent sessions on the same synthetic harness");
    Check((await fixture.Admin("routes")).GetArrayLength() == 0, "Registration must not grant routes");
    await fixture.StartBroker();
    var a = await fixture.Connect(aIdentity); var b = await fixture.Connect(bIdentity);
    var c = await fixture.Connect(cIdentity); var successor = await fixture.Connect(successorIdentity);
    var expectedTools = new[] { "switchboard_ack", "switchboard_approval_requests", "switchboard_decide_connection", "switchboard_management_scopes",
        "switchboard_message_status", "switchboard_read_inbox", "switchboard_read_message", "switchboard_revoke_connection", "switchboard_send", "switchboard_session_info", "switchboard_set_friendly_name" };
    foreach (var (client, identity) in new[] { (a, aIdentity), (b, bIdentity), (c, cIdentity), (successor, successorIdentity) })
    {
        Check(client.Tools.SequenceEqual(expectedTools), "Official SDK discovery exposes messaging and scoped manager tools without raw operator grants");
        var management = await client.Tool("management_scopes");
        Check(management.GetArrayLength() == 0, "An ordinary session has no manager authority merely because it discovers scoped tools");
        var info = await client.Tool("session_info"); var session = info.GetProperty("session");
        Check(Text(session, "id") == identity.Id && Text(session, "harness") == SessionIdentity.Harness
            && Text(session, "project") == identity.Project && Text(session, "workspace") == identity.Workspace
            && info.GetProperty("recipients").GetArrayLength() == 0, "Authenticated exact identity/workspace and default-deny discovery must match the trusted CLI binding");
    }
    Stage(1, "CLI init/register and four independent official-SDK clients verified against frozen broker binaries");

    Check(await fixture.Probe("/mcp") == HttpStatusCode.Unauthorized, "Anonymous MCP access must fail with 401");
    Check(await fixture.Probe("/mcp", "synthetic-only-invalid-unregistered-credential") == HttpStatusCode.Unauthorized, "Unregistered credentials must fail with 401");
    Check(await fixture.Probe("/mcp", aIdentity.Token, origin: true) == HttpStatusCode.Forbidden, "Browser-origin MCP access must fail with 403 even with valid credentials");
    Check(await fixture.Probe("/admin") == HttpStatusCode.NotFound, "No HTTP operator endpoint may be exposed");
    await a.Tool("send", Send(bIdentity.Id, "initial-denial", "synthetic denied message"), "route_denied");
    await a.Tool("send", Send(cIdentity.Id, "same-project-denial", "synthetic denied message"), "route_denied");
    await b.Tool("send", Send(aIdentity.Id, "reverse-denial", "synthetic denied message"), "route_denied");
    await c.Tool("send", Send(bIdentity.Id, "other-session-denial", "synthetic denied message"), "route_denied");
    await fixture.Admin("route", aIdentity.Id, bIdentity.Id, "allow");
    var allowed = (await a.Tool("session_info")).GetProperty("recipients");
    Check(allowed.GetArrayLength() == 1 && Text(allowed[0], "id") == bIdentity.Id, "Only the explicitly allowed recipient may be discovered");
    await a.Tool("send", Send(successorIdentity.Id, "same-binding-denial", "synthetic denied message"), "route_denied");
    await c.Tool("send", Send(bIdentity.Id, "same-harness-denial", "synthetic denied message"), "route_denied");
    Stage(2, "Authentication, forbidden HTTP surface, default deny and exact-session route isolation verified");

    var firstArguments = Send(bIdentity.Id, "first-stable-key", "synthetic effect one");
    var first = await a.Tool("send", firstArguments); var firstId = Text(first, "messageId");
    Check(!Flag(first, "duplicate"), "Initial send must durably accept a new message");
    Check(Text(await a.Tool("message_status", new { message_id = firstId }), "state") == "pending", "Send acceptance is not processing completion");
    var duplicate = await a.Tool("send", firstArguments);
    Check(Flag(duplicate, "duplicate") && Text(duplicate, "messageId") == firstId, "Identical send retry must preserve its durable ID");
    await a.Tool("send", Send(bIdentity.Id, "first-stable-key", "different synthetic body"), "dedupe_conflict");
    await c.Tool("message_status", new { message_id = firstId }, "not_found");
    var received = await One(b, firstId);
    Check(Text(received, "sender") == aIdentity.Id && Text(received, "recipient") == bIdentity.Id
        && Text(received, "body") == "synthetic effect one" && received.GetProperty("attempt").GetInt32() == 1,
        "Independent receiver must receive the exact sender, body and first lease");
    await c.Tool("ack", Ack(received), "not_found");
    await ProcessAndAck(b, received); await b.Tool("ack", Ack(received));
    var firstStatus = await a.Tool("message_status", new { message_id = firstId });
    Check(Flag(firstStatus, "processed") && firstStatus.GetProperty("deliveryAttempts").GetInt32() == 1, "Sender must observe processing after the receiver's durable commit and idempotent ack");
    Check((await b.Tool("read_inbox")).GetArrayLength() == 0, "Processed message must leave the inbox");
    Stage(3, "Send/read/durable effect/ack/status, sender-scoped status and dedupe/conflict checks passed");

    var replyArguments = Send(aIdentity.Id, "explicit-reply", "synthetic reply", firstId);
    await b.Tool("send", replyArguments, "route_denied");
    await fixture.Admin("route", bIdentity.Id, aIdentity.Id, "allow");
    var reply = await b.Tool("send", replyArguments);
    Check(Text(reply, "conversationId") == Text(first, "conversationId"), "Explicitly granted reply must retain the conversation identity");
    var receivedReply = await One(a, Text(reply, "messageId"));
    Check(Text(receivedReply, "parentMessageId") == firstId && receivedReply.GetProperty("hop").GetInt32() == 1, "Reply parent/hop must cross the actual MCP transport");
    await ProcessAndAck(a, receivedReply);
    Check(Flag(await b.Tool("message_status", new { message_id = Text(reply, "messageId") }), "processed"), "Reply sender must observe successful processing");
    await fixture.Admin("route", bIdentity.Id, aIdentity.Id, "deny");
    Stage(4, "Reverse reply denied until its separate CLI grant; reply processed and reverse grant removed");

    var recoveryArguments = Send(bIdentity.Id, "commit-before-ack", "synthetic effect committed before process loss");
    var recovery = await a.Tool("send", recoveryArguments); var recoveryId = Text(recovery, "messageId");
    var committed = await b.Command(new { operation = "receive-commit" });
    var oldLease = committed.GetProperty("message").Clone(); var ledger = committed.GetProperty("ledger");
    Check(Text(oldLease, "messageId") == recoveryId && Flag(ledger, "applied") && ledger.GetProperty("effectCount").GetInt64() == 2,
        "Receiver must signal its second durable effect committed before acknowledgement");
    var leaseClock = Stopwatch.StartNew();
    await b.Crash(); // Abrupt receiver loss AFTER ledger+effect commit, BEFORE any ack.
    await fixture.CrashBroker(); // Abrupt broker loss with a committed unacknowledged lease.
    await a.Crash(); await c.Crash(); await successor.Crash();
    await fixture.StartBroker(); a = await fixture.Connect(aIdentity); b = await fixture.Connect(bIdentity);
    var persistedRoutes = await fixture.Admin("routes");
    Check(persistedRoutes.GetArrayLength() == 1 && Text(persistedRoutes[0], "sender") == aIdentity.Id
        && Text(persistedRoutes[0], "recipient") == bIdentity.Id, "Explicit allow and explicit reverse denial must persist after abrupt broker restart");
    await b.Tool("send", Send(aIdentity.Id, "restart-reverse-denial", "synthetic denied reply"), "route_denied");
    var durableDuplicate = await a.Tool("send", recoveryArguments);
    Check(Flag(durableDuplicate, "duplicate") && Text(durableDuplicate, "messageId") == recoveryId, "Accepted send/dedupe must survive abrupt broker restart");
    Check((await b.Tool("read_inbox", new { limit = 1 })).GetArrayLength() == 0, "Restart must not discard the unexpired processing lease");
    var recoveredLedger = await b.Command(new { operation = "ledger" });
    Check(recoveredLedger.GetProperty("effectCount").GetInt64() == 2 && recoveredLedger.GetProperty("handledCount").GetInt64() == 2,
        "Receiver's committed effect and message-ID ledger must survive its abrupt process loss");
    Stage(5, "Receiver and broker killed after commit-before-ack; grants, denial, dedupe, live lease and receiver ledger survived");

    var remaining = TimeSpan.FromSeconds(61) - leaseClock.Elapsed;
    if (remaining > TimeSpan.Zero)
    {
        Console.WriteLine($"Waiting {Math.Ceiling(remaining.TotalSeconds):F0}s for the real production 60-second lease (no fake clock or database edits)");
        await Task.Delay(remaining, cancellation);
    }
    var redelivered = await One(b, recoveryId);
    Check(redelivered.GetProperty("attempt").GetInt32() == 2 && Text(redelivered, "leaseReceipt") != Text(oldLease, "leaseReceipt"),
        "Lease retry must redeliver the same message with attempt two and a fresh receipt");
    await b.Tool("ack", Ack(oldLease), "stale_lease");
    var replay = await b.Command(new { operation = "apply", message = redelivered });
    Check(!Flag(replay, "applied") && replay.GetProperty("effectCount").GetInt64() == 2 && replay.GetProperty("handledCount").GetInt64() == 2,
        "Durable receiver ledger must suppress a second effect for the redelivered message ID");
    await b.Tool("ack", Ack(redelivered)); await b.Tool("ack", Ack(redelivered));
    var recoveredStatus = await a.Tool("message_status", new { message_id = recoveryId });
    Check(Flag(recoveredStatus, "processed") && recoveredStatus.GetProperty("deliveryAttempts").GetInt32() == 2,
        "Sender must observe processed with two delivery attempts and only one recovery-message effect");
    Stage(6, "Real lease expired: redelivery, stale-receipt fencing, durable duplicate suppression and recovery ack passed");

    var routeGuard = await a.Tool("send", Send(bIdentity.Id, "route-guard-message", "synthetic route revocation guard"));
    var guardedLease = await One(b, Text(routeGuard, "messageId"));
    var transfer = await a.Tool("send", Send(bIdentity.Id, "handover-message", "synthetic handover work")); var transferId = Text(transfer, "messageId");
    // Denying an already granted route fences existing receipt use and subsequent inbox reads.
    await fixture.Admin("route", aIdentity.Id, bIdentity.Id, "deny");
    await b.Tool("ack", Ack(guardedLease), "route_denied");
    Check((await b.Tool("read_inbox")).GetArrayLength() == 0, "A denied route must hide a pending message as well as the already leased guard");
    await a.Tool("send", Send(bIdentity.Id, "denied-new-work", "synthetic denied message"), "route_denied");
    await fixture.Admin("route", aIdentity.Id, bIdentity.Id, "allow");
    await ProcessAndAck(b, guardedLease);
    var predecessorLease = await One(b, transferId);
    var handover = await fixture.Admin("handover", bIdentity.Id, successorIdentity.Id);
    Check(handover.GetProperty("moved").GetInt32() == 1 && !Flag(handover, "routesInherited"), "Explicit handover must transfer the live-leased message without routes");
    Check(await fixture.Probe("/mcp", bIdentity.Token) == HttpStatusCode.Unauthorized, "Handover must invalidate the predecessor's credential");
    successor = await fixture.Connect(successorIdentity);
    Check((await successor.Tool("session_info")).GetProperty("recipients").GetArrayLength() == 0
        && (await successor.Tool("read_inbox")).GetArrayLength() == 0 && (await fixture.Admin("routes")).GetArrayLength() == 0,
        "Successor must inherit neither incoming nor outgoing route grants");
    await a.Tool("send", Send(successorIdentity.Id, "ungranted-successor", "synthetic denied message"), "route_denied");
    await successor.Tool("send", Send(aIdentity.Id, "successor-reply-denial", "synthetic denied message"), "route_denied");
    var blocked = (await fixture.Admin("messages", "--id", transferId))[0];
    Check(Text(blocked, "recipient") == successorIdentity.Id && Text(blocked, "originalRecipient") == bIdentity.Id
        && Text(blocked, "blockedBy") == "route_denied" && blocked.GetProperty("body").ValueKind == JsonValueKind.Null,
        "CLI must diagnose transferred work blocked by missing route without exposing its body by default");
    await fixture.Admin("route", aIdentity.Id, successorIdentity.Id, "allow");
    await successor.Tool("ack", Ack(predecessorLease), "stale_lease");
    var inheritedMessage = await One(successor, transferId);
    Check(Text(inheritedMessage, "originalRecipient") == bIdentity.Id && inheritedMessage.GetProperty("attempt").GetInt32() == 2,
        "Newly granted successor must receive the original message ID/recipient with a fresh delivery attempt");
    await ProcessAndAck(successor, inheritedMessage);
    Stage(7, "Live route denial fences ack/read; explicit successor handover invalidates old identity/receipt and copies no grants");

    var revokedWork = await a.Tool("send", Send(successorIdentity.Id, "revocation-message", "synthetic pending revoked work"));
    await fixture.Admin("revoke", successorIdentity.Id);
    Check(await fixture.Probe("/mcp", successorIdentity.Token) == HttpStatusCode.Unauthorized, "Explicit revoke must invalidate the successor credential");
    Check(Text(await a.Tool("message_status", new { message_id = Text(revokedWork, "messageId") }), "state") == "revoked",
        "Explicit revoke must cancel pending inbound work");
    await a.Tool("send", Send(successorIdentity.Id, "revoked-recipient", "synthetic denied message"), "unauthorized");
    Check((await fixture.Admin("routes")).GetArrayLength() == 0, "Revocation must remove the successor's remaining route");
    Stage(8, "Explicit session revocation invalidates authentication, cancels pending work and removes routes");

    await fixture.CrashBroker(); await a.Crash(); await b.Crash(); await successor.Crash();
    await fixture.StartBroker(); a = await fixture.Connect(aIdentity);
    Check(Flag(await a.Tool("message_status", new { message_id = firstId }), "processed")
        && Flag(await a.Tool("message_status", new { message_id = recoveryId }), "processed")
        && Flag(await a.Tool("message_status", new { message_id = transferId }), "processed"),
        "All acknowledged work must stay processed across another abrupt broker restart");
    Check(await fixture.Probe("/mcp", bIdentity.Token) == HttpStatusCode.Unauthorized
        && await fixture.Probe("/mcp", successorIdentity.Token) == HttpStatusCode.Unauthorized
        && (await fixture.Admin("routes")).GetArrayLength() == 0, "Predecessor closure, successor revocation and route denials must remain durable");
    var final = await fixture.Admin("status");
    Check(final.GetProperty("activeSessions").GetInt32() == 2 && final.GetProperty("revokedSessions").GetInt32() == 1
        && final.GetProperty("closedSessions").GetInt32() == 1
        && final.GetProperty("messages").GetProperty("processed").GetInt32() == 5
        && final.GetProperty("messages").GetProperty("revoked").GetInt32() == 1
        && final.GetProperty("activeSubscriptions").GetInt32() == 0, "CLI overview distinguishes one closed and one revoked session, five processed messages and one revoked message");
    Stage(9, $"Final abrupt restart and operator overview verified; {checks} assertions plus expected MCP error checks passed");
}
