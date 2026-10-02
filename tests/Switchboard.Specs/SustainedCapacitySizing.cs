using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

/// <summary>Optional current-product storage experiment: real SQLite and trusted APIs,
/// accelerated clock, synthetic callback receipts, no HTTP/provider or deployed configuration.</summary>
internal static class SustainedCapacitySizing
{
    private const long MiB = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly CapacityPolicy Candidate = new(1, 131072, 65536, 16384, 32768, 100000,
        65536, 4096, 262144, 524288, 262144, 128, 256, 8, 4,
        64 * MiB, 1024 * MiB, 512 * MiB, 512 * MiB, 2L * 1024 * MiB);

    internal static void Run(string root)
    {
        var elapsed = Stopwatch.StartNew(); var results = new List<object>();
        var jsonPath = Path.Combine(root, "sustained-sizing-results.json"); var checks = 0;
        void Check(bool value, string label)
        { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS sustained sizing: " + label); }
        void Save(string status) => File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            schema = 1, status, productionBaseline = "00ad0a86b53df19bf8242a9238a19fa53bfc4851", simulatedDays = 16, workersPerDay = 70, projects = 15, messagesPerWorkerPerDay = 4, payloadDistribution = "three 1KiB messages and one 16KiB message per worker each day",
            synthetic = true, callbacks = "stored and settled through broker APIs; no HTTP transport",
            realProviderRequests = 0, externalCallbacks = 0, fleetPreset = false,
            timeBoundSeconds = 2400, diskStopBytesPerDatabase = 512 * MiB, requiredFreeDiskBytes = 1024 * MiB,
            realSeconds = elapsed.Elapsed.TotalSeconds, checks, results
        }, Json));
        string? Stop(string database)
        {
            if (elapsed.Elapsed >= TimeSpan.FromMinutes(40)) return "runtime_bound";
            if (Bytes(database) + Bytes(database + "-wal") >= 512 * MiB) return "database_disk_bound";
            if (new DriveInfo(root).AvailableFreeSpace < 1024 * MiB) return "free_space_reserve";
            return null;
        }
        foreach (var (payloadBytes, targetDays) in new[] { (1024, 16) })
        {
            var file = Path.Combine(root, "sustained-" + payloadBytes + ".db");
            var clock = new FakeClock(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero)); var q = new QueueStore(file, clock);
            var protector = new SecretProtector(new byte[32]);
            var secret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
            var started = Stopwatch.StartNew(); var phase = "initialize"; string? stop = null;
            var completed = 0; long requests = 0, messages = 0, callbacks = 0, removedMessages = 0, removedRequests = 0, removedEvents = 0;
            SessionBinding? firstBinding = null; SendRequest? firstSend = null;
            var observations = new List<object>(); long peakDatabase = 0, peakWal = 0;
            void Sample(string at)
            {
                var disk = Storage(file); peakDatabase = Math.Max(peakDatabase, disk.DatabaseBytes); peakWal = Math.Max(peakWal, disk.WalBytes);
                observations.Add(new { phase = at, completedDays = completed, requests, messages, callbacks, removedMessages, removedRequests, removedEvents,
                    simulatedAt = clock.GetUtcNow(), realSeconds = started.Elapsed.TotalSeconds, storage = disk, capacity = q.CapacityStatus() });
            }
            void Guard() { var reason = Stop(file); if (reason is not null) throw new SizingBound(reason); }
            SessionBinding Binding(string id, string project, int seconds = 3600) => new(id, "synthetic", project,
                "/synthetic/" + project, QueueStore.HashToken("synthetic-sustained-only-" + id), clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds());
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
                for (var day = 0; day < targetDays; day++)
                {
                    var manager = "synthetic-manager-" + day;
                    q.RegisterSession(Binding(manager, "control", 86400));
                    for (var p = 0; p < 15; p++)
                        q.CreateManagerScope(new($"scope-{day}-{p}", manager, "synthetic-principal", "profile-" + p,
                            ["profile-" + p], clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()), q.PolicyStatus().Revision);
                    // New exact daily manager/scopes; no lifetime extension or identity reuse.
                    for (var p = 0; p < 15; p++)
                        for (var i = 0; i < 8; i++)
                            q.SaveVerifiedSubscription(manager, $"https://synthetic.invalid/approval/{p}/{i}", secret,
                                clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds(), protector, $"scope-{day}-{p}");
                    Check(q.Overview().ActiveSubscriptions == 120, "daily finite manager has120 active callback identities");
                    Guard(); phase = "register-subscribe";
                    string Id(int w) => "worker-" + day + "-" + w;
                    int[] Group(int w) => Enumerable.Range(0, 70).Where(x => x % 15 == w % 15).ToArray();
                    for (var w = 0; w < 70; w++)
                    {
                        Guard(); var binding = Binding(Id(w), "p" + w % 15); firstBinding ??= binding; q.RegisterSession(binding);
                        q.BindWorkerSession(Id(w), "profile-" + w % 15, q.PolicyStatus().Revision);
                        for (var i = 0; i < 4; i++) q.SaveVerifiedSubscription(Id(w), $"https://synthetic.invalid/inbox/{day}/{w}/{i}",
                            secret, clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), protector);
                    }
                    phase = "approve-wakes";
                    for (var w = 0; w < 70; w++)
                    {
                        var group = Group(w); var index = Array.IndexOf(group, w);
                        foreach (var offset in new[] { 1, group.Length - 1 })
                        {
                            Guard(); var request = q.RequestConnections(new($"request-{day}-{w}-{offset}", Id(w),
                                [Id(group[(index + offset) % group.Length])], clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), q.PolicyStatus().Revision)); requests++;
                            // Receipt settlement precedes the scoped decision; no accepted request silently loses its wake.
                            DrainEvents(8);
                            q.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, manager, $"scope-{day}-{w % 15}");
                        }
                    }
                    Sample("approved"); phase = "messages-wakes";
                    for (var w = 0; w < 70; w++)
                    {
                        var group = Group(w); var recipient = Id(group[(Array.IndexOf(group, w) + 1) % group.Length]);
                        for (var sequence = 0; sequence < 4; sequence++)
                        {
                            Guard(); var request = new SendRequest(recipient, $"message-{day}-{sequence}", new string('x', sequence == 3 ? 16384 : payloadBytes), TtlSeconds: 3600);
                            firstSend ??= request; var sent = q.Send(Id(w), request); messages++;
                            if (w == 0 && sequence == 0) Check(q.Send(Id(w), request).MessageId == sent.MessageId,
                                "exact send receipt remains stable within the sustained callback workload");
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
                    for (var w = 0; w < 70; w++) q.CloseSession(Id(w));
                    q.CloseSession(manager);
                    completed++; Sample("closed"); clock.Advance(TimeSpan.FromDays(1));
                    phase = "daily-retention"; Guard();
                    var before = JsonSerializer.Serialize(q.CapacityStatus(), Json);
                    var dailyPreview = q.PruneRetiredConversations(limit: 1000);
                    Check(!dailyPreview.Applied && before == JsonSerializer.Serialize(q.CapacityStatus(), Json),
                        "daily preview preserves exact audit and capacity counters");
                    removedRequests += q.PruneConnectionRequests();
                    var daily = q.PruneRetiredConversations(limit: 1000, apply: true);
                    removedMessages += daily.RemovedMessages; removedEvents += daily.RemovedEvents;
                    q = new QueueStore(file, clock);
                    var measured = Storage(file); var expectedCohorts = Math.Min(completed, 7);
                    Check(measured.Rows["messages"] == expectedCohorts * 280 && measured.Rows["connection_requests"] == expectedCohorts * 140
                        && measured.Rows["outbox"] == expectedCohorts * 2240,
                        "daily arrivals and eligible compaction stabilize at seven retained cohorts");
                    Check(measured.Rows["sessions"] == completed * 71 && measured.Rows["session_profiles"] == completed * 70
                        && measured.Rows["subscriptions"] == completed * 400,
                        "session binding and callback identity tombstones grow explicitly and are not discarded");
                    Sample("daily-maintenance");
                    results.Add(new { targetDays, completedDays = completed, phase, requests, messages, callbacks,
                        removedMessages, removedRequests, removedEvents, sampledPeakDatabaseBytes = peakDatabase,
                        sampledPeakWalBytes = peakWal, observations });
                    Save("in_progress"); results.Clear();

                    Console.WriteLine($"SUSTAINED payload={payloadBytes} days={completed} messages={messages} callbacks={callbacks} real={started.Elapsed.TotalSeconds:F1}s");
                }
                Check(q.ListSessions().Count(x => x.Status == "closed") == 1136,
                    "sixteen daily cohorts retain1120 worker and16 manager identities");
                phase = "final-drain"; Guard(); clock.Advance(TimeSpan.FromDays(8));
                removedRequests += q.PruneConnectionRequests();
                for (var batch = 0; batch < 3; batch++)
                {
                    Guard(); var removed = q.PruneRetiredConversations(limit: 1000, apply: true);
                    removedMessages += removed.RemovedMessages; removedEvents += removed.RemovedEvents;
                }
                q = new QueueStore(file, clock); var compacted = Storage(file);
                Check(compacted.Rows["messages"] == 0 && compacted.Rows["outbox"] == 0 && compacted.Rows["connection_requests"] == 0
                    && removedMessages == 4480 && removedRequests == 2240 && removedEvents == 17920,
                    "final idle retention drains all 4480 messages and 2240 approvals without deleting tombstones");
                Check(compacted.Rows["sessions"] == 1136 && compacted.Rows["session_profiles"] == 1120 && compacted.Rows["subscriptions"] == 6400,
                    "final idle maintenance leaves finite growing identity history explicit");
                Sample("final-retention-drain");
                clock.Advance(-TimeSpan.FromDays(24));
                q.RegisterSession(firstBinding!);
                var denied = 0;
                try { q.Authenticate("synthetic-sustained-only-" + firstBinding!.Id); }
                catch (SwitchboardException error) when (error.Code == "unauthorized") { denied++; }
                try { q.Send(firstBinding!.Id, firstSend!); }
                catch (SwitchboardException error) when (error.Code == "unauthorized") { denied++; }
                Check(denied == 2, "restart and clock rollback cannot revive compacted identity or dedupe authority");
                clock.Advance(TimeSpan.FromDays(24));

            }
            catch (SizingBound bound) { stop = bound.Code; }
            catch (SwitchboardException error) when (error.Code is "backpressure" or "policy_capacity") { stop = error.Code; }
            catch (Exception error)
            {
                results.Add(new { payloadBytes, targetDays, completedDays = completed, phase, failure = error.GetType().Name,
                    requests, messages, callbacks, sampledPeakDatabaseBytes = peakDatabase, sampledPeakWalBytes = peakWal, observations }); Save("failed"); throw;
            }
            Sample("terminal");
            results.Add(new { payloadBytes, targetDays, completedDays = completed, phase, stop,
                requests, messages, callbacks, sampledPeakDatabaseBytes = peakDatabase, sampledPeakWalBytes = peakWal, observations }); Save(stop is null ? "in_progress" : "partial");
            if (stop is not null) { Environment.ExitCode = 3; Console.WriteLine("SUSTAINED bounded partial result: " + stop + "; " + jsonPath); return; }
        }
        Save("completed"); Console.WriteLine($"SUSTAINED {checks} checks passed; results={jsonPath}");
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
