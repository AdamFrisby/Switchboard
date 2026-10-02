using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

/// <summary>Disposable, child-process-only faults. No production hooks, mount, shared disk fill,
/// provider or network. A SQLite page ceiling is distinct from actual filesystem ENOSPC.</summary>
internal static class StorageFailureCases
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) return;
        void Check(bool value, string label) => check(value, "storage failure: " + label);
        var directory = Path.Combine(root, "storage-failures"); Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "live.db"); var queue = new QueueStore(database);
        var expiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        foreach (var id in new[] { "a", "b" }) queue.RegisterSession(new(id, "synthetic", "storage-test", "/synthetic/storage-test",
            QueueStore.HashToken("synthetic-storage-failure-" + id + new string('x', 24)), expiry));
        queue.SetRoute("a", "b", true);
        var protector = new SecretProtector(new byte[32]);
        queue.SaveVerifiedSubscription("b", "https://synthetic.invalid/never-contacted", "whsec_" + Convert.ToBase64String(new byte[32]),
            expiry, protector);
        var existing = queue.Send("a", new("b", "existing", "retained before storage fault"));
        var full = await RunChild("send-full", database, "unused", Path.Combine(directory, "unused-marker"));
        Check(full.GetProperty("code").GetString() == "sqlite_full" && full.GetProperty("sqliteCode").GetInt32() == 13,
            "actual SQLite page ceiling returns SQLITE_FULL without filling filesystem");
        Check(full.GetProperty("before").GetString() == full.GetProperty("after").GetString(),
            "failed send rolls back message, outbox, audit and capacity charges together");
        var failedKey = full.GetProperty("failedKey").GetString()!;
        Check(Scalar(database, "SELECT count(*) FROM messages WHERE dedupe_key='" + failedKey + "'") == 0,
            "failed transaction leaves no dedupe tombstone claiming acceptance");
        queue = new QueueStore(database);
        var retry = new SendRequest("b", failedKey, new string('x', 16384), TtlSeconds: 3600,
            ExpiresAt: full.GetProperty("expiresAt").GetInt64());
        var accepted = queue.Send("a", retry);
        Check(queue.Send("a", retry).MessageId == accepted.MessageId && queue.Status("a", existing.MessageId).State == "pending",
            "after removing the disposable fault, exact frozen retry accepts once and old work survives");
        Check(Text(database, "PRAGMA quick_check") == "ok" && Scalar(database, "SELECT count(*) FROM pragma_foreign_key_check") == 0,
            "reopened storage passes integrity and foreign-key checks after SQLITE_FULL");

        var snapshot = Path.Combine(directory, "snapshot.db"); var backup = queue.CreateBackup(snapshot);
        var bufferedSnapshot = Path.Combine(directory, "buffered-snapshot.db"); File.Copy(snapshot, bufferedSnapshot);
        Execute(bufferedSnapshot, "PRAGMA page_size=512; VACUUM");
        for (var padding = 0; padding < 512; padding++)
        {
            var length = new FileInfo(bufferedSnapshot).Length; var tail = length % (128 * 1024);
            if (length > 128 * 1024 && tail is > 0 and < 4096) break;
            Execute(bufferedSnapshot, "INSERT INTO audit(at,action,subject,detail) VALUES(1,'synthetic.padding','fixture','" + new string('x', 512) + "')");
        }
        var tailBytes = new FileInfo(bufferedSnapshot).Length % (128 * 1024);
        Check(tailBytes is > 0 and < 4096 && QueueStore.InspectBackup(bufferedSnapshot, Hash(bufferedSnapshot)).RequiresQuarantinedRestore,
            "valid512-byte-page snapshot has a final buffered capture chunk below4KiB");
        foreach (var op in new[] { "backup-io", "recovery-io", "recovery-buffered-io" })
        {
            var target = Path.Combine(directory, op + ".db"); var input = op == "backup-io" ? database : op == "recovery-buffered-io" ? bufferedSnapshot : snapshot;
            var sourceHash = Hash(input); var result = await RunChild(op, input, target, Path.Combine(directory, "io-probe"));
            Check(result.GetProperty("code").GetString() == (op == "backup-io" ? "backup_failed" : "recovery_failed")
                && result.GetProperty("probe").GetString() is "IOException" or "ArgumentOutOfRangeException", op + " reports bounded failure after a real process file-size write refusal");
            Check(!File.Exists(target) && Hash(input) == sourceHash, op + " publishes no destination and preserves original input bytes");
            Check(!Directory.EnumerateFiles(directory, ".switchboard-*.partial").Any(), op + " cleans only its failed private staging file");
            if (op == "backup-io") Check(queue.CreateBackup(target).RequiresQuarantinedRestore, "same unused backup destination can recover after transient write failure");
            else Check(QueueStore.RestoreQuarantined(input, target, sourceHash).RequiresFreshRegistration
                && new QueueStore(target).ListSessions().All(x => x.Status == "revoked"), "recovery retry publishes only fully quarantined authority");
        }

        foreach (var op in new[] { "backup-pause", "recovery-pause" })
        {
            var target = Path.Combine(directory, op + ".db"); var input = op == "backup-pause" ? database : snapshot;
            var sourceHash = Hash(input); var marker = Path.Combine(directory, op + ".marker");
            var before = Directory.GetFiles(directory, ".switchboard-*.partial").ToHashSet(StringComparer.Ordinal);
            await InterruptChild(op, input, target, marker);
            var abandoned = Directory.GetFiles(directory, ".switchboard-*.partial").Where(x => !before.Contains(x)).ToArray();
            Check(!File.Exists(target) && Hash(input) == sourceHash, op + " process death preserves source and leaves final name absent");
            Check(abandoned.Length == 1, op + " exposes one explicit orphan private stage for operator inspection");
            if (op == "recovery-pause")
                Check(Scalar(abandoned[0], "SELECT count(*) FROM switchboard_snapshot") == 1
                    && Scalar(abandoned[0], "SELECT count(*) FROM sessions WHERE revoked=0") == 2,
                    "killed quarantine rolls back its partial revocation and retains the snapshot startup fence");
            if (op == "backup-pause") queue.CreateBackup(target);
            else QueueStore.RestoreQuarantined(snapshot, target, backup.Sha256);
            Check(File.Exists(target) && abandoned.All(File.Exists), op + " fresh attempt publishes new stage without adopting or deleting the old orphan");
        }

        var legacy = Path.Combine(directory, "legacy.db"); queue.CreateBackup(legacy);
        Execute(legacy, "DROP TABLE switchboard_snapshot"); LegacyCapacityFixture.Remove(legacy);
        Execute(legacy, "ALTER TABLE messages DROP COLUMN delivery_attempts");
        var legacyMessages = Scalar(legacy, "SELECT count(*) FROM messages");
        await InterruptChild("migration-pause", legacy, "unused", Path.Combine(directory, "migration.marker"));
        Check(Scalar(legacy, "SELECT count(*) FROM pragma_table_info('messages') WHERE name='delivery_attempts'") == 0
            && Scalar(legacy, "SELECT count(*) FROM messages") == legacyMessages, "killed migration rolls back the already-added column and preserves old messages");
        var upgraded = new QueueStore(legacy);
        Check(Scalar(legacy, "SELECT count(*) FROM pragma_table_info('messages') WHERE name='delivery_attempts'") == 1
            && upgraded.Status("a", existing.MessageId).State == "pending" && Text(legacy, "PRAGMA quick_check") == "ok",
            "fresh startup completes interrupted migration without re-registering or losing accepted work");

        foreach (var op in new[] { "publication-before", "publication-after" })
        {
            var stage = Path.Combine(directory, op + ".stage"); var target = Path.Combine(directory, op + ".published");
            File.WriteAllText(stage, "complete immutable synthetic bytes"); var digest = Hash(stage);
            await InterruptChild(op, stage, target, Path.Combine(directory, op + ".marker"));
            Check(File.Exists(stage) && (op == "publication-before" ? !File.Exists(target) : File.Exists(target) && Hash(target) == digest),
                op + " process interruption leaves either no final name or the exact complete published inode");
            if (op == "publication-before") NewFilePublication.Publish(stage, target);
            else { try { NewFilePublication.Publish(stage, target); throw new Exception("Unexpected overwrite"); } catch (IOException) { } }
            Check(Hash(target) == digest, op + " reconciliation never replaces the existing successful publication");
        }
    }

    internal static void Child(string op, string input, string output, string marker)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        SQLitePCL.Batteries_V2.Init();
        if (op.StartsWith("publication-", StringComparison.Ordinal))
        { if (op == "publication-after") NewFilePublication.Publish(input, output); Pause(marker); return; }
        if (op == "send-full")
        {
            var q = new QueueStore(input); var pages = Scalar(input, "PRAGMA page_count");
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
            using var fault = new ConnectionFault(input, "PRAGMA max_page_count=" + pages, null, marker);
            for (var attempt = 0; attempt < 32; attempt++)
            {
                var before = State(input); var key = "full-" + attempt;
                try { q.Send("a", new("b", key, new string('x', 16384), TtlSeconds: 3600, ExpiresAt: expiresAt)); }
                catch (SqliteException error) when (error.SqliteErrorCode == 13)
                { Console.WriteLine(JsonSerializer.Serialize(new { code = "sqlite_full", sqliteCode = error.SqliteErrorCode, failedKey = key, expiresAt, before, after = State(input) })); return; }
            }
            throw new Exception("Page ceiling did not refuse a bounded write");
        }
        if (op is "backup-io" or "recovery-io" or "recovery-buffered-io")
        {
            var q = op == "backup-io" ? new QueueStore(input) : null; var digest = Hash(input);
            var cap = op == "recovery-buffered-io" ? (ulong)new FileInfo(input).Length - 512 : 4096UL;
            LimitWrites(cap); var probe = "no_error";
            try { File.WriteAllBytes(marker, new byte[checked((int)cap + 512)]); } catch (Exception error) when (error is IOException or ArgumentOutOfRangeException) { probe = error.GetType().Name; }
            finally { File.Delete(marker); }
            try { if (q is not null) q.CreateBackup(output); else QueueStore.RestoreQuarantined(input, output, digest); }
            catch (SwitchboardException error) { Console.WriteLine(JsonSerializer.Serialize(new { code = error.Code, probe })); return; }
            throw new Exception("File-size cap did not refuse publication");
        }
        var needle = op switch { "backup-pause" => "CREATE TABLE switchboard_snapshot", "recovery-pause" => "DELETE FROM managed_routes", "migration-pause" => "UPDATE messages SET delivery_attempts=attempts", _ => throw new ArgumentException("Unknown fixture") };
        using var pause = new ConnectionFault(Path.GetDirectoryName(input)!, null, needle, marker, directory: true);
        if (op == "backup-pause") new QueueStore(input).CreateBackup(output);
        else if (op == "recovery-pause") QueueStore.RestoreQuarantined(input, output, Hash(input));
        else _ = new QueueStore(input);
        throw new Exception("Expected child pause was not reached");
    }

    private static async Task<JsonElement> RunChild(string op, string input, string output, string marker)
    {
        using var child = Start(op, input, output, marker); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync(deadline.Token); var text = await stdout; var error = await stderr;
            if (child.ExitCode != 0) throw new Exception($"Fault child {op} failed ({child.ExitCode}): {error}");
            return JsonDocument.Parse(text).RootElement.Clone(); }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }
    private static async Task InterruptChild(string op, string input, string output, string marker)
    {
        using var child = Start(op, input, output, marker); var until = Stopwatch.StartNew();
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            while (!File.Exists(marker))
            { if (child.HasExited) throw new Exception($"Interruption child {op} exited early: {await stderr}");
                if (until.Elapsed > TimeSpan.FromSeconds(15)) throw new Exception("Interruption gate timed out: " + op); await Task.Delay(10); }
            child.Kill(true); await child.WaitForExitAsync();
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
        _ = await stdout; _ = await stderr;
    }
    private static Process Start(string op, string input, string output, string marker)
    {
        var p = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Environment.GetEnvironmentVariable("DOTNET") ?? "dotnet")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(StorageFailureCases).Assembly.Location, "--storage-fault-child", op, input, output, marker }) p.ArgumentList.Add(argument);
        return Process.Start(p) ?? throw new Exception("Fault child did not start");
    }
    private static void Pause(string marker)
    { File.WriteAllText(marker, "reached"); var until = Stopwatch.StartNew(); while (until.Elapsed < TimeSpan.FromSeconds(18)) Thread.Sleep(10); Environment.Exit(92); }
    private static string State(string path) => HashText(string.Join(':', new[] {
        Scalar(path,"SELECT count(*) FROM messages"), Scalar(path,"SELECT count(*) FROM outbox"), Scalar(path,"SELECT count(*) FROM audit"),
        Scalar(path,"SELECT count(*) FROM sessions WHERE revoked<>0") }) + ":" +
        Text(path,"SELECT group_concat(name||':'||used,';') FROM (SELECT name,used FROM capacity_usage ORDER BY name)"));
    private static string HashText(string s) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)));
    private static string Hash(string path) { using var f = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)); }
    private static SqliteConnection Open(string path) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); c.Open(); return c; }
    private static long Scalar(string path, string sql) { using var c = Open(path); using var q = c.CreateCommand(); q.CommandText = sql; return Convert.ToInt64(q.ExecuteScalar()); }
    private static string? Text(string path, string sql) { using var c = Open(path); using var q = c.CreateCommand(); q.CommandText = sql; return Convert.ToString(q.ExecuteScalar()); }
    private static void Execute(string path, string sql) { using var c = Open(path); using var q = c.CreateCommand(); q.CommandText = sql; q.ExecuteNonQuery(); }

    private sealed class ConnectionFault : IDisposable
    {
        private readonly EntryCallback _entry; private readonly TraceCallback _trace;
        internal ConnectionFault(string path, string? pragma, string? needle, string marker, bool directory = false)
        {
            _trace = (kind, _, statement, sql) =>
            {
                try { if (kind == 1 && (Marshal.PtrToStringUTF8(sql) ?? "").TrimStart().StartsWith(needle!, StringComparison.Ordinal)) Pause(marker); }
                catch { Environment.Exit(93); } return 0;
            };
            _entry = (db, error, api) =>
            {
                try
                {
                    var file = Marshal.PtrToStringUTF8(DbFilename(db, "main"));
                    if (file is null || (directory ? Path.GetDirectoryName(file) != path : file != path)) return 0;
                    if (pragma is not null)
                    { var code = Exec(db, pragma, IntPtr.Zero, IntPtr.Zero, out var message); if (message != IntPtr.Zero) Free(message); if (code != 0) return code; }
                    if (needle is not null) return TraceV2(db, 1, _trace, IntPtr.Zero);
                    return 0;
                }
                catch { return 1; }
            };
            if (AutoExtension(_entry) != 0) throw new Exception("SQLite fault hook rejected");
        }
        public void Dispose() { CancelAutoExtension(_entry); GC.KeepAlive(_trace); GC.KeepAlive(_entry); }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EntryCallback(IntPtr db, IntPtr error, IntPtr api);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TraceCallback(uint kind, IntPtr context, IntPtr statement, IntPtr sql);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_auto_extension", CallingConvention=CallingConvention.Cdecl)] private static extern int AutoExtension(EntryCallback callback);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_cancel_auto_extension", CallingConvention=CallingConvention.Cdecl)] private static extern int CancelAutoExtension(EntryCallback callback);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_exec", CallingConvention=CallingConvention.Cdecl)] private static extern int Exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr state, out IntPtr error);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_free", CallingConvention=CallingConvention.Cdecl)] private static extern void Free(IntPtr p);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_db_filename", CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr DbFilename(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("e_sqlite3", EntryPoint="sqlite3_trace_v2", CallingConvention=CallingConvention.Cdecl)] private static extern int TraceV2(IntPtr db, uint mask, TraceCallback callback, IntPtr context);
    [StructLayout(LayoutKind.Sequential)] private struct Limit { public ulong Current; public ulong Maximum; }
    [DllImport("libc", EntryPoint="setrlimit", SetLastError=true)] private static extern int SetLimit(int resource, ref Limit limit);
    [DllImport("libc", EntryPoint="signal", SetLastError=true)] private static extern IntPtr Signal(int number, IntPtr handler);
    private static void LimitWrites(ulong bytes)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) throw new PlatformNotSupportedException("Linux x64 file-limit fixture");
        if (Signal(25, new IntPtr(1)) == new IntPtr(-1)) throw new Exception("Cannot ignore child SIGXFSZ");
        if (bytes < 4096 || bytes > 2 * 1024 * 1024) throw new Exception("Fixture file-size ceiling out of bounds");
        var limit = new Limit { Current = bytes, Maximum = bytes };
        if (SetLimit(1, ref limit) != 0) throw new Exception("Cannot set child file-size ceiling");
    }
}
