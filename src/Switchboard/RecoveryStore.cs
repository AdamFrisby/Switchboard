using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record RecoveryResult(string Path, string RecoveryId, string SourceSha256, string Sha256,
    long Bytes, long RestoredAt, long RetainedSessions, long RetainedMessages, long RetainedEventRows,
    bool RequiresFreshRegistration = true);
public sealed record RecoveryReceipt(string RecoveryId, string SourceSha256, long RestoredAt);

public sealed partial class QueueStore
{
    // This fence is deliberately retained even for an empty snapshot. An old bootstrap policy file
    // must not re-create credentials merely because disaster recovery found no session rows.
    private static void InitializeRecovery(SqliteConnection db, SqliteTransaction tx) => Run(db, tx, """
        CREATE TABLE IF NOT EXISTS recovery_control(id INTEGER PRIMARY KEY CHECK(id=1),
          recovery_id TEXT NOT NULL,source_sha256 TEXT NOT NULL,restored_at INTEGER NOT NULL);
        """);

    public bool RegistryConfigured()
    {
        using var db = Open();
        return RegistryConfigured(db, null);
    }
    private static bool RegistryConfigured(SqliteConnection db, SqliteTransaction? tx) =>
        Scalar<long>(db, tx, "SELECT (SELECT count(*) FROM sessions)+(SELECT count(*) FROM recovery_control)") > 0;

