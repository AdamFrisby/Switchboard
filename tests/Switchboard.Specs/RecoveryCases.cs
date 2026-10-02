using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class RecoveryCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "recovery: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var directory = Path.Combine(root, "recovery-fixture"); Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "live.db"); var snapshot = Path.Combine(directory, "snapshot.db"); var target = Path.Combine(directory, "recovered.db");
        var clock = new FakeClock(DateTimeOffset.UtcNow); var queue = new QueueStore(source, clock);
        string Token(string id) => "synthetic-recovery-credential-000000-" + id;
        long Expiry() => clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        long Revision() => queue.PolicyStatus().Revision;
        foreach (var id in new[] { "a", "b", "manager" })
        {
            queue.RegisterSession(new(id, "synthetic", "recovery", "/synthetic/" + id, QueueStore.HashToken(Token(id)), Expiry()));
            queue.PutWorkerProfile(new(id, "synthetic", "recovery", "/synthetic/" + id), Revision());
            queue.BindWorkerSession(id, id, Revision());
        }
        queue.SetProfileCeiling("a", "b", true, Revision());
        queue.CreateManagerScope(new("scope", "manager", "synthetic-owner-manager", "a", ["b"], Expiry()), Revision());
        var approved = queue.RequestConnections(new("approved", "a", ["b"], Expiry(), Revision()));
        queue.DecideConnection(approved.Id, approved.Fingerprint, approved.PolicyRevision, true, "manager", "scope");
        queue.RequestConnections(new("pending", "a", ["b"], Expiry(), Revision()));
        queue.SetRoute("b", "a", true);
        var protector = new SecretProtector(new byte[32]);
        foreach (var id in new[] { "a", "b" }) queue.SaveVerifiedSubscription(id, "https://callbacks.example.com/" + id,
            "whsec_" + Convert.ToBase64String(new byte[32]), Expiry(), protector);
        var processed = queue.Send("a", new("b", "processed", "synthetic processed body"));
        var processedLease = queue.ReadInbox("b").Single(); queue.Acknowledge("b", processed.MessageId, processedLease.LeaseReceipt);
        var leased = queue.Send("a", new("b", "leased", "synthetic leased body")); var lease = queue.ReadInbox("b").Single();
        var pending = queue.Send("b", new("a", "pending", "synthetic pending body"));
        var dead = queue.Send("b", new("a", "dead", "synthetic dead body"));
        Execute(source, "UPDATE messages SET state='dead' WHERE dedupe_key='dead'");
        _ = queue.ClaimEvent(protector);
        queue.CloseSession("manager");
        var originalFingerprint = Scalar(source, "SELECT fingerprint FROM messages WHERE dedupe_key='leased'");
        var originalDeadline = Scalar(source, "SELECT expires_at FROM messages WHERE dedupe_key='leased'");
        var backup = queue.CreateBackup(snapshot); var originalBytes = Hash(snapshot);
        queue.Revoke("a"); // The selected snapshot predates a real authority change in this fixture.
        var result = QueueStore.RestoreQuarantined(snapshot, target, backup.Sha256.ToLowerInvariant(), clock);
        Check(result.SourceSha256 == backup.Sha256 && result.Sha256 == Hash(target) && result.RequiresFreshRegistration &&
            result.RetainedSessions == 3 && result.RetainedMessages == 4 && result.RetainedEventRows == 4, "new checked artifact reports retained data and fresh-registration requirement");
        Check(Hash(snapshot) == originalBytes, "capture and recovery leave the selected snapshot bytes untouched");
        var recovered = new QueueStore(target, clock);
        Check(recovered.RegistryConfigured() && recovered.ListSessions().All(x => x.Status == "revoked") && recovered.ListRoutes().Count == 0,
            "normal opening has no historical credentials or owner/managed routes");
        foreach (var id in new[] { "a", "b", "manager" }) Denied(() => recovered.Authenticate(Token(id)), "unauthorized", "snapshot credential cannot authenticate: " + id);
        Check(recovered.PolicyStatus().Profiles.All(x => !x.Enabled) && recovered.PolicyStatus().Ceilings.Count == 0 && recovered.PolicyStatus().ManagedRoutes == 0,
            "profile and reusable connection authority is disabled");
        Check(recovered.ListConnectionRequests().All(x => x.State == "revoked") && Scalar(target, "SELECT count(*) FROM manager_scopes WHERE revoked<>1") == "0",
            "pending and approved decisions cannot silently regrant authority");
        Check(recovered.InspectMessages(limit: 100).Count(x => x.State == "revoked") == 3 &&
            recovered.InspectMessages(messageId: processed.MessageId).Single().State == "processed", "pending, leased and dead work becomes inspection-only while completed records remain completed");
        Check(Scalar(target, "SELECT fingerprint FROM messages WHERE dedupe_key='leased'") == originalFingerprint &&
            Scalar(target, "SELECT expires_at FROM messages WHERE dedupe_key='leased'") == originalDeadline &&
            recovered.InspectMessages(messageId: leased.MessageId, includeBody: true).Single().Body == "synthetic leased body", "immutable payload, fingerprint, provenance and original deadline survive for deliberate recovery decisions");
        Check(Scalar(target, "SELECT count(*) FROM messages WHERE lease_receipt IS NOT NULL OR lease_until IS NOT NULL") == "0" &&
            Scalar(target, "SELECT count(*) FROM outbox WHERE lease_receipt IS NOT NULL OR lease_until IS NOT NULL") == "0", "both old lease domains are cleared");
        Check(recovered.ClaimEvent(protector) is null && Scalar(target, "SELECT count(*) FROM subscriptions WHERE active<>0 OR secret<>'' OR previous_secret IS NOT NULL") == "0",
            "restored callbacks cannot dispatch even with the old encryption key");
        Check(recovered.RecoveryInfo() == new RecoveryReceipt(result.RecoveryId, backup.Sha256, clock.GetUtcNow().ToUnixTimeSeconds()) &&
            Scalar(target, "SELECT detail FROM audit WHERE action='operator.quarantined_restore'") == backup.Sha256,
            "recovery is audit-bound to the captured digest without source content");
        Denied(() => recovered.ReadInbox("b"), "unauthorized", "old recipient cannot consume recovered work");
        Denied(() => recovered.Acknowledge("b", leased.MessageId, lease.LeaseReceipt), "unauthorized", "old receipt cannot acknowledge against revoked identity");
        Denied(() => recovered.RequeueDeadLetter(dead.MessageId), "not_retryable", "operator requeue cannot revive quarantined dead work");
        recovered.RegisterSession(new("fresh", "synthetic", "recovery", "/synthetic/fresh", QueueStore.HashToken(Token("fresh")), Expiry()));
        Denied(() => recovered.Handover("b", "fresh"), "unauthorized", "normal successor handover cannot rehabilitate revoked historical identity");
        Denied(() => recovered.SetRoute("a", "fresh", true), "unauthorized", "owner route edit cannot make a restored sender valid");
        Denied(() => recovered.RegisterSession(new("stolen", "synthetic", "recovery", "/synthetic/new", QueueStore.HashToken(Token("a")), Expiry())),
            "credential_reused", "preserved credential tombstones deny known old tokens under fresh IDs");
        Check(recovered.ReadInbox("fresh").Count == 0, "fresh identity receives none of the historical pending work");
        var replay = new QueueStore(target, clock);
        Check(replay.ListSessions().Count(x => x.Status == "revoked") == 3 && replay.ClaimEvent(protector) is null, "restart keeps quarantine terminal");
        clock.Advance(TimeSpan.FromDays(-1));
        Denied(() => replay.Authenticate(Token("a")), "unauthorized", "clock rollback cannot reactivate snapshot authority");
        clock.Advance(TimeSpan.FromDays(1));
        Denied(() => queue.Authenticate(Token("a")), "unauthorized", "original live database retains its later revocation");
        if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(target) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0,
            "new recovery output is owner-only on Unix");
        Check(!JsonSerializer.Serialize(result).Contains("synthetic leased body", StringComparison.Ordinal) && !JsonSerializer.Serialize(result).Contains(Token("a"), StringComparison.Ordinal),
            "recovery output contains no source or credential material");

        var empty = new QueueStore(Path.Combine(directory, "empty.db"), clock);
        var emptySnapshot = Path.Combine(directory, "empty-snapshot.db"); empty.CreateBackup(emptySnapshot);
        LegacyCapacityFixture.Remove(emptySnapshot);
        Execute(emptySnapshot, "DROP TABLE recovery_control"); // Exact previous snapshot format remains supported.
        var emptyTarget = Path.Combine(directory, "empty-recovered.db");
        QueueStore.RestoreQuarantined(emptySnapshot, emptyTarget, Hash(emptySnapshot), clock);
        var emptyRecovered = new QueueStore(emptyTarget, clock);
        Check(!emptyRecovered.HasSessions() && emptyRecovered.RegistryConfigured(), "previous-format empty snapshot acquires durable bootstrap fence");
        var oldPolicy = new OperatorPolicy([new("old-policy-session", "synthetic", "recovery", "/synthetic/old", QueueStore.HashToken(Token("old-policy")), Expiry())], [], null);
        Check(!emptyRecovered.Bootstrap(oldPolicy) && !new QueueStore(emptyTarget, clock).HasSessions(), "atomic bootstrap refuses an empty recovered registry across restart");
        await using (var app = SwitchboardApp.Build([], new() { ["Switchboard:Database"] = emptyTarget, ["Switchboard:EventsEnabled"] = "false", ["Switchboard:Policy"] = Path.Combine(directory, "nonexistent-old-policy.json") }))
            Check(!emptyRecovered.HasSessions(), "server skips old policy file entirely after empty recovery");
        var output = new StringWriter(); var errors = new StringWriter();
        Check(OperatorCli.Run([target, "recovery-info"], output, errors, clock: clock) == 0 &&
            JsonDocument.Parse(output.ToString()).RootElement.GetProperty("recovery").GetProperty("sourceSha256").GetString() == backup.Sha256,
            "operator can recover a lost command result from durable count-free identity metadata");
        output.GetStringBuilder().Clear(); errors.GetStringBuilder().Clear();
        Check(OperatorCli.Run([emptyTarget, "bootstrap", "never-read.json"], output, errors, clock: clock) != 0 && errors.ToString().Contains("already_initialized", StringComparison.Ordinal),
            "CLI refuses old-policy bootstrap before reading it");
        var againSnapshot = Path.Combine(directory, "second-backup.db"); emptyRecovered.CreateBackup(againSnapshot);
        var again = Path.Combine(directory, "second-recovered.db"); QueueStore.RestoreQuarantined(againSnapshot, again, Hash(againSnapshot), clock);
        Check(new QueueStore(again, clock).RegistryConfigured() && !new QueueStore(again, clock).Bootstrap(oldPolicy), "backup and second recovery preserve the empty-registry fence");

        var refusedTarget = Path.Combine(directory, "refused.db");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, refusedTarget, new string('0', 64), clock), "snapshot_digest_mismatch", "wrong expected digest cannot publish recovery");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, refusedTarget, "", clock), "invalid_argument", "saved digest is mandatory");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, target, backup.Sha256, clock), "backup_destination_exists", "existing recovered database is never overwritten");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, snapshot, backup.Sha256, clock), "backup_destination_exists", "snapshot can never be its own recovery output");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, source + "-journal", backup.Sha256, clock), "invalid_recovery_path", "reserved SQLite sidecar cannot become recovery output");
        File.WriteAllText(refusedTarget + "-wal", "unrelated sidecar");
        Denied(() => QueueStore.RestoreQuarantined(snapshot, refusedTarget, backup.Sha256, clock), "backup_destination_exists", "orphaned output sidecar fails closed");
        Check(File.ReadAllText(refusedTarget + "-wal") == "unrelated sidecar" && !File.Exists(refusedTarget), "sidecar refusal changes nothing");
        foreach (var (name, sql, code) in new[] {
            ("unknown-table", "CREATE TABLE unreviewed(id INTEGER)", "unsupported_snapshot_schema"),
            ("unknown-column", "ALTER TABLE sessions ADD COLUMN unreviewed TEXT", "unsupported_snapshot_schema"),
            ("trigger", "CREATE TRIGGER reactivate AFTER UPDATE ON sessions BEGIN UPDATE sessions SET revoked=0; END", "unsupported_snapshot_schema"),
            ("format", "UPDATE switchboard_snapshot SET format_version=2", "invalid_snapshot"),
            ("relationships", "INSERT INTO routes VALUES('missing','missing')", "invalid_snapshot"),
            ("transaction-abort", "CREATE UNIQUE INDEX abort_restore ON sessions(revoked) WHERE revoked=1", "recovery_failed") })
        {
            var invalid = Path.Combine(directory, name + ".db"); File.Copy(snapshot, invalid); Execute(invalid, sql);
            var hash = Hash(invalid); var invalidOutput = Path.Combine(directory, name + "-output.db");
            Denied(() => QueueStore.RestoreQuarantined(invalid, invalidOutput, hash, clock), code, "invalid or unsupported snapshot is refused: " + name);
            Check(!File.Exists(invalidOutput) && Hash(invalid) == hash, "failed recovery leaves source and final namespace unchanged: " + name);
        }
        var concurrent = Path.Combine(directory, "concurrent.db"); var winners = 0; var losers = 0;
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            try { QueueStore.RestoreQuarantined(snapshot, concurrent, backup.Sha256, clock); Interlocked.Increment(ref winners); }
            catch (SwitchboardException error) when (error.Code is "backup_destination_exists" or "recovery_failed") { Interlocked.Increment(ref losers); }
        })));
        Check(winners == 1 && losers == 1 && new QueueStore(concurrent, clock).ListSessions().All(x => x.Status == "revoked"), "concurrent recovery publication has one fully quarantined winner");
        Check(!Directory.EnumerateFiles(directory, ".switchboard-recovery-*").Any(), "success and failure clean only owned private staging files");

        var processTarget = Path.Combine(directory, "process-recovered.db");
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Environment.GetEnvironmentVariable("DOTNET") ?? "dotnet";
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(QueueStore).Assembly.Location, "admin", snapshot, "restore-quarantined", processTarget, "--sha256", backup.Sha256 }) start.ArgumentList.Add(argument);
        using (var child = Process.Start(start) ?? throw new Exception("Synthetic recovery did not start"))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                var stdout = child.StandardOutput.ReadToEndAsync(deadline.Token); var stderr = child.StandardError.ReadToEndAsync(deadline.Token);
                await child.WaitForExitAsync(deadline.Token);
                Check(child.ExitCode == 0 && (await stderr).Length == 0 && JsonDocument.Parse(await stdout).RootElement.GetProperty("requiresFreshRegistration").GetBoolean(),
                    "fresh executable restore works from digest-pinned artifact without initializing it as live source");
                Check(new QueueStore(processTarget, clock).ListSessions().All(x => x.Status == "revoked"), "actual CLI output is independently readable and fully quarantined");
            }
            finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        }
    }

    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static string? Scalar(string path, string sql)
    { using var db = Open(path); using var command = db.CreateCommand(); command.CommandText = sql; return Convert.ToString(command.ExecuteScalar()); }
    private static void Execute(string path, string sql)
    { using var db = Open(path); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
    private static SqliteConnection Open(string path)
    { var result = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = false }.ToString()); result.Open(); return result; }
}
