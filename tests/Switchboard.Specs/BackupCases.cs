using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class BackupCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "backup: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var directory = Path.Combine(root, "backup-fixture"); Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "live.db"); var target = Path.Combine(directory, "snapshot.db");
        var clock = new FakeClock(DateTimeOffset.UtcNow); var queue = new QueueStore(source, clock);
        string Token(string id) => "synthetic-backup-credential-000000-" + id;
        using var holdWal = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString());
        holdWal.Open(); Execute(holdWal, "PRAGMA wal_autocheckpoint=0");
        using var walRead = holdWal.BeginTransaction(deferred: true);
        _ = Scalar(holdWal, "SELECT count(*) FROM sessions", walRead); // Pin an actual read snapshot, not merely an idle connection.
        foreach (var id in new[] { "a", "b" }) queue.RegisterSession(new(id, "synthetic", "backup", "/synthetic/backup", QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()));
        queue.SetRoute("a", "b", true);
        var protector = new SecretProtector(new byte[32]);
        queue.SaveVerifiedSubscription("b", "https://callbacks.example.com/backup", "whsec_" + Convert.ToBase64String(new byte[32]), clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(), protector);
        var leased = queue.Send("a", new("b", "leased", "synthetic leased source")); var lease = queue.ReadInbox("b").Single();
        var processed = queue.Send("a", new("b", "processed", "synthetic processed source")); var ack = queue.ReadInbox("b").Single(); queue.Acknowledge("b", processed.MessageId, ack.LeaseReceipt);
        var eventLease = queue.ClaimEvent(protector)!;
        Check(File.Exists(source + "-wal") && new FileInfo(source + "-wal").Length > 0, "fixture contains committed live WAL data before backup");
        var backup = queue.CreateBackup(target);
        Check(backup.Path == Path.GetFullPath(target) && backup.Bytes > 0 && backup.Sessions == 2 && backup.Messages == 2 && backup.EventRows == 2 && backup.RequiresQuarantinedRestore,
            "SQLite backup reports complete snapshot counts and a recovery requirement");
        Check(backup.Sha256 == Hash(target) && backup.CreatedAt == clock.GetUtcNow().ToUnixTimeSeconds(), "digest identifies the exact published standalone file");
        Check(QueueStore.InspectBackup(target, backup.Sha256.ToLowerInvariant()) == backup, "read-only inspection recovers a completed result without activating snapshot authority");
        Denied(() => QueueStore.InspectBackup(target, new string('0', 64)), "snapshot_digest_mismatch", "caller-pinned digest mismatch fails closed");
        Denied(() => QueueStore.InspectBackup(source), "invalid_snapshot", "live WAL data is not mistaken for a marked standalone snapshot");
        Check(!new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(target + suffix)), "published snapshot requires no sidecar files");
        using (var snapshot = ReadOnly(target))
        {
            Check(Scalar(snapshot, "PRAGMA quick_check") == "ok" && Scalar(snapshot, "PRAGMA journal_mode") == "delete", "snapshot opens independently with valid standalone integrity");
            Check(Scalar(snapshot, "SELECT state FROM messages WHERE id='" + leased.MessageId + "'") == "leased" &&
                Scalar(snapshot, "SELECT lease_receipt FROM messages WHERE id='" + leased.MessageId + "'") == lease.LeaseReceipt &&
                Scalar(snapshot, "SELECT state FROM messages WHERE id='" + processed.MessageId + "'") == "processed" &&
                Scalar(snapshot, "SELECT state FROM outbox WHERE id='" + eventLease.Id + "'") == "leased", "committed WAL snapshot preserves processing and event leases");
            Check(Scalar(snapshot, "SELECT format_version FROM switchboard_snapshot") == "1", "backup-only marker has an explicit format version");
        }
        if (!OperatingSystem.IsWindows())
            Check((File.GetUnixFileMode(target) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0,
                "new Unix backup is owner-only");
        Check(!JsonSerializer.Serialize(backup).Contains(Token("a"), StringComparison.Ordinal) && !JsonSerializer.Serialize(backup).Contains("synthetic leased source", StringComparison.Ordinal),
            "result exposes counts and digest without credentials or payloads");
        queue.Revoke("a"); Denied(() => queue.Authenticate(Token("a")), "unauthorized", "later live revocation remains effective");
        var beforeGuard = Hash(target);
        Denied(() => _ = new QueueStore(target), "snapshot_requires_recovery", "broker refuses historical authority in a marked snapshot");
        Check(Hash(target) == beforeGuard, "snapshot rejection does not mutate its bytes");
        Denied(() => _ = SwitchboardApp.Build([], new() { ["Switchboard:Database"] = target, ["Switchboard:EventsEnabled"] = "false" }),
            "snapshot_requires_recovery", "server rejects a snapshot before exposing an endpoint");
        Check(Scalar(holdWal, "SELECT count(*) FROM sqlite_schema WHERE name='switchboard_snapshot'", walRead) == "0", "backup marker never contaminates the live source");
        var reopened = new QueueStore(source, clock);
        Denied(() => reopened.Authenticate(Token("a")), "unauthorized", "ordinary live restart retains current revocation");

        var existing = Path.Combine(directory, "existing.txt"); File.WriteAllText(existing, "do not replace");
        Denied(() => queue.CreateBackup(existing), "backup_destination_exists", "existing file cannot be overwritten");
        Check(File.ReadAllText(existing) == "do not replace", "refused target remains unchanged");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            Denied(() => queue.CreateBackup(source + suffix), "invalid_backup_path", "live database or reserved sidecar is refused: " + suffix);
        var stale = Path.Combine(directory, "stale.db"); File.WriteAllText(stale + "-wal", "unrelated stale WAL");
        Denied(() => queue.CreateBackup(stale), "backup_destination_exists", "orphaned destination sidecar prevents publication");
        Check(!File.Exists(stale) && File.ReadAllText(stale + "-wal") == "unrelated stale WAL", "sidecar refusal creates no output and changes no existing file");
        Denied(() => queue.CreateBackup(Path.Combine(directory, "missing", "backup.db")), "invalid_backup_path", "operator directory must already exist");
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(directory, "dangling.db"); File.CreateSymbolicLink(link, Path.Combine(directory, "absent.db"));
            Denied(() => queue.CreateBackup(link), "backup_destination_exists", "dangling symlink is never overwritten");
            var alias = Path.Combine(directory, "directory-alias"); Directory.CreateSymbolicLink(alias, Path.GetFullPath(directory));
            Denied(() => queue.CreateBackup(Path.Combine(alias, "live.db-journal")), "invalid_backup_path", "directory alias cannot disguise an absent live SQLite sidecar");
            Check(!File.Exists(source + "-journal"), "sidecar alias refusal preserves live namespace");
        }
        var concurrent = Path.Combine(directory, "concurrent.db"); var results = new List<BackupResult>(); var refused = 0;
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            try { var value = queue.CreateBackup(concurrent); lock (results) results.Add(value); }
            catch (SwitchboardException error) when (error.Code is "backup_destination_exists" or "backup_failed") { Interlocked.Increment(ref refused); }
        })));
        var matching = results.Count == 1 && results[0].Sha256 == Hash(concurrent);
        Check(results.Count == 1 && refused == 1 && matching,
            $"concurrent publishers have one winner without overwrite (successful={results.Count}; refused={refused}; sole_hash_matches={matching})");
        var damagedPath = Path.Combine(directory, "damaged.db"); var damaged = new QueueStore(damagedPath, clock);
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = damagedPath, ForeignKeys = false }.ToString()))
        { raw.Open(); Execute(raw, "INSERT INTO outbox(id,subscription_id,message_id,body,next_attempt) VALUES('invalid','missing','missing','{}',0)"); }
        var invalidTarget = Path.Combine(directory, "invalid-snapshot.db");
        Denied(() => damaged.CreateBackup(invalidTarget), "backup_failed", "relationship corruption refuses snapshot publication");
        Check(!File.Exists(invalidTarget) && !Directory.EnumerateFiles(directory, ".switchboard-backup-*").Any(), "failed/competing backups clean their own partial files");
        var output = new StringWriter(); var errors = new StringWriter(); var cliTarget = Path.Combine(directory, "operator.db");
        Check(OperatorCli.Run([source, "backup", cliTarget], output, errors, clock: clock) == 0 &&
            JsonDocument.Parse(output.ToString()).RootElement.GetProperty("requiresQuarantinedRestore").GetBoolean(), "operator returns a checked backup-only result");
        output.GetStringBuilder().Clear(); errors.GetStringBuilder().Clear();
        Check(OperatorCli.Run([target, "backup-info", "--sha256", backup.Sha256], output, errors, clock: clock) == 0 &&
            JsonDocument.Parse(output.ToString()).RootElement.GetProperty("sha256").GetString() == backup.Sha256, "backup-info verifies snapshot data without live-store construction");
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Environment.GetEnvironmentVariable("DOTNET") ?? "dotnet";
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(QueueStore).Assembly.Location, "admin", target, "backup-info", "--sha256", backup.Sha256 }) start.ArgumentList.Add(argument);
        using (var child = Process.Start(start) ?? throw new Exception("Synthetic inspector did not start"))
        using (var processDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                var stdout = child.StandardOutput.ReadToEndAsync(processDeadline.Token); var stderr = child.StandardError.ReadToEndAsync(processDeadline.Token);
                await child.WaitForExitAsync(processDeadline.Token);
                Check(child.ExitCode == 0 && (await stderr).Length == 0 && JsonDocument.Parse(await stdout).RootElement.GetProperty("sha256").GetString() == backup.Sha256,
                    "fresh executable inspector initializes SQLite independently and verifies the stored digest");
            }
            finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        }
        output.GetStringBuilder().Clear(); errors.GetStringBuilder().Clear();
        Check(OperatorCli.Run([target, "overview"], output, errors, clock: clock) != 0 && errors.ToString().Contains("snapshot_requires_recovery", StringComparison.Ordinal),
            "ordinary operator startup also refuses snapshot activation");
    }

    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static SqliteConnection ReadOnly(string path)
    { var result = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); result.Open(); return result; }
    private static string? Scalar(SqliteConnection db, string sql, SqliteTransaction? transaction = null) { using var command = db.CreateCommand(); command.CommandText = sql; command.Transaction = transaction; return Convert.ToString(command.ExecuteScalar()); }
    private static void Execute(SqliteConnection db, string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
}
