using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

/// <summary>Optional accelerated synthetic sizing of existing defaults, not a load SLA or a preset.
/// Real SQLite APIs/IO, fake wall clock, no HTTP callbacks, model, provider or live registry.</summary>
internal static class SizingAssessment
{
    internal static void Run(string root)
    {
        var whole = Stopwatch.StartNew();
        var results = new List<object>();
        void Deadline() { if (whole.Elapsed > TimeSpan.FromMinutes(5)) throw new Exception("Sizing exceeded its five-minute bound"); }
        static SessionBinding Binding(string id, FakeClock clock, string project = "p", int seconds = 3600)
            => new(id, "synthetic", project, "/synthetic/" + project, QueueStore.HashToken("synthetic-sizing-only-" + id), clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds());
        static object Storage(string file)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open();
            object Value(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar()!; }
            var tables = new[] { "sessions", "session_profiles", "manager_scopes", "connection_requests", "managed_routes", "messages", "outbox", "audit", "subscriptions" };
            return new { databaseBytes = new FileInfo(file).Length, walBytes = File.Exists(file + "-wal") ? new FileInfo(file + "-wal").Length : 0,
                pages = Value("PRAGMA page_count"), freePages = Value("PRAGMA freelist_count"),
                rows = tables.ToDictionary(x => x, x => Value("SELECT count(*) FROM " + x)),
                policyJsonBytes = Value("SELECT COALESCE(sum(length(CAST(body AS BLOB))),0) FROM (SELECT body FROM worker_profiles UNION ALL SELECT body FROM manager_scopes UNION ALL SELECT body FROM connection_requests)") };
        }
        static void Profile(QueueStore q, string id, string project = "p")
        { q.PutWorkerProfile(new(id, "synthetic", project, "/synthetic/" + project), q.PolicyStatus().Revision); q.SetProfileCeiling(id, id, true, q.PolicyStatus().Revision); }

