using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard;

public static class OperatorCli
{
    public const string Help = """
        Switchboard operator commands (trusted local filesystem access only)

          switchboard admin DATABASE init
          switchboard admin DATABASE bootstrap POLICY.json
          switchboard admin DATABASE add-isolated-group GROUP_POLICY.json --require-existing BASE_POLICY.json
          switchboard admin DATABASE register --id SESSION --harness NAME --project PROJECT
              --workspace TRUSTED_REFERENCE (--token-env VARIABLE | --token-hash SHA256)
              [--ttl-minutes 60 | --expires-at ISO8601]
          switchboard admin DATABASE register-persistent --id SESSION --harness NAME --project PROJECT
              --workspace TRUSTED_REFERENCE (--token-env VARIABLE | --token-hash SHA256)
          switchboard admin DATABASE local-inbox SESSION PRIVATE_DIRECTORY
          switchboard admin DATABASE sessions
          switchboard admin DATABASE routes
          switchboard admin DATABASE route SENDER RECIPIENT allow|deny
          switchboard admin DATABASE revoke SESSION
          switchboard admin DATABASE close SESSION
          switchboard admin DATABASE handover PREVIOUS SUCCESSOR
          switchboard admin DATABASE status
          switchboard admin DATABASE messages [--recipient SESSION] [--state dead] [--limit 20] [--body]
              [--id MESSAGE_ID | --before LAST_MESSAGE_ID]
          switchboard admin DATABASE requeue MESSAGE_ID
          switchboard admin DATABASE retention
          switchboard admin DATABASE payload-maintenance [--retain-days 7] [--limit 100] [--apply]
          switchboard admin DATABASE retired-conversations [--retain-days 7] [--limit 100] [--apply]
          switchboard admin DATABASE expired-sessions [--expired-for-hours 24] [--limit 50] [--after SESSION_ID] [--apply]
          switchboard admin DATABASE backup NEW_BACKUP_FILE
          switchboard admin SNAPSHOT backup-info [--sha256 EXPECTED_DIGEST]
          switchboard admin SNAPSHOT restore-quarantined NEW_DATABASE --sha256 EXPECTED_DIGEST
          switchboard admin DATABASE recovery-info

        Credentials must already be approved and session-specific. Registration reads a named environment
        variable or a precomputed hash; it never generates or prints a credential. Expiry defaults to one hour.
        Workspace/project assertions must come from the trusted runner/operator, never the model.
        Bootstrap is atomic and applies only to an empty registry that has never been recovered. The database owns subsequent routing state.
        Add-isolated-group requires separately approved existing credential hashes and exact original expiry.
        It atomically adds only a wholly absent isolated group after exact live base verification.
        An existing group only verifies; partial, closed/revoked, changed or withdrawn state rejects.
        Stop broker writers before this explicit setup step; bootstrap behavior remains unchanged.
        Requeue preserves message ID, expiry and cumulative attempts; consumers must remain idempotent.
        Payload maintenance previews by default. --apply logically scrubs terminal payloads after the
        original expiry plus the retention horizon; metadata/dedupe and retained-record caps stay intact.
        It is not physical erasure of WAL, backups or recipient copies. See docs/retention.md.
        Retired-conversations previews whole expired conversations whose every participant is closed/revoked.
        Apply removes their messages/events; immutable session/token tombstones remain. It never retires sessions for you.
        Expired-sessions previews still-open expired identities with no pending/leased/dead work, including
        delegated work. Apply irreversibly revokes selected identities within a 1000 logical-row budget;
        messages and identity tombstones remain. Existing expiry processing must terminalize old work first.
        Backup writes a private, checked SQLite snapshot with a startup-blocking marker, never an automatic restore.
        Restore-quarantined requires a saved digest and new output. It disables every old credential, route,
        delegation and callback; retained work is inspection-only. Fresh operator registration is required.
        Only explicitly delegated manager sessions have scoped approval tools. Raw operator commands
        remain local-only. Keep this database outside agent-writeable filesystems.
        """ + ApprovalCli.Help + CapacityCli.Help;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static int Run(string[] args, TextWriter? output = null, TextWriter? error = null,
        Func<string, string?>? readEnvironment = null, TimeProvider? clock = null)
    {
        output ??= Console.Out; error ??= Console.Error; readEnvironment ??= Environment.GetEnvironmentVariable;
        clock ??= TimeProvider.System;
        if (args.Length == 0 || args[0] is "help" or "--help") { output.WriteLine(Help); return 0; }
        try
        {
            if (args.Length < 2) throw new SwitchboardException("invalid_argument", "Specify DATABASE and command; see --help");
            var database = args[0]; var command = args[1];
            if (command == "add-isolated-group")
            {
                if (args.Length != 5 || args[3] != "--require-existing")
                    throw new SwitchboardException("invalid_argument", "Require GROUP_POLICY.json --require-existing BASE_POLICY.json");
                // Parse both bounded files before opening/migrating any database.
                var group = QueueStore.ReadIsolatedPolicy(args[2]);
                var required = QueueStore.ReadIsolatedPolicy(args[4]);
                if (!File.Exists(database)) throw new SwitchboardException("database_missing", "Initialize the intended base registry first");
                var outcome = new QueueStore(database, clock).AddIsolatedGroup(group, required);
                output.WriteLine(JsonSerializer.Serialize(outcome, Json)); return 0;
            }
            if (command == "restore-quarantined")
            {
                if (args.Length < 3) throw new SwitchboardException("invalid_argument", "Specify a new recovery destination and saved --sha256 digest");
                var recovery = Options(args[3..], ["sha256"]);
                output.WriteLine(JsonSerializer.Serialize(QueueStore.RestoreQuarantined(database, args[2], Required(recovery, "sha256"), clock), Json));
                return 0;
            }
            if (command == "backup-info")
            {
                var inspection = Options(args[2..], ["sha256"]);
                output.WriteLine(JsonSerializer.Serialize(QueueStore.InspectBackup(database, inspection.GetValueOrDefault("sha256")), Json));
                return 0;
            }
            if (!File.Exists(database) && command is not ("init" or "bootstrap"))
                throw new SwitchboardException("database_missing", "Initialize the intended database first; no file was created");
            if (command is "init" or "bootstrap")
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(database))!;
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
                else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var store = new QueueStore(database, clock);
            object result;
            if (CapacityCli.Handles(command)) result = CapacityCli.Run(store, args[1..]);
            else if (ApprovalCli.Handles(command)) result = ApprovalCli.Run(store, args[1..], readEnvironment);
            else switch (command)
            {
                case "local-inbox" when args.Length==4:
                    store.InstallLocalInbox(args[2],args[3],readEnvironment("SB_LOCAL_SIGNING_SECRET") ?? "");
                    result=new { installed=true }; break;
                case "init" when args.Length == 2:
                    result = new { initialized = true, database = Path.GetFullPath(database), status = store.Overview() }; break;
                case "recovery-info" when args.Length == 2:
                    result = new { recovery = store.RecoveryInfo() }; break;
                case "bootstrap" when args.Length == 3:
                    if (store.RegistryConfigured()) throw new SwitchboardException("already_initialized", "Registry already has sessions or a recovery fence; use explicit register/route/revoke commands");
                    var policy = JsonSerializer.Deserialize<OperatorPolicy>(File.ReadAllText(args[2]), Json) ?? throw new SwitchboardException("invalid_policy", "Empty policy");
                    result = new { applied = store.Bootstrap(policy), status = store.Overview() }; break;
                case "register-persistent":
                    var permanent = Options(args[2..], ["id", "harness", "project", "workspace", "token-env", "token-hash"]);
                    var sid = Required(permanent, "id");
                    store.RegisterPersistent(new(sid, Required(permanent,"harness"), Required(permanent,"project"),
                        Required(permanent,"workspace"), ExistingCredentialHash(permanent, readEnvironment), QueueStore.OperatorPersistent));
                    result = new { id = sid, persistent = true }; break;
                case "register":
                    var options = Options(args[2..], ["id", "harness", "project", "workspace", "token-env", "token-hash", "ttl-minutes", "expires-at"]);
                    var hash = ExistingCredentialHash(options, readEnvironment);
                    long expiresAt;
                    if (options.TryGetValue("expires-at", out var expiry))
                    {
                        if (options.ContainsKey("ttl-minutes") || !DateTimeOffset.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                            throw new SwitchboardException("invalid_argument", "Use a valid ISO8601 --expires-at or --ttl-minutes, not both");
                        expiresAt = parsed.ToUnixTimeSeconds();
                        if (expiresAt <= clock.GetUtcNow().ToUnixTimeSeconds() || expiresAt > clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds())
                            throw new SwitchboardException("invalid_argument", "CLI expiry must be in the next 24 hours");
                    }
                    else
                    {
                        var ttl = options.TryGetValue("ttl-minutes", out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : 60;
                        if (ttl is < 1 or > 1440) throw new SwitchboardException("invalid_argument", "TTL must be 1..1440 minutes");
                        expiresAt = clock.GetUtcNow().AddMinutes(ttl).ToUnixTimeSeconds();
                    }
                    var id = Required(options, "id");
                    store.RegisterSession(new(id, Required(options, "harness"), Required(options, "project"), Required(options, "workspace"), hash, expiresAt));
                    result = store.ListSessions().Single(s => s.Id == id); break;
                case "sessions" when args.Length == 2: result = store.ListSessions(); break;
                case "routes" when args.Length == 2: result = store.ListRoutes(); break;
                case "route" when args.Length == 5 && args[4] is "allow" or "deny":
                    store.SetRoute(args[2], args[3], args[4] == "allow"); result = new { sender = args[2], recipient = args[3], allowed = args[4] == "allow" }; break;
                case "revoke" when args.Length == 3:
                    if (!store.ListSessions().Any(s => s.Id == args[2])) throw new SwitchboardException("not_found", "Unknown session; inspect the registry before revoking");
                    store.Revoke(args[2]); result = new { session = args[2], revoked = true }; break;
                case "close" when args.Length == 3:
                    store.CloseSession(args[2]); result = store.ListSessions().Single(s => s.Id == args[2]); break;
                case "handover" when args.Length == 4:
                    result = new { previous = args[2], successor = args[3], moved = store.Handover(args[2], args[3]), routesInherited = false }; break;
                case "status" when args.Length == 2: result = store.Overview(); break;
                case "messages":
                    var filter = Options(args[2..], ["recipient", "state", "limit", "body", "id", "before"], ["body"]);
                    var inspected = store.InspectMessages(filter.GetValueOrDefault("recipient"), filter.GetValueOrDefault("state"),
                        filter.TryGetValue("limit", out var size) ? int.Parse(size, CultureInfo.InvariantCulture) : 20, filter.ContainsKey("body"),
                        filter.GetValueOrDefault("id"), filter.GetValueOrDefault("before"));
                    if (filter.ContainsKey("id") && inspected.Count == 0) throw new SwitchboardException("not_found", "Message does not match the requested ID/filters");
                    result = inspected; break;
                case "requeue" when args.Length == 3:
                    store.RequeueDeadLetter(args[2]); result = new { messageId = args[2], requeued = true, messageIdPreserved = true, expiryPreserved = true }; break;
                case "retention" when args.Length == 2: result = store.RetentionStatus(); break;
                case "backup" when args.Length == 3: result = store.CreateBackup(args[2]); break;
                case "payload-maintenance":
                    var retention = Options(args[2..], ["retain-days", "limit", "apply"], ["apply"]);
                    result = store.MaintainPayloads(retention.TryGetValue("retain-days", out var days) ? int.Parse(days, CultureInfo.InvariantCulture) : 7,
                        retention.TryGetValue("limit", out var batch) ? int.Parse(batch, CultureInfo.InvariantCulture) : 100, retention.ContainsKey("apply")); break;
                case "retired-conversations":
                    var retired = Options(args[2..], ["retain-days", "limit", "apply"], ["apply"]);
                    result = store.PruneRetiredConversations(retired.TryGetValue("retain-days", out var retiredDays) ? int.Parse(retiredDays, CultureInfo.InvariantCulture) : 7,
                        retired.TryGetValue("limit", out var retiredBatch) ? int.Parse(retiredBatch, CultureInfo.InvariantCulture) : 100, retired.ContainsKey("apply")); break;
                case "expired-sessions":
                    var expired = Options(args[2..], ["expired-for-hours", "limit", "after", "apply"], ["apply"]);
                    result = store.RetireExpiredSessions(expired.TryGetValue("expired-for-hours", out var hours) ? int.Parse(hours, CultureInfo.InvariantCulture) : 24,
                        expired.TryGetValue("limit", out var sessionBatch) ? int.Parse(sessionBatch, CultureInfo.InvariantCulture) : 50,
                        expired.ContainsKey("apply"), expired.GetValueOrDefault("after")); break;
                default: throw new SwitchboardException("invalid_argument", "Unknown command or arguments; see --help");
            }
            output.WriteLine(JsonSerializer.Serialize(result, Json)); return 0;
        }
        catch (SwitchboardException e) { error.WriteLine(JsonSerializer.Serialize(new { code = e.Code, message = e.Message }, Json)); return 1; }
        catch (Exception e) when (e is FormatException or OverflowException or JsonException or ArgumentException)
        { error.WriteLine(JsonSerializer.Serialize(new { code = "invalid_argument", message = "Invalid argument or policy JSON; see --help" }, Json)); return 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
        { error.WriteLine(JsonSerializer.Serialize(new { code = "storage_error", message = "Cannot access the selected database or policy; check path, permissions and available disk space" }, Json)); return 1; }
    }
    internal static string ExistingCredentialHash(Dictionary<string, string> options, Func<string, string?> readEnvironment)
    {
        if (options.ContainsKey("token-env") == options.ContainsKey("token-hash"))
            throw new SwitchboardException("invalid_argument", "Choose exactly one of --token-env or --token-hash");
        if (!options.TryGetValue("token-env", out var variable)) return Required(options, "token-hash");
        var credential = readEnvironment(variable);
        if (credential is null || credential.Length is < 24 or > 512 || credential.Any(c => c < 33 || c > 126))
            throw new SwitchboardException("credential_unavailable", "The selected environment variable must contain an existing approved credential of 24..512 printable non-space ASCII characters");
        return QueueStore.HashToken(credential);
    }
    internal static Dictionary<string, string> Options(string[] args, string[] allowed, string[]? flags = null)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new SwitchboardException("invalid_argument", "Options must use --name value");
            var key = args[i][2..];
            if (!allowed.Contains(key) || result.ContainsKey(key)) throw new SwitchboardException("invalid_argument", "Unknown or repeated option");
            if (flags?.Contains(key) == true) result.Add(key, "true");
            else if (++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal)) result.Add(key, args[i]);
            else throw new SwitchboardException("invalid_argument", "Missing option value");
        }
        return result;
    }
    internal static string Required(Dictionary<string, string> options, string key) => options.GetValueOrDefault(key)
        ?? throw new SwitchboardException("invalid_argument", $"Missing --{key}");
}
