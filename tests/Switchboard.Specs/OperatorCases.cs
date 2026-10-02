using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class OperatorCases
{
    public static void Run(Action<bool, string> check, string root)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        void Check(bool condition, string label) => check(condition, "operator: " + label);
        void Denied(Action action, string code, string label)
        {
            try { action(); } catch (SwitchboardException e) when (e.Code == code) { Check(true, label); return; }
            throw new Exception("Expected " + code + ": " + label);
        }
        string Token(string id) => "synthetic-operator-credential-" + id + new string('z', 32);
        SessionBinding Binding(string id) => new(id, "synthetic", "operator-project", "/synthetic/operator-workspace", QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddHours(2).ToUnixTimeSeconds());
        Denied(() => new QueueStore(":memory:", clock), "invalid_database", "durable broker rejects ephemeral SQLite mode");
        var database = Path.Combine(root, "operator-bootstrap.db");
        var store = new QueueStore(database, clock);
        if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(database) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) == 0,
            "new Unix database starts with owner-only access");
        var a = Binding("a"); var b = Binding("b");
        var policy = new OperatorPolicy([a, b], [new("a", "b")], []);
        Check(store.Bootstrap(policy) && store.ListSessions().Count == 2 && store.ListRoutes().Count == 1, "atomic first bootstrap establishes explicit registry and route");
        store.SetRoute("a", "b", false);
        store = new(database, clock);
        Check(!store.Bootstrap(policy) && store.ListRoutes().Count == 0, "restart/bootstrap never regrants a denied route");
        Denied(() => store.Send("a", new("b", "denied-after-bootstrap", "body")), "route_denied", "denial survives reopening registry");
        var directory = JsonSerializer.Serialize(store.ListSessions());
        Check(!directory.Contains(Token("a")) && !directory.Contains(a.TokenHash), "operator session directory omits credentials and their hashes");
        var invalid = new QueueStore(Path.Combine(root, "operator-bad-bootstrap.db"), clock);
        Denied(() => invalid.Bootstrap(new([a, b], [new("a", "missing")], [])), "unauthorized", "invalid bootstrap route fails");
        Check(!invalid.HasSessions() && invalid.ListRoutes().Count == 0, "failed bootstrap rolls back every session and grant");
        Denied(() => invalid.Bootstrap(new([a, b with { TokenHash = a.TokenHash }], [], [])), "credential_reused", "shared credential cannot register multiple identities");
        Check(!invalid.HasSessions(), "duplicate credential rollback leaves empty registry");
        Denied(() => invalid.Bootstrap(new([a], [], ["missing"])), "invalid_policy", "unknown bootstrap revocation fails closed");
        Check(!invalid.HasSessions(), "invalid revocation rolls back new bootstrap bindings");
        clock.Advance(TimeSpan.FromHours(3));
        store.RegisterSession(a);
        Check(store.ListSessions().All(s => s.Status == "expired"), "idempotent expired binding import does not reactivate sessions");
        Denied(() => store.Authenticate(Token("a")), "unauthorized", "expired credential stays inactive after repeated registration");

        var queuePath = Path.Combine(root, "operator-requeue.db");
        var limits = new QueueLimits(MaxProcessingAttempts: 1, InboxCapacity: 1);
        var queue = new QueueStore(queuePath, clock, limits);
        queue.RegisterSession(Binding("sender")); queue.RegisterSession(Binding("receiver")); queue.SetRoute("sender", "receiver", true);
        var secret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray());
        var protector = new SecretProtector(Enumerable.Repeat((byte)4, 32).ToArray());
        queue.SaveVerifiedSubscription("receiver", "https://callbacks.example.com/operator", secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
        var message = queue.Send("sender", new("receiver", "operator-retry", "private inspection body"));
        var firstEvent = queue.ClaimEvent(protector)!; queue.CompleteEvent(firstEvent, new(true, false, 202));
        queue.ReadInbox("receiver"); clock.Advance(TimeSpan.FromSeconds(61)); queue.ReadInbox("receiver");
        var hidden = queue.InspectMessages("receiver", "dead").Single();
        Check(hidden.Body is null && hidden.DeliveryAttempts == 1, "dead-letter diagnostics hide content by default and report cumulative attempts");
        Check(queue.InspectMessages("receiver", "dead", includeBody: true).Single().Body == "private inspection body", "body inspection is explicit");
        queue.SetRoute("sender", "receiver", false);
        Check(queue.InspectMessages("receiver", "dead").Single().BlockedBy == "route_denied", "diagnostics identify policy-held work");
        Denied(() => queue.RequeueDeadLetter(message.MessageId), "route_denied", "operator requeue still enforces current route");
        queue.SetRoute("sender", "receiver", true);
        using (var db = new SqliteConnection($"Data Source={queuePath}"))
        { db.Open(); LegacyCapacityFixture.Remove(db); using var command = db.CreateCommand(); command.CommandText = "ALTER TABLE messages DROP COLUMN delivery_attempts"; command.ExecuteNonQuery(); }
        queue = new(queuePath, clock, limits);
        Check(queue.Status("sender", message.MessageId).DeliveryAttempts == 1, "legacy migration preserves pre-upgrade delivery count");
        queue.RequeueDeadLetter(message.MessageId);
        var pending = queue.InspectMessages("receiver", "pending").Single();
        Check(pending.DeliveryAttempts == 1 && pending.CurrentBudgetAttempts == 0 && pending.ExpiresAt == hidden.ExpiresAt, "explicit requeue resets only retry budget and preserves original expiry");
        var nextEvent = queue.ClaimEvent(protector)!;
        Check(nextEvent.Id != firstEvent.Id && nextEvent.MessageId == message.MessageId, "requeue creates a fresh wake-up while preserving logical message identity");
        queue.CompleteEvent(firstEvent, new(false, false, 410));
        Check(queue.EventState(nextEvent.Id) == "leased", "old wake-up completion cannot alter reissued event");
        var processing = queue.ReadInbox("receiver").Single();
        Check(processing.MessageId == message.MessageId && processing.Attempt == 2, "requeued message keeps idempotency key and cumulative delivery attempt");
        queue.Acknowledge("receiver", message.MessageId, processing.LeaseReceipt);
        Check(queue.Status("sender", message.MessageId).DeliveryAttempts == 2, "processing status retains cumulative attempts across operator recovery");
        Denied(() => queue.RequeueDeadLetter(message.MessageId), "not_retryable", "processed work cannot be requeued");
        var expired = queue.Send("sender", new("receiver", "expired-dead", "expiry", TtlSeconds: 120));
        queue.ReadInbox("receiver"); clock.Advance(TimeSpan.FromSeconds(61)); queue.ReadInbox("receiver"); clock.Advance(TimeSpan.FromSeconds(61));
        Denied(() => queue.RequeueDeadLetter(expired.MessageId), "not_retryable", "operator cannot silently extend expired work");
        var capacity = queue.Send("sender", new("receiver", "capacity-dead", "capacity")); queue.ReadInbox("receiver"); clock.Advance(TimeSpan.FromSeconds(61)); queue.ReadInbox("receiver");
        queue.Send("sender", new("receiver", "capacity-live", "occupies slot"));
        Denied(() => queue.RequeueDeadLetter(capacity.MessageId), "backpressure", "operator recovery honors queue capacity");
        var overview = queue.Overview(); Check(overview.ActiveSessions == 2 && overview.Messages.GetValueOrDefault("dead") >= 1, "status summarizes current sessions and durable queue states");

        var pagingClock = new FakeClock(DateTimeOffset.UtcNow);
        var paging = new QueueStore(Path.Combine(root, "operator-paging.db"), pagingClock, new(MaxProcessingAttempts: 1, LeaseSeconds: 1, MaxSendsPerMinute: 1000));
        paging.RegisterSession(Binding("page-sender") with { ExpiresAt = pagingClock.GetUtcNow().AddHours(1).ToUnixTimeSeconds() });
        paging.RegisterSession(Binding("page-receiver") with { ExpiresAt = pagingClock.GetUtcNow().AddHours(1).ToUnixTimeSeconds() });
        paging.SetRoute("page-sender", "page-receiver", true);
        for (var i = 0; i < 125; i++)
        {
            paging.Send("page-sender", new("page-receiver", "page-" + i, "page body")); paging.ReadInbox("page-receiver");
            pagingClock.Advance(TimeSpan.FromSeconds(2)); paging.InspectMessages(state: "dead", limit: 1); pagingClock.Advance(TimeSpan.FromSeconds(-2));
        }
        var firstPage = paging.InspectMessages("page-receiver", "dead", 100);
        var nextPage = paging.InspectMessages("page-receiver", "dead", 100, beforeMessageId: firstPage[^1].MessageId);
        Check(firstPage.Count == 100 && nextPage.Count == 25 && firstPage.Concat(nextPage).Select(m => m.MessageId).Distinct().Count() == 125,
            "cursor reaches older dead letters even when occurrence times are tied");
        Check(paging.InspectMessages(messageId: nextPage[^1].MessageId).Single().MessageId == nextPage[^1].MessageId, "exact lookup reaches any retained message ID");
        Denied(() => paging.InspectMessages(beforeMessageId: "unknown-cursor"), "invalid_argument", "invalid diagnostic cursor fails explicitly");
        Denied(() => paging.InspectMessages(messageId: firstPage[0].MessageId, beforeMessageId: firstPage[0].MessageId), "invalid_argument", "ambiguous exact-and-cursor inspection rejected");

        var cliDb = Path.Combine(root, "operator-cli", "state.db");
        var stdout = new StringWriter(); var stderr = new StringWriter();
        int Cli(params string[] args) { stdout.GetStringBuilder().Clear(); stderr.GetStringBuilder().Clear(); return OperatorCli.Run(args, stdout, stderr, name => name == "SYNTHETIC_SESSION" ? Token("cli") : null, clock); }
        Check(Cli("--help") == 0 && stdout.ToString().Contains("register"), "CLI exposes a discoverable operator workflow");
        var missingDb = Path.Combine(root, "typo-not-created.db");
        Check(Cli(missingDb, "status") == 1 && !File.Exists(missingDb), "diagnostic typo does not create an empty database");
        Check(Cli(cliDb, "init") == 0, "CLI initializes storage without granting access");
        Check(Cli(cliDb, "register", "--id", "cli-a", "--harness", "synthetic", "--project", "cli-project", "--workspace", "/synthetic/cli", "--token-env", "SYNTHETIC_SESSION") == 0,
            "CLI registers an operator-attested session from an existing environment credential");
        Check(!stdout.ToString().Contains(Token("cli")) && !stdout.ToString().Contains(QueueStore.HashToken(Token("cli"))), "registration output never prints credential or hash");
        Check(Cli(cliDb, "register", "--id", "cli-b", "--harness", "synthetic", "--project", "cli-project", "--workspace", "/synthetic/cli", "--token-hash", QueueStore.HashToken(Token("cli-b")), "--ttl-minutes", "15") == 0,
            "CLI also accepts an operator-provided credential hash");
        Check(Cli(cliDb, "route", "cli-a", "cli-b", "allow") == 0 && Cli(cliDb, "routes") == 0 && stdout.ToString().Contains("cli-b"), "CLI grants and lists an exact route");
        Check(Cli(cliDb, "sessions") == 0 && JsonDocument.Parse(stdout.ToString()).RootElement.GetArrayLength() == 2, "CLI lists registered session metadata");
        Check(Cli(cliDb, "messages", "--state", "unknown") == 1 && stderr.ToString().Contains("invalid_argument"), "CLI rejects unknown inspection filters");
        Check(Cli(cliDb, "register", "--id", "missing-env", "--harness", "synthetic", "--project", "cli-project", "--workspace", "/synthetic/cli", "--token-env", "MISSING") == 1 && stderr.ToString().Contains("credential_unavailable"), "missing credential fails before a new grant");
        Check(Cli(cliDb, "revoke", "typo-session") == 1 && stderr.ToString().Contains("not_found"), "CLI does not report a mistyped session as revoked");
        Check(Cli(cliDb, "revoke", "cli-b") == 0 && Cli(cliDb, "status") == 0 && stdout.ToString().Contains("revokedSessions"), "CLI revocation and diagnostics complete the lifecycle");
    }
}