    public RecoveryReceipt? RecoveryInfo()
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT recovery_id,source_sha256,restored_at FROM recovery_control WHERE id=1");
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null;
    }

    /// <summary>Trusted operator disaster recovery. Captures digest-pinned bytes and publishes a new
    /// database only after disabling all historical authority. Never resumes old pending work.</summary>
    public static RecoveryResult RestoreQuarantined(string snapshot, string destination, string expectedSha256, TimeProvider? clock = null)
    {
        SQLitePCL.Batteries_V2.Init();
        if (string.IsNullOrWhiteSpace(snapshot) || snapshot.Length > 4096 || snapshot.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(destination) || destination.Length > 4096 || destination.Any(char.IsControl) ||
            expectedSha256 is null || expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
            throw new SwitchboardException("invalid_argument", "Require a snapshot, a new destination and its saved 64-character SHA256 digest");
        var from = Path.GetFullPath(snapshot); var target = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(directory) || new[] { "-wal", "-shm", "-journal" }.Any(s => Path.GetFileName(target).EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            throw new SwitchboardException("invalid_recovery_path", "Choose a normal new database filename in an existing trusted operator directory");
        RequireUnusedBackupPath(target);
        if (!File.Exists(from) || DatabaseFiles(from).Skip(1).Any(EntryExists))
            throw new SwitchboardException("invalid_snapshot", "Require a standalone operator-owned snapshot without SQLite sidecars");
        var staging = Path.Combine(directory, ".switchboard-recovery-" + Guid.NewGuid().ToString("N") + ".partial");
        var created = false;
        try
        {
            // One handle supplies every byte used below. SQLite never opens the original pathname.
            // The expected digest authenticates the operator's selected artifact, not its filename.
            string sourceDigest;
            try
            {
                using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var length = input.Length;
                    if (length is < 512 or > 8L * 1024 * 1024 * 1024)
                        throw new SwitchboardException("invalid_snapshot", "Recovery supports standalone snapshots of 512 bytes through 8 GiB");
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using var output = new FileStream(staging, options); created = true;
                    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[128 * 1024]; long remaining = length;
                    while (remaining > 0)
                    {
                        var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read == 0) throw new SwitchboardException("snapshot_changed", "Snapshot changed during capture");
                        digest.AppendData(buffer, 0, read); output.Write(buffer, 0, read); remaining -= read;
                    }
                    if (input.Length != length || input.ReadByte() != -1)
                        throw new SwitchboardException("snapshot_changed", "Snapshot changed during capture");
                    sourceDigest = Convert.ToHexString(digest.GetHashAndReset());
                    if (!string.Equals(sourceDigest, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new SwitchboardException("snapshot_digest_mismatch", "Snapshot does not match the saved SHA256 digest");
                    output.Flush(flushToDisk: true);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // Capture buffer bounds are known valid. .NET Unix can surface EFBIG as an
                // argument error, including a buffered write deferred to Flush or Dispose.
                throw new SwitchboardException("recovery_failed", "Snapshot capture exceeded the destination file-size limit; no destination was published. Check local storage limits before retrying.");
            }
            var at = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
            var recovery = "recovery_" + Guid.NewGuid().ToString("N");
            long sessions, messages, events;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staging,
                Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true, DefaultTimeout = 10 }.ToString()))
            {
                db.Open(); Run(db, null, "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL");
                ValidateRecoverySchema(db);
                if (Scalar<string>(db, null, "PRAGMA journal_mode") != "delete" ||
                    Scalar<long>(db, null, "SELECT count(*) FROM switchboard_snapshot") != 1 ||
                    Scalar<long>(db, null, "SELECT count(*) FROM switchboard_snapshot WHERE id=1 AND format_version=1") != 1 ||
                    Scalar<long>(db, null, "SELECT count(*) FROM policy_control") != 1 ||
                    Scalar<long>(db, null, "SELECT count(*) FROM policy_control WHERE id=1 AND revision>=1") != 1)
                    throw new SwitchboardException("invalid_snapshot", "Unrecognized snapshot format or policy control");
                CheckRecoveryIntegrity(db);
                using (var tx = db.BeginTransaction(deferred: false))
                {
                    InitializeRecovery(db, tx);
                    if (HasColumn(db,tx,"project_members","session_id"))
                        Run(db,tx,"DELETE FROM project_edges; DELETE FROM project_members;");
                    InitializeCapacity(db, tx, at);
                    Run(db, tx, """
                        UPDATE sessions SET revoked=1;
                        DELETE FROM managed_routes; DELETE FROM routes; DELETE FROM profile_ceilings;
                        UPDATE manager_scopes SET revoked=1;
                        UPDATE worker_profiles SET enabled=0;
                        UPDATE connection_requests SET state='revoked' WHERE state IN ('pending','approved');
                        UPDATE messages SET state='revoked' WHERE state IN ('pending','leased','dead');
                        UPDATE messages SET lease_receipt=NULL,lease_until=NULL;
                        UPDATE subscriptions SET active=0,secret='',previous_secret=NULL,rotation_until=0;
                        UPDATE outbox SET state='cancelled' WHERE state IN ('pending','leased','dead');
                        UPDATE outbox SET lease_receipt=NULL,lease_until=NULL;
                        UPDATE policy_control SET revision=CASE WHEN revision<9223372036854775807 THEN revision+1 ELSE revision END,
                          last_seen=MAX(last_seen,$now) WHERE id=1;
                        INSERT INTO recovery_control VALUES(1,$id,$sha,$now)
                          ON CONFLICT(id) DO UPDATE SET recovery_id=excluded.recovery_id,source_sha256=excluded.source_sha256,restored_at=excluded.restored_at;
                        INSERT INTO audit(at,action,subject,detail) VALUES($now,'operator.quarantined_restore',$id,$sha);
                        """, ("$now", at), ("$id", recovery), ("$sha", sourceDigest));
                    if (Scalar<long>(db, tx, """
                        SELECT (SELECT count(*) FROM sessions WHERE revoked<>1)+(SELECT count(*) FROM routes)+
                          (SELECT count(*) FROM managed_routes)+(SELECT count(*) FROM profile_ceilings)+
                          (SELECT count(*) FROM manager_scopes WHERE revoked<>1)+(SELECT count(*) FROM worker_profiles WHERE enabled<>0)+
                          (SELECT count(*) FROM messages WHERE state IN ('pending','leased','dead') OR lease_receipt IS NOT NULL OR lease_until IS NOT NULL)+
                          (SELECT count(*) FROM subscriptions WHERE active<>0 OR secret<>'' OR previous_secret IS NOT NULL)+
                          (SELECT count(*) FROM outbox WHERE state IN ('pending','leased','dead') OR lease_receipt IS NOT NULL OR lease_until IS NOT NULL)+
                          (SELECT count(*) FROM connection_requests WHERE state IN ('pending','approved'))
                        """) != 0 || !RegistryConfigured(db, tx))
                        throw new SwitchboardException("recovery_failed", "Historical authority could not be quarantined");
                    // The last transaction change removes the startup blocker. Any earlier failure
                    // leaves the private copy marked and the source artifact untouched.
                    Run(db, tx, "DROP TABLE switchboard_snapshot");
                    tx.Commit();
                }
                CheckRecoveryIntegrity(db);
                sessions = Scalar<long>(db, null, "SELECT count(*) FROM sessions");
                messages = Scalar<long>(db, null, "SELECT count(*) FROM messages");
                events = Scalar<long>(db, null, "SELECT count(*) FROM outbox");
            }
            if (DatabaseFiles(staging).Skip(1).Any(EntryExists))
                throw new SwitchboardException("recovery_failed", "Recovered database still depends on temporary SQLite sidecars");
            string sha; long bytes;
            using (var file = new FileStream(staging, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            { file.Flush(flushToDisk: true); bytes = file.Length; sha = Convert.ToHexString(SHA256.HashData(file)); }
            RequireUnusedBackupPath(target); NewFilePublication.Publish(staging, target);
            return new(target, recovery, sourceDigest, sha, bytes, at, sessions, messages, events);
        }
        catch (SwitchboardException error) when (error.Code=="backpressure")
        { throw new SwitchboardException("recovery_capacity","Saved operational limits cannot fund the quarantine record; no destination was published and no limit was enlarged"); }
        catch (SwitchboardException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or CryptographicException)
        { throw new SwitchboardException("recovery_failed", "Recovery was not published; verify the saved digest, snapshot and unused operator-owned destination. Existing files were not replaced."); }
        finally
        {
            if (created) foreach (var path in DatabaseFiles(staging))
                try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Private partial file may need operator cleanup. */ }
        }
    }

    private static void CheckRecoveryIntegrity(SqliteConnection db)
    {
        if (Scalar<string>(db, null, "PRAGMA quick_check") != "ok")
            throw new SwitchboardException("invalid_snapshot", "Snapshot integrity verification failed");
        using var command = Command(db, null, "PRAGMA foreign_key_check"); using var reader = command.ExecuteReader();
        if (reader.Read()) throw new SwitchboardException("invalid_snapshot", "Snapshot relationship verification failed");
    }

    private static void ValidateRecoverySchema(SqliteConnection db)
    {
        // Only this broker's current format is supported. Reject executable/custom schema before
        // mutation; unknown future versions need an explicit reviewed migration, never a guess.
        var hasCapacity = ValidateCapacitySnapshot(db);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sessions"] = "id harness project workspace token_hash expires_at revoked closed successor_id closed_at",
            ["routes"] = "sender recipient",
            ["messages"] = "id sender recipient original_recipient dedupe_key fingerprint body conversation_id parent_id hop created_at expires_at state attempts delivery_attempts lease_receipt lease_until authority_request_id payload_scrubbed_at",
            ["audit"] = "sequence at action subject detail", ["sqlite_sequence"] = "name seq",
            ["policy_control"] = HasColumn(db,null,"policy_control","capacity_format") ? "id revision last_seen capacity_format" : "id revision last_seen", ["worker_profiles"] = "id body revision enabled",
            ["profile_ceilings"] = "sender recipient", ["session_profiles"] = "session_id profile_id profile_revision",
            ["manager_scopes"] = "id session_id body profile_sha256 revoked",
            ["connection_requests"] = "id body fingerprint policy_revision expires_at created_at state actor scope_id",
            ["managed_routes"] = "sender recipient request_id scope_id expires_at",
            ["subscriptions"] = "id owner callback_url secret previous_secret rotation_until expires_at active revision event_name scope_id",
            ["outbox"] = "id subscription_id message_id approval_request_id body state attempts next_attempt lease_receipt lease_until last_status",
            [SnapshotTable] = "id format_version created_at",
            ["recovery_control"] = "id recovery_id source_sha256 restored_at"
        };
        if (HasColumn(db,null,"friendly_names","session_id")) expected.Add("friendly_names","session_id name");
        if (HasColumn(db,null,"project_members","session_id"))
        {
            expected.Add("project_members","project_group alias session_id role");
            expected.Add("project_edges","project_group sender recipient");
            expected.Add("project_sends","sender request_key fingerprint");
        }
        if (hasCapacity)
        {
            expected.Add("capacity_control","id format_version revision enabled body");
            expected.Add("capacity_usage","name used");
        }
        if (Scalar<long>(db, null, "SELECT count(*) FROM sqlite_schema WHERE type NOT IN ('table','index','trigger')") != 0)
            throw new SwitchboardException("unsupported_snapshot_schema", "Snapshot contains unsupported executable or custom schema");
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(db, null, "PRAGMA table_list"))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        {
            if (reader.GetString(0) != "main" || reader.GetString(1) == "sqlite_schema") continue;
            var name = reader.GetString(1);
            if (reader.GetString(2) != "table" || !expected.ContainsKey(name))
                throw new SwitchboardException("unsupported_snapshot_schema", "Snapshot contains unsupported tables");
            tables.Add(name);
        }
        if (expected.Keys.Any(name => name != "recovery_control" && !tables.Contains(name)))
            throw new SwitchboardException("unsupported_snapshot_schema", "Snapshot is missing required broker tables");
        foreach (var table in tables)
        {
            var columns = new HashSet<string>(StringComparer.Ordinal);
            using var command = Command(db, null, "PRAGMA table_xinfo(\"" + table + "\")"); using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(6) != 0) throw new SwitchboardException("unsupported_snapshot_schema", "Generated or hidden snapshot columns are unsupported");
                columns.Add(reader.GetString(1));
            }
            if (!columns.SetEquals(expected[table].Split(' ')))
                throw new SwitchboardException("unsupported_snapshot_schema", "Snapshot columns require an explicit recovery migration");
        }
    }
}
