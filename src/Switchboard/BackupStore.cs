using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record BackupResult(string Path, long Bytes, string Sha256, long CreatedAt,
    long Sessions, long Messages, long EventRows, bool RequiresQuarantinedRestore = true);

public sealed partial class QueueStore
{
    private const string SnapshotTable = "switchboard_snapshot";

    private static void RejectSnapshot(SqliteConnection db)
    {
        if (Scalar<long>(db, null, "SELECT count(*) FROM sqlite_schema WHERE name=$name", ("$name", SnapshotTable)) != 0)
            throw new SwitchboardException("snapshot_requires_recovery", "This is a backup-only snapshot. Do not serve it as a live broker; recovery must disable restored authority before fresh operator registration.");
    }

    /// <summary>Explicit trusted-operator snapshot including committed WAL data. Publish only a checked new file; never overwrite.</summary>
    public BackupResult CreateBackup(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || destination.Length > 4096 || destination.Any(char.IsControl))
            throw new SwitchboardException("invalid_backup_path", "Choose a new backup file in an existing trusted operator directory");
        var target = Path.GetFullPath(destination);
        // This also closes directory symlink/junction aliases to an absent live sidecar.
        if (new[] { "-wal", "-shm", "-journal" }.Any(suffix => Path.GetFileName(target).EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            throw new SwitchboardException("invalid_backup_path", "SQLite sidecar names are reserved; choose a normal new snapshot filename");
        var source = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (DatabaseFiles(source).Any(path => string.Equals(path, target, comparison)))
            throw new SwitchboardException("invalid_backup_path", "Backup output must be separate from the live database and its sidecars");
        var directory = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(directory)) throw new SwitchboardException("invalid_backup_path", "The trusted backup directory must already exist");
        RequireUnusedBackupPath(target);
        var staging = Path.Combine(directory, ".switchboard-backup-" + Guid.NewGuid().ToString("N") + ".partial");
        var created = false;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(staging, options)) { created = true; }
            var at = Now; long sessions, messages, events;
            using (var from = Open())
            using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staging, Mode = SqliteOpenMode.ReadWrite,
                Pooling = false, ForeignKeys = true, DefaultTimeout = 10 }.ToString()))
            {
                to.Open(); from.BackupDatabase(to);
                if (Scalar<string>(to, null, "PRAGMA journal_mode=DELETE") != "delete")
                    throw new SwitchboardException("backup_failed", "Snapshot could not be finalized as one database file");
                Run(to, null, "PRAGMA synchronous=FULL");
                using (var tx = to.BeginTransaction(deferred: false))
                {
                    Run(to, tx, "CREATE TABLE switchboard_snapshot(id INTEGER PRIMARY KEY CHECK(id=1),format_version INTEGER NOT NULL,created_at INTEGER NOT NULL); INSERT INTO switchboard_snapshot VALUES(1,1,$at)", ("$at", at));
                    tx.Commit();
                }
                if (Scalar<string>(to, null, "PRAGMA quick_check") != "ok")
                    throw new SwitchboardException("backup_failed", "Snapshot integrity verification failed");
                using (var command = Command(to, null, "PRAGMA foreign_key_check"))
                using (var reader = command.ExecuteReader()) if (reader.Read()) throw new SwitchboardException("backup_failed", "Snapshot relationship verification failed");
                sessions = Scalar<long>(to, null, "SELECT count(*) FROM sessions");
                messages = Scalar<long>(to, null, "SELECT count(*) FROM messages");
                events = Scalar<long>(to, null, "SELECT count(*) FROM outbox");
            }
            if (DatabaseFiles(staging).Skip(1).Any(EntryExists))
                throw new SwitchboardException("backup_failed", "Snapshot still depends on temporary SQLite sidecars");
            string sha; long bytes;
            using (var file = new FileStream(staging, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            { file.Flush(flushToDisk: true); bytes = file.Length; sha = Convert.ToHexString(SHA256.HashData(file)); }
            RequireUnusedBackupPath(target);
            File.Move(staging, target, overwrite: false);
            return new(target, bytes, sha, at, sessions, messages, events);
        }
        catch (SwitchboardException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or CryptographicException)
        { throw new SwitchboardException("backup_failed", "Backup was not published; inspect local storage and choose an unused operator-owned destination. No source database was replaced."); }
        finally
        {
            if (created)
                foreach (var path in DatabaseFiles(staging))
                    try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* A private partial file may need operator cleanup. */ }
        }
    }

    private static string[] DatabaseFiles(string path) => [path, path + "-wal", path + "-shm", path + "-journal"];

    /// <summary>Read-only diagnostics for an immutable operator-owned backup. Not a file-identity/restore authorization boundary.</summary>
    public static BackupResult InspectBackup(string path, string? expectedSha256 = null)
    {
        SQLitePCL.Batteries_V2.Init(); // This static CLI path bypasses QueueStore construction.
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl) ||
            expectedSha256 is not null && (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit)))
            throw new SwitchboardException("invalid_argument", "Choose an existing snapshot and optional 64-character SHA256 digest");
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) || DatabaseFiles(full).Skip(1).Any(EntryExists))
            throw new SwitchboardException("invalid_snapshot", "Require a standalone snapshot file without SQLite sidecars");
        try
        {
            // This is an operator-owned immutable artifact, not an authentication signature. The
            // hash handle and SQLite pathname must not be replaced concurrently by another actor.
            using var bytes = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            var size = bytes.Length; var digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (expectedSha256 is not null && !string.Equals(expectedSha256, digest, StringComparison.OrdinalIgnoreCase))
                throw new SwitchboardException("snapshot_digest_mismatch", "Snapshot does not match the expected SHA256 digest");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = full, Mode = SqliteOpenMode.ReadOnly,
                Pooling = false, DefaultTimeout = 10 }.ToString());
            db.Open();
            if (Scalar<long>(db, null, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='switchboard_snapshot'") != 1 ||
                Scalar<long>(db, null, "SELECT count(*) FROM switchboard_snapshot") != 1 ||
                Scalar<long>(db, null, "SELECT count(*) FROM switchboard_snapshot WHERE id=1 AND format_version=1") != 1 ||
                Scalar<string>(db, null, "PRAGMA journal_mode") != "delete" || Scalar<string>(db, null, "PRAGMA quick_check") != "ok")
                throw new SwitchboardException("invalid_snapshot", "Unrecognized or invalid backup-only snapshot");
            using (var command = Command(db, null, "PRAGMA foreign_key_check"))
            using (var reader = command.ExecuteReader()) if (reader.Read()) throw new SwitchboardException("invalid_snapshot", "Snapshot relationships are invalid");
            var result = new BackupResult(full, size, digest, Scalar<long>(db, null, "SELECT created_at FROM switchboard_snapshot WHERE id=1"),
                Scalar<long>(db, null, "SELECT count(*) FROM sessions"), Scalar<long>(db, null, "SELECT count(*) FROM messages"), Scalar<long>(db, null, "SELECT count(*) FROM outbox"));
            bytes.Position = 0;
            if (bytes.Length != size || Convert.ToHexString(SHA256.HashData(bytes)) != digest)
                throw new SwitchboardException("snapshot_changed", "Snapshot changed during inspection");
            return result;
        }
        catch (SwitchboardException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or CryptographicException)
        { throw new SwitchboardException("invalid_snapshot", "Cannot verify the selected immutable snapshot; inspect its path, permissions and integrity"); }
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    private static void RequireUnusedBackupPath(string path)
    {
        if (DatabaseFiles(path).Any(EntryExists))
            throw new SwitchboardException("backup_destination_exists", "Backup file or SQLite sidecar already exists; choose a new path. Existing files are never overwritten.");
    }
}