        // 70 simultaneous workers, 15 projects, hourly replacement, two separately approved peers,
        // one 1-KiB processed message per worker/hour, manager refresh once per simulated day.
        {
            var file = Path.Combine(root, "hourly-fleet.db"); var clock = new FakeClock(DateTimeOffset.UtcNow); var q = new QueueStore(file, clock);
            for (var p = 0; p < 15; p++) Profile(q, "profile-" + p, "p" + p);
            var elapsed = Stopwatch.StartNew(); var completed = 0; var approvals = 0; var timings = new List<double>(); string? failure = null;
            string manager = ""; var stage = "";
            try
            {
                for (var hour = 0; hour < 64; hour++)
                {
                    Deadline(); var batch = Stopwatch.StartNew();
                    if (hour % 24 == 0)
                    {
                        manager = "manager-day-" + hour / 24; q.RegisterSession(Binding(manager, clock, "control", 86400));
                        for (var p = 0; p < 15; p++)
                            q.CreateManagerScope(new("scope-" + hour / 24 + "-" + p, manager, "synthetic-owner-manager", "profile-" + p,
                                ["profile-" + p], clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds()), q.PolicyStatus().Revision);
                    }
                    string Id(int w) => "worker-" + hour + "-" + w;
                    int[] Group(int w) => Enumerable.Range(0, 70).Where(x => x % 15 == w % 15).ToArray();
                    stage = "register-bind";
                    for (var worker = 0; worker < 70; worker++)
                    { q.RegisterSession(Binding(Id(worker), clock, "p" + worker % 15)); q.BindWorkerSession(Id(worker), "profile-" + worker % 15, q.PolicyStatus().Revision); }
                    stage = "request-decide";
                    for (var worker = 0; worker < 70; worker++)
                    {
                        var group = Group(worker); var index = Array.IndexOf(group, worker);
                        foreach (var offset in new[] { 1, group.Length - 1 })
                        {
                            var request = q.RequestConnections(new("request-" + hour + "-" + worker + "-" + offset, Id(worker), [Id(group[(index + offset) % group.Length])],
                                clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(), q.PolicyStatus().Revision));
                            q.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, manager, "scope-" + hour / 24 + "-" + worker % 15); approvals++;
                        }
                    }
                    stage = "send-read-ack-close";
                    for (var worker = 0; worker < 70; worker++)
                    {
                        var group = Group(worker); var next = group[(Array.IndexOf(group, worker) + 1) % group.Length];
                        q.Send(Id(worker), new(Id(next), "sizing-" + hour, new string('s', 1024), TtlSeconds: 600));
                    }
                    for (var worker = 0; worker < 70; worker++)
                        foreach (var message in q.ReadInbox(Id(worker))) q.Acknowledge(Id(worker), message.MessageId, message.LeaseReceipt);
                    for (var worker = 0; worker < 70; worker++) q.CloseSession(Id(worker));
                    if (hour % 24 == 23) q.CloseSession(manager);
                    completed++; timings.Add(batch.Elapsed.TotalMilliseconds); clock.Advance(TimeSpan.FromHours(1));
                    if (completed % 5 == 0) Console.WriteLine($"SIZING completed {completed} hourly cohorts; {approvals} requests; {elapsed.Elapsed.TotalSeconds:F1}s real elapsed");
                }
            }
            catch (SwitchboardException error) when (error.Code is "policy_capacity" or "backpressure") { failure = error.Code; }
            if (failure is null) throw new Exception("Expected bounded default admission to stop the hourly workload");
            var sorted = timings.Order().ToArray();
            results.Add(new { scenario = "70-hourly-workers-15-projects-two-requests-daily-manager", completedHours = completed,
                acceptedApprovals = approvals, stopStage = stage, stopCode = failure, realSeconds = elapsed.Elapsed.TotalSeconds,
                completedCohortP50Ms = sorted[sorted.Length / 2], completedCohortP95Ms = sorted[(int)((sorted.Length - 1) * .95)], storage = Storage(file) });
        }
        {
            Deadline(); var file = Path.Combine(root, "bindings.db"); var clock = new FakeClock(DateTimeOffset.UtcNow); var q = new QueueStore(file, clock); Profile(q, "p");
            var elapsed = Stopwatch.StartNew(); var bound = 0; string? failure = null;
            try
            {
                for (var i = 0; i < 10002; i++)
                {
                    if (i % 100 == 0) Deadline(); var id = "binding-" + i;
                    q.RegisterSession(Binding(id, clock)); q.BindWorkerSession(id, "p", q.PolicyStatus().Revision); q.CloseSession(id); bound++;
                }
            }
            catch (SwitchboardException error) when (error.Code == "policy_capacity") { failure = error.Code; }
            if (bound != 10000 || failure is null) throw new Exception("Unexpected binding limit");
            results.Add(new { scenario = "terminal-binding-retention", acceptedBindings = bound, stopCode = failure, realSeconds = elapsed.Elapsed.TotalSeconds, storage = Storage(file) });
        }
        {
            Deadline(); var file = Path.Combine(root, "manager-scopes.db"); var clock = new FakeClock(DateTimeOffset.UtcNow); var q = new QueueStore(file, clock); Profile(q, "p");
            q.RegisterSession(Binding("manager", clock)); var count = 0; string? failure = null;
            try { for (; count < 258; count++) q.CreateManagerScope(new("scope-" + count, "manager", "synthetic-manager", "p", ["p"], clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds()), q.PolicyStatus().Revision); }
            catch (SwitchboardException error) when (error.Code == "policy_capacity") { failure = error.Code; }
            if (count != 256 || failure is null) throw new Exception("Unexpected manager-scope limit");
            results.Add(new { scenario = "manager-scope-capacity", acceptedScopes = count, stopCode = failure, storage = Storage(file) });
            var protector = new SecretProtector(new byte[32]); var subscriptions = 0; string? subscriptionFailure = null;
            try
            {
                for (; subscriptions < 15; subscriptions++) q.SaveVerifiedSubscription("manager", "https://synthetic.invalid/callback", "whsec_" + Convert.ToBase64String(new byte[32]),
                    clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(), protector, "scope-" + subscriptions);
            }
            catch (SwitchboardException error) when (error.Code == "backpressure") { subscriptionFailure = error.Code; }
            if (subscriptions != 4 || subscriptionFailure is null) throw new Exception("Unexpected scoped callback limit");
            results.Add(new { scenario = "one-manager-fifteen-scope-callbacks-storage-only", acceptedCallbacks = subscriptions, requestedCallbacks = 15,
                stopCode = subscriptionFailure, verificationTransportExercised = false, externalCallbacks = 0, storage = Storage(file) });
        }
        var record = new { schema = 1, expectedDefaultPolicyBaseline = "25918eaa42939ed80fb9bcbeff0bdd965d93c3de", settings = "unchanged defaults", synthetic = true, realTimeSeconds = whole.Elapsed.TotalSeconds,
            fixture = "sequential trusted QueueStore APIs and real SQLite IO; accelerated expiry clock; not HTTP/model or sustained-performance SLA", results };
        var json = JsonSerializer.Serialize(record, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        File.WriteAllText(Path.Combine(root, "sizing-results.json"), json); Console.WriteLine(json);
    }
}
