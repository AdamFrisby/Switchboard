using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class WorkerAdmissionCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "worker admission: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var f = new Fixture(root, "basic"); var q = f.Store; var request = f.Prepare();
        Check(request.Sender is { Harness: "synthetic-worker", Project: "project-a", Workspace: "/trusted/a" } && request.SenderProfile == "worker" && request.State == "pending",
            "one command derives exact binding from trusted profile and creates pending request");
        Check(q.Authenticate(Fixture.Token("new-worker")) == "new-worker" && q.ListRoutes().Count == 0, "prepared credential authenticates its exact session with no implicit route");
        var waiting = q.InspectWorkerRequest(request.Id, request.Fingerprint);
        Check(!waiting.Ready && waiting.BlockedBy == "pending", "runner can inspect pending approval without polling model tools");
        var auditCount = q.PolicyAudit(limit: 100).Count;
        Check(f.Prepare().Fingerprint == request.Fingerprint && q.PolicyAudit(limit: 100).Count == auditCount && q.ListSessions().Count == 3,
            "exact preparation retry preserves receipt and creates no additional session or audit");
        Denied(() => q.InspectWorkerRequest(request.Id, new string('0', 64)), "request_conflict", "status must bind the saved exact fingerprint");
        Denied(() => q.PrepareWorker("worker", "new-worker", QueueStore.HashToken(Fixture.Token("changed")), f.SessionExpiry, f.Request()),
            "immutable_binding", "same session cannot substitute a credential on retry");
        Denied(() => q.PrepareWorker("worker", "someone-else", QueueStore.HashToken(Fixture.Token("someone-else")), f.SessionExpiry, f.Request()),
            "invalid_request", "request sender cannot differ from the session being prepared");
        Denied(() => q.Send("new-worker", new("recipient", "before-approval", "synthetic")), "route_denied", "pending preparation cannot send");
        f.Approve(request);
        Check(q.InspectWorkerRequest(request.Id, request.Fingerprint.ToLowerInvariant()).Ready, "exact approved live route becomes ready");
        Check(f.Prepare().State == "approved" && q.ListRoutes().Count == 1, "preparation replay cannot duplicate an approved route");
        q.CloseSession("manager");
        Check(new QueueStore(f.Path, f.Clock).InspectWorkerRequest(request.Id, request.Fingerprint).Ready, "normal manager Close and restart retain original bounded approval readiness");
        q.RevokeManagerScope("scope");
        Check(!q.InspectWorkerRequest(request.Id, request.Fingerprint).Ready && q.ListRoutes().Count == 0, "delegation revocation removes launch readiness");
        f.Prepare();
        Check(!q.InspectWorkerRequest(request.Id, request.Fingerprint).Ready && q.ListRoutes().Count == 0, "preparation retry never recreates a removed approved route");

        var replaced = new Fixture(root, "owner-replacement"); var old = replaced.Prepare(); replaced.Approve(old);
        replaced.Store.SetRoute("new-worker", "recipient", true);
        Check(replaced.Store.ListRoutes().Count == 1 && replaced.Store.InspectWorkerRequest(old.Id, old.Fingerprint).BlockedBy == "approval_route_unavailable",
            "independent owner replacement route is not falsely attributed to old approval proof");
        var unrelated = new Fixture(root, "unrelated-change"); var accepted = unrelated.Prepare(); unrelated.Approve(accepted);
        unrelated.Store.PutWorkerProfile(new("unrelated", "synthetic-worker", "other", "/trusted/other"), unrelated.Revision);
        Check(unrelated.Store.InspectWorkerRequest(accepted.Id, accepted.Fingerprint).Ready, "unrelated policy revision does not undo an existing valid grant");
        Denied(() => unrelated.Store.PrepareWorker("worker", "new-worker", QueueStore.HashToken(Fixture.Token("new-worker")), unrelated.SessionExpiry,
            new(accepted.Id, "new-worker", ["recipient"], accepted.ExpiresAt, accepted.PolicyRevision)), "policy_changed",
            "exact preparation retry after policy edit must reconcile through its saved status receipt");
        Check(unrelated.Store.InspectWorkerRequest(accepted.Id, accepted.Fingerprint).Ready && unrelated.Store.PolicyStatus().Requests == 1,
            "failed preparation replay leaves the already-approved request intact for reconciliation");
        var stale = new Fixture(root, "stale-revision"); var revision = stale.Revision;
        stale.Store.PutWorkerProfile(new("unrelated", "synthetic-worker", "other", "/trusted/other"), revision);
        Denied(() => stale.Store.PrepareWorker("worker", "new-worker", QueueStore.HashToken(Fixture.Token("new-worker")), stale.SessionExpiry,
            stale.Request() with { PolicyRevision = revision }), "policy_changed", "stale preparation revision fails before partial registration");
        Check(stale.Store.ListSessions().Count == 2 && stale.Store.PolicyStatus().Requests == 0, "stale request leaves no partial worker or request");
        var profileChange = new Fixture(root, "profile-change"); var pinned = profileChange.Prepare(); profileChange.Approve(pinned);
        profileChange.Store.PutWorkerProfile(new("worker", "synthetic-worker", "project-a", "/trusted/replacement"), profileChange.Revision);
        Check(!profileChange.Store.InspectWorkerRequest(pinned.Id, pinned.Fingerprint).Ready, "changed trusted workspace fences old worker readiness");

        foreach (var failure in new[] { "missing-recipient", "missing-ceiling", "long-route", "long-session", "invalid-hash", "wrong-request" })
        {
            var broken = new Fixture(root, failure); var requested = broken.Request(); var expiry = broken.SessionExpiry; var hash = QueueStore.HashToken(Fixture.Token("new-worker"));
            string code;
            switch (failure)
            {
                case "missing-recipient": requested = requested with { Recipients = ["unknown"] }; code = "unauthorized"; break;
                case "missing-ceiling": broken.Store.SetProfileCeiling("worker", "recipient-profile", false, broken.Revision); requested = broken.Request(); code = "scope_exceeds_ceiling"; break;
                case "long-route": requested = requested with { ExpiresAt = expiry + 1 }; code = "invalid_request"; break;
                case "long-session": expiry = broken.Clock.GetUtcNow().AddDays(2).ToUnixTimeSeconds(); code = "invalid_binding"; break;
                case "invalid-hash": hash = "invalid"; code = "invalid_binding"; break;
                default: requested = requested with { Recipients = [] }; code = "invalid_request"; break;
            }
            var priorAudit = Scalar(broken.Path, "SELECT count(*) FROM audit");
            Denied(() => broken.Store.PrepareWorker("worker", "new-worker", hash, expiry, requested), code, "invalid preparation fails: " + failure);
            Check(broken.Store.ListSessions().Count == 2 && broken.Store.PolicyStatus().Requests == 0 &&
                Scalar(broken.Path, "SELECT count(*) FROM session_profiles") == "1" && Scalar(broken.Path, "SELECT count(*) FROM audit") == priorAudit,
                "single transaction leaves no registration, binding, request or audit residue: " + failure);
        }
        var expired = new Fixture(root, "expired-request"); var expiring = expired.Prepare(); expired.Approve(expiring);
        expired.Clock.Advance(TimeSpan.FromMinutes(11));
        Check(!expired.Store.InspectWorkerRequest(expiring.Id, expiring.Fingerprint).Ready && expired.Store.ListRoutes().Count == 0,
            "status cannot renew the original approval deadline");
        Denied(() => expired.Prepare(), "invalid_request", "expired request cannot be renewed through exact preparation replay");
        var revoked = new Fixture(root, "revoked-worker"); var once = revoked.Prepare(); revoked.Approve(once); revoked.Store.Revoke("new-worker");
        Check(!revoked.Store.InspectWorkerRequest(once.Id, once.Fingerprint).Ready, "security-revoked worker is never launch-ready");
        Denied(() => revoked.Prepare(), "unauthorized", "preparation cannot rehabilitate a revoked session");
        var concurrent = new Fixture(root, "concurrent");
        var outputs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => concurrent.Prepare())));
        Check(outputs.All(x => x.Fingerprint == outputs[0].Fingerprint) && concurrent.Store.ListSessions().Count == 3 && concurrent.Store.PolicyStatus().Requests == 1,
            "concurrent exact preparations commit one session and one request");
        var wake = new Fixture(root, "approval-wake"); var protector = new SecretProtector(new byte[32]);
        wake.Store.SaveVerifiedSubscription("manager", "https://callbacks.example.com/worker-admission",
            "whsec_" + Convert.ToBase64String(new byte[32]), wake.SessionExpiry, protector, "scope");
        var wakeRequest = wake.Prepare(); var delivery = wake.Store.ClaimEvent(protector);
        Check(delivery?.ApprovalRequestId == wakeRequest.Id && delivery.ScopeId == "scope" && delivery.MessageId is null,
            "atomic worker preparation wakes its scoped manager through the existing approval outbox");
        wake.Prepare();
        Check(Scalar(wake.Path, "SELECT count(*) FROM outbox") == "1" && wake.Store.ClaimEvent(protector) is null,
            "exact preparation retry never duplicates or resets an already leased approval wake");

        var cli = new Fixture(root, "cli"); var stdout = new StringWriter(); var stderr = new StringWriter();
        var arguments = new[] { cli.Path, "worker-prepare", "--profile", "worker", "--session", "new-worker", "--token-env", "SYNTHETIC_TOKEN",
            "--session-expires-at", DateTimeOffset.FromUnixTimeSeconds(cli.SessionExpiry).ToString("O"), "--request", "request",
            "--recipients", "recipient", "--expires-at", DateTimeOffset.FromUnixTimeSeconds(cli.RouteExpiry).ToString("O"), "--revision", cli.Revision.ToString() };
        Check(OperatorCli.Run(arguments, stdout, stderr, name => name == "SYNTHETIC_TOKEN" ? Fixture.Token("new-worker") : null, cli.Clock) == 0,
            "CLI prepares worker without hand JSON or repeated project/workspace fields");
        using var prepared = JsonDocument.Parse(stdout.ToString()); var fingerprint = prepared.RootElement.GetProperty("fingerprint").GetString()!;
        Check(!stdout.ToString().Contains(Fixture.Token("new-worker"), StringComparison.Ordinal) &&
            !stdout.ToString().Contains(QueueStore.HashToken(Fixture.Token("new-worker")), StringComparison.Ordinal), "preparation receipt exposes neither credential nor hash");
        stdout.GetStringBuilder().Clear(); stderr.GetStringBuilder().Clear();
        Check(OperatorCli.Run([cli.Path, "worker-status", "request", "--fingerprint", fingerprint], stdout, stderr, clock: cli.Clock) == 0 &&
            !JsonDocument.Parse(stdout.ToString()).RootElement.GetProperty("ready").GetBoolean(), "CLI distinguishes successful pending inspection from launch readiness");
        cli.Approve(cli.Store.ListConnectionRequests().Single());
        stdout.GetStringBuilder().Clear(); stderr.GetStringBuilder().Clear();
        Check(OperatorCli.Run([cli.Path, "worker-status", "request", "--fingerprint", fingerprint], stdout, stderr, clock: cli.Clock) == 0 &&
            JsonDocument.Parse(stdout.ToString()).RootElement.GetProperty("ready").GetBoolean(), "CLI completes the exact request-to-approval workflow");
    }

    private static string? Scalar(string path, string sql)
    { using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar()); }
    private sealed class Fixture
    {
        internal FakeClock Clock { get; } = new(DateTimeOffset.UtcNow);
        internal string Path { get; }
        internal QueueStore Store { get; }
        internal long SessionExpiry { get; }
        internal long RouteExpiry { get; }
        internal long Revision => Store.PolicyStatus().Revision;
        internal static string Token(string id) => "synthetic-worker-preparation-000000-" + id;
        internal Fixture(string root, string name)
        {
            Path = System.IO.Path.Combine(root, "worker-admission-" + name + ".db"); Store = new(Path, Clock);
            SessionExpiry = Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(); RouteExpiry = Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds();
            Store.PutWorkerProfile(new("worker", "synthetic-worker", "project-a", "/trusted/a"), Revision);
            Store.PutWorkerProfile(new("recipient-profile", "synthetic-reviewer", "project-b", "/trusted/b"), Revision);
            Store.RegisterSession(new("recipient", "synthetic-reviewer", "project-b", "/trusted/b", QueueStore.HashToken(Token("recipient")), SessionExpiry));
            Store.RegisterSession(new("manager", "synthetic-manager", "management", "/trusted/manager", QueueStore.HashToken(Token("manager")), SessionExpiry));
            Store.BindWorkerSession("recipient", "recipient-profile", Revision);
            Store.SetProfileCeiling("worker", "recipient-profile", true, Revision);
            Store.CreateManagerScope(new("scope", "manager", "owner-pinned-manager", "worker", ["recipient-profile"], SessionExpiry), Revision);
        }
        internal ConnectionRequest Request() => new("request", "new-worker", ["recipient"], RouteExpiry, Revision);
        internal ConnectionApproval Prepare() => Store.PrepareWorker("worker", "new-worker", QueueStore.HashToken(Token("new-worker")), SessionExpiry, Request());
        internal void Approve(ConnectionApproval request) => Store.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, "manager", "scope");
    }
}
