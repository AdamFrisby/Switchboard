using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

/// <summary>Optional current-product storage experiment: real SQLite and trusted APIs,
/// accelerated clock, synthetic callback receipts, no HTTP/provider or deployed configuration.</summary>
internal static class CombinedCapacitySizing
{
    private const long MiB = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly CapacityPolicy Candidate = new(1, 131072, 65536, 16384, 32768, 100000,
        65536, 4096, 262144, 524288, 262144, 128, 256, 8, 4,
        64 * MiB, 1024 * MiB, 512 * MiB, 512 * MiB, 2L * 1024 * MiB);

    internal static void Run(string root)
    {
        var elapsed = Stopwatch.StartNew(); var results = new List<object>();
        var jsonPath = Path.Combine(root, "combined-sizing-results.json"); var checks = 0;
        void Check(bool value, string label)
        { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS combined sizing: " + label); }
        void Save(string status) => File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            schema = 1, status, productionBaseline = "7a2603bb5cbc36114b1629166fec4d0493baa2d4",
            synthetic = true, callbacks = "stored and settled through broker APIs; no HTTP transport",
            realProviderRequests = 0, externalCallbacks = 0, fleetPreset = false,
            timeBoundSeconds = 300, diskStopBytesPerDatabase = 512 * MiB, requiredFreeDiskBytes = 1024 * MiB,
            realSeconds = elapsed.Elapsed.TotalSeconds, checks, results
        }, Json));
        string? Stop(string database)
        {
            if (elapsed.Elapsed >= TimeSpan.FromMinutes(5)) return "runtime_bound";
            if (Bytes(database) + Bytes(database + "-wal") >= 512 * MiB) return "database_disk_bound";
            if (new DriveInfo(root).AvailableFreeSpace < 1024 * MiB) return "free_space_reserve";
            return null;
        }
        foreach (var (payloadBytes, targetHours) in new[] { (1024, 2), (16384, 1) })
        {
            var file = Path.Combine(root, "combined-" + payloadBytes + ".db");
            var clock = new FakeClock(DateTimeOffset.UtcNow); var q = new QueueStore(file, clock);
            var protector = new SecretProtector(new byte[32]);
            var secret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
            var started = Stopwatch.StartNew(); var phase = "initialize"; string? stop = null;
            var completed = 0; long requests = 0, messages = 0, callbacks = 0;
            SessionBinding? firstBinding = null; SendRequest? firstSend = null;
            var observations = new List<object>(); long peakDatabase = 0, peakWal = 0;
            void Sample(string at)
            {
                var disk = Storage(file); peakDatabase = Math.Max(peakDatabase, disk.DatabaseBytes); peakWal = Math.Max(peakWal, disk.WalBytes);
                observations.Add(new { phase = at, completedHours = completed, requests, messages, callbacks,
                    realSeconds = started.Elapsed.TotalSeconds, storage = disk, capacity = q.CapacityStatus() });
            }
            void Guard() { var reason = Stop(file); if (reason is not null) throw new SizingBound(reason); }
            SessionBinding Binding(string id, string project, int seconds = 3600) => new(id, "synthetic", project,
                "/synthetic/" + project, QueueStore.HashToken("synthetic-combined-only-" + id), clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds());
            void DrainEvents(int expected)
            {
                var actual = 0;
                while (q.ClaimEvent(protector) is { } delivery)
                {
                    Guard(); CheckEvent(delivery); q.CompleteEvent(delivery, new(true, false, 202)); actual++; callbacks++;
                    if (actual > expected) throw new Exception("Unexpected callback fan-out");
                }
                if (actual != expected) throw new Exception("Expected every admitted synthetic callback to settle");
            }
            void CheckEvent(EventDelivery delivery)
            {
                if (!q.RevalidateEvent(delivery)) throw new Exception("Current synthetic callback lost authority");
                using var body = JsonDocument.Parse(delivery.Body);
                var data = body.RootElement.GetProperty("data");
                if (data.EnumerateObject().Any(x => x.Value.ValueKind != JsonValueKind.String)
                    || delivery.Body.Contains(new string('x', Math.Min(payloadBytes, 100)), StringComparison.Ordinal))
                    throw new Exception("Callback disclosed source body");
            }
            try
            {
                Check(!q.CapacityStatus().Enabled, "fresh store starts without opt-in");
                var policyRevision = q.PolicyStatus().Revision;
                Check(q.PreviewCapacityPolicy(Candidate).Fits, "complete experimental capacity fits empty synthetic store");
                q.ApplyCapacityPolicy(Candidate, 0);
                Check(q.PolicyStatus().Revision == policyRevision, "capacity opt-in does not grant or revise authority");
                for (var p = 0; p < 15; p++)
                {
                    var profile = "profile-" + p; var project = "p" + p;
                    q.PutWorkerProfile(new(profile, "synthetic", project, "/synthetic/" + project), q.PolicyStatus().Revision);
                    q.SetProfileCeiling(profile, profile, true, q.PolicyStatus().Revision);
                }
                const string manager = "synthetic-manager";
                q.RegisterSession(Binding(manager, "control", 86400));
                for (var p = 0; p < 15; p++)
                    q.CreateManagerScope(new("scope-" + p, manager, "synthetic-principal", "profile-" + p,
                        ["profile-" + p], clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()), q.PolicyStatus().Revision);
                for (var p = 0; p < 15; p++)
                    for (var i = 0; i < 8; i++)
                        q.SaveVerifiedSubscription(manager, $"https://synthetic.invalid/approval/{p}/{i}", secret,
                            clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds(), protector, "scope-" + p);
                Check(q.Overview().ActiveSubscriptions == 120, "one explicit manager supports fifteen scopes with eight synthetic callbacks each");
                Sample("manager-subscriptions");
                for (var hour = 0; hour < targetHours; hour++)
                {
                    Guard(); phase = "register-subscribe";
                    string Id(int w) => "worker-" + hour + "-" + w;
                    int[] Group(int w) => Enumerable.Range(0, 70).Where(x => x % 15 == w % 15).ToArray();
                    for (var w = 0; w < 70; w++)
                    {
                        Guard(); var binding = Binding(Id(w), "p" + w % 15); firstBinding ??= binding; q.RegisterSession(binding);
                        q.BindWorkerSession(Id(w), "profile-" + w % 15, q.PolicyStatus().Revision);
                        for (var i = 0; i < 4; i++) q.SaveVerifiedSubscription(Id(w), $"https://synthetic.invalid/inbox/{hour}/{w}/{i}",
                            secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
                    }
                    phase = "approve-wakes";
                    for (var w = 0; w < 70; w++)
                    {
                        var group = Group(w); var index = Array.IndexOf(group, w);
                        foreach (var offset in new[] { 1, group.Length - 1 })
                        {
                            Guard(); var request = q.RequestConnections(new($"request-{hour}-{w}-{offset}", Id(w),
                                [Id(group[(index + offset) % group.Length])], clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), q.PolicyStatus().Revision)); requests++;
                            // Receipt settlement precedes the scoped decision; no accepted request silently loses its wake.
                            DrainEvents(8);
                            q.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, manager, "scope-" + w % 15);
                        }
                    }
                    Sample("approved"); phase = "messages-wakes";
                    for (var w = 0; w < 70; w++)
                    {
                        var group = Group(w); var recipient = Id(group[(Array.IndexOf(group, w) + 1) % group.Length]);
                        for (var sequence = 0; sequence < 4; sequence++)
                        {
                            Guard(); var request = new SendRequest(recipient, $"message-{hour}-{sequence}", new string('x', payloadBytes), TtlSeconds: 3600);
                            firstSend ??= request; var sent = q.Send(Id(w), request); messages++;
                            if (w == 0 && sequence == 0) Check(q.Send(Id(w), request).MessageId == sent.MessageId,
                                "exact send receipt remains stable within the combined callback workload");
                        }
                    }
                    DrainEvents(70 * 4 * 4); Sample("message-callbacks"); phase = "processing-restart";
                    q = new QueueStore(file, clock);
                    Check(q.CapacityStatus().Enabled, "restart retains the exact explicit capacity state");
                    var processed = 0;
                    for (var w = 0; w < 70; w++)
                        foreach (var message in q.ReadInbox(Id(w)))
                        { Guard(); q.Acknowledge(Id(w), message.MessageId, message.LeaseReceipt); processed++; }
                    Check(processed == 280, "all four messages per worker receive processing ACK after callback receipts and restart");
                    if (hour == targetHours - 1)
                    {
                        phase = "containment-at-audit-boundary";
                        var current = q.CapacityStatus(); var policy = current.Policy!;
                        var charge = q.PreviewCapacityPolicy(policy with { AuditBytes = 1 }).ConfigurationAuditBytes;
                        q.ApplyCapacityPolicy(policy with { AuditBytes = current.Usage.Single(x => x.Name == "audit_bytes").Used
                            + current.ReservedAuditBytes + charge }, current.Revision);
                        var refused = false;
                        try { q.RegisterSession(Binding("must-not-fit", "p0")); }
                        catch (SwitchboardException error) when (error.Code == "backpressure") { refused = true; }
                        Check(refused, "full audit envelope refuses new admission before reserved containment");
                    }
                    for (var w = 0; w < 70; w++) q.CloseSession(Id(w));
                    if (hour == targetHours - 1) { q.CloseSession(manager); q.Revoke(manager); }
                    completed++; Sample("closed"); clock.Advance(TimeSpan.FromHours(1));
                    Console.WriteLine($"COMBINED payload={payloadBytes} hours={completed} messages={messages} callbacks={callbacks} real={started.Elapsed.TotalSeconds:F1}s");
                }
                Check(q.ListSessions().All(s => s.Status is "closed" or "revoked"), "normal exit and security revocation remain possible at the configured audit boundary");
                phase = "original-deadline-compaction"; Guard();
                var retained = Storage(file); var beforePreview = q.CapacityStatus();
                var early = q.PruneRetiredConversations();
                Check(early.EligibleConversations == 0 && Storage(file).Rows["messages"] == messages,
                    "normal closure never skips the original post-expiry retention horizon");
                clock.Advance(TimeSpan.FromDays(8));
                var preview = q.PruneRetiredConversations(limit: 1000);
                Check(preview.EligibleConversations == messages && !preview.Applied
                    && JsonSerializer.Serialize(q.CapacityStatus(), Json) == JsonSerializer.Serialize(beforePreview, Json),
                    "eligible compaction preview changes no capacity counters or audit charges");
                var prunedRequests = q.PruneConnectionRequests();
                var removed = q.PruneRetiredConversations(limit: 1000, apply: true);
                Check(prunedRequests == requests && removed.RemovedMessages == messages && removed.RemovedEvents == messages * 4,
                    "bounded maintenance reclaims every eligible request message and corresponding notification");
                q = new QueueStore(file, clock); var compacted = Storage(file); var capacity = q.CapacityStatus();
                Check(compacted.Rows["messages"] == 0 && compacted.Rows["outbox"] == 0 && compacted.Rows["connection_requests"] == 0
                    && capacity.Usage.Single(x => x.Name == "messages").Used == 0 && capacity.Usage.Single(x => x.Name == "outbox").Used == 0,
                    "restart reconciles reclaimed row capacity with actual message and event storage");
                Check(compacted.Rows["sessions"] == retained.Rows["sessions"] && compacted.Rows["session_profiles"] == retained.Rows["session_profiles"]
                    && !removed.PhysicalErasure && removed.SessionTombstonesRetained,
                    "session and binding tombstones survive compaction without a physical-erasure claim");
                Sample("retained-conversations-pruned");
                clock.Advance(-TimeSpan.FromDays(8) - TimeSpan.FromHours(targetHours));
                q.RegisterSession(firstBinding!); // Exact registration replay cannot reset a terminal identity.
                var denied = 0;
                try { q.Authenticate("synthetic-combined-only-" + firstBinding!.Id); }
                catch (SwitchboardException error) when (error.Code == "unauthorized") { denied++; }
                try { q.Send(firstBinding!.Id, firstSend!); }
                catch (SwitchboardException error) when (error.Code == "unauthorized") { denied++; }
                Check(denied == 2, "clock rollback and exact old registration/send replay cannot revive compacted work");
                clock.Advance(TimeSpan.FromDays(8) + TimeSpan.FromHours(targetHours));

            }
            catch (SizingBound bound) { stop = bound.Code; }
            catch (SwitchboardException error) when (error.Code is "backpressure" or "policy_capacity") { stop = error.Code; }
            catch (Exception error)
            {
                results.Add(new { payloadBytes, targetHours, completedHours = completed, phase, failure = error.GetType().Name,
                    requests, messages, callbacks, sampledPeakDatabaseBytes = peakDatabase, sampledPeakWalBytes = peakWal, observations }); Save("failed"); throw;
            }
            Sample("terminal");
            results.Add(new { payloadBytes, targetHours, completedHours = completed, phase, stop,
                requests, messages, callbacks, sampledPeakDatabaseBytes = peakDatabase, sampledPeakWalBytes = peakWal, observations }); Save(stop is null ? "in_progress" : "partial");
            if (stop is not null) { Environment.ExitCode = 3; Console.WriteLine("COMBINED bounded partial result: " + stop + "; " + jsonPath); return; }
        }
        Save("completed"); Console.WriteLine($"COMBINED {checks} checks passed; results={jsonPath}");
    }
    private static long Bytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
    private sealed class SizingBound(string code) : Exception { public string Code { get; } = code; }
    private sealed record Disk(long DatabaseBytes, long WalBytes, long Pages, long FreePages, Dictionary<string, long> Rows);
    private static Disk Storage(string file)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open();
        long Value(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
        string[] tables = ["sessions", "session_profiles", "manager_scopes", "connection_requests", "managed_routes", "messages", "outbox", "audit", "subscriptions"];
        return new(Bytes(file), Bytes(file + "-wal"), Value("PRAGMA page_count"), Value("PRAGMA freelist_count"),
            tables.ToDictionary(x => x, x => Value("SELECT count(*) FROM " + x)));
    }
}
