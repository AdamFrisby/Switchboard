using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard;

internal static class ApprovalCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        void Check(bool ok, string label) => check(ok, "approval: " + label);
        void Denied(Action action, string code, string label)
        { try { action(); } catch (SwitchboardException error) when (error.Code == code) { Check(true, label); return; } throw new Exception("Expected " + code + ": " + label); }
        var f = new Fixture(root, "baseline"); var q = f.Store;
        Check(q.ManagementScopes("a").Count == 0, "ordinary worker has no management delegation");
        Check(q.ManagementScopes("manager").Single().Scope.Principal == "owner-approved-manager", "manager principal comes from owner scope");
        var request = f.Request("one");
        Check(request.State == "pending" && q.ListRoutes().Count == 0, "trusted registration request confers no connection authority");
        Check(q.ListConnectionRequests("manager", "scope").Single().Sender.Workspace == "/synthetic/a"
            && request.Recipients.Single().Id == "b", "manager reviews trusted binding and exact recipient");
        var serialized = JsonSerializer.Serialize(request);
        Check(!serialized.Contains("TokenHash", StringComparison.OrdinalIgnoreCase) && !serialized.Contains(Fixture.Token("a"), StringComparison.Ordinal), "approval display omits credentials and hashes");
        Denied(() => q.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, "a", "scope"), "management_denied", "worker cannot claim the manager's scope");
        Denied(() => q.DecideConnection(request.Id, new string('0', 64), request.PolicyRevision, true, "manager", "scope"), "request_conflict", "decision must bind the exact displayed fingerprint");
        Denied(() => q.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision - 1, true, "manager", "scope"), "request_conflict", "decision cannot substitute a policy revision");
        var approved = f.Approve(request);
        Check(approved.State == "approved" && q.ListRoutes().SequenceEqual([new RouteView("a", "b")]), "scoped decision creates only the requested one-way route");
        var replayed = f.Approve(request);
        Check(replayed.State == approved.State && replayed.Fingerprint == approved.Fingerprint && q.ListRoutes().Count == 1,
            "identical decision replay creates no new authority");
        Denied(() => q.Send("a2", new("b", "unapproved-sibling", "data")), "route_denied", "same harness and profile do not inherit another exact session's route");
        Denied(() => q.Send("b", new("a", "unapproved-reverse", "data")), "route_denied", "approval never creates the reverse route");
        var sent = q.Send("a", new("b", "managed", "retained until authority deadline", TtlSeconds: 3600));
        var lease = q.ReadInbox("b").Single();
        Check(lease.ExpiresAt == request.ExpiresAt, "managed authority caps the immutable message deadline");
        q = f.Reopen();
        Check(q.ListRoutes().Count == 1 && q.ListConnectionRequests().Single().Fingerprint == request.Fingerprint, "restart retains the exact decision and route");
        Check(q.Send("a", new("b", "managed", "retained until authority deadline", TtlSeconds: 3600)).Duplicate, "managed route preserves durable message dedupe");
        q.Acknowledge("b", sent.MessageId, lease.LeaseReceipt);
        Check(q.Status("a", sent.MessageId).Processed, "ordinary messaging and lease ACK work after approval");
        q.RevokeConnection(request.Id, "manager", "scope");
        Check(q.ListRoutes().Count == 0, "delegated revoke removes its own managed route");
        var auditCount = q.PolicyAudit(limit: 100).Count; q.RevokeConnection(request.Id, "manager", "scope");
        Check(q.PolicyAudit(limit: 100).Count == auditCount, "replayed revoke does not grow the audit log");
        Denied(() => f.Approve(request), "request_decided", "revoked approval cannot be replayed into a grant");

        var scopes = new Fixture(root, "scope-fences");
        var foreign = scopes.Request("other-project", recipient: "c");
        Check(scopes.Store.ListConnectionRequests("manager", "scope").Count == 0, "cross-project request outside scope is hidden from the manager");
        Denied(() => scopes.Approve(foreign), "management_denied", "owner ceiling alone does not expand delegated manager recipient scope");
        var self = scopes.Request("manager-self", recipient: "manager");
        Denied(() => scopes.Approve(self), "management_denied", "manager cannot approve new access to itself");
        Denied(() => scopes.Store.CreateManagerScope(scopes.Scope with { RecipientProfiles = ["r", "other"] }, scopes.Revision), "immutable_scope", "scope IDs cannot be broadened");
        Denied(() => scopes.Store.BindWorkerSession("a", "r", scopes.Revision), "profile_binding_mismatch", "project/workspace labels cannot impersonate a trusted profile");
        var denied = scopes.Request("denial");
        var no = scopes.Store.DecideConnection(denied.Id, denied.Fingerprint, denied.PolicyRevision, false, "manager", "scope");
        Check(no.State == "denied" && scopes.Store.ListRoutes().Count == 0, "denial is durable and creates no route");
        Denied(() => scopes.Approve(denied), "request_decided", "deny cannot be changed to approve through replay");
        var siblings = new Fixture(root, "same-principal");
        siblings.Store.CreateManagerScope(siblings.Scope with { Id = "sibling-scope", ManagerSession = "b2" }, siblings.Revision);
        var siblingRequest = siblings.Request("self-by-sibling", recipient: "b2");
        Denied(() => siblings.Approve(siblingRequest), "management_denied", "manager cannot grant access to another owner-pinned session of its own principal");
        Check(siblings.Store.ListConnectionRequests("manager", "scope").Count == 0, "sibling principal requests are excluded from delegated management listing");

        var stale = new Fixture(root, "policy-revision"); var old = stale.Request("old-policy");
        stale.Store.PutWorkerProfile(new("unrelated", "synthetic", "project-x", "/synthetic/x"), stale.Revision);
        Denied(() => stale.Approve(old), "policy_changed", "an owner policy change fences pending decisions");
        var changed = new Fixture(root, "profile-revision"); var before = changed.Request("before-profile-edit");
        changed.Store.PutWorkerProfile(new("s", "synthetic", "project-a", "/synthetic/a", 500), changed.Revision);
        Denied(() => changed.Approve(before), "management_denied", "manager scope is pinned to trusted profile revisions");
        Denied(() => changed.Store.BindWorkerSession("a", "s", changed.Revision), "immutable_binding", "old session cannot be rebound to a changed profile revision");
        var disclosure = new Fixture(root, "historical-disclosure"); disclosure.Request("old-project-request");
        disclosure.Store.PutWorkerProfile(new("r", "synthetic", "replacement-project", "/synthetic/replacement", 1200), disclosure.Revision);
        disclosure.Store.CreateManagerScope(disclosure.Scope with { Id = "replacement-scope" }, disclosure.Revision);
        Check(disclosure.Store.ListConnectionRequests("manager", "replacement-scope").Count == 0,
            "new profile revision scope cannot disclose historical project/workspace request metadata");
        disclosure.Store.RegisterSession(new("replacement-b", "synthetic", "replacement-project", "/synthetic/replacement",
            QueueStore.HashToken(Fixture.Token("replacement-b")), disclosure.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()));
        disclosure.Store.BindWorkerSession("replacement-b", "r", disclosure.Revision);
        disclosure.Request("new-project-request", recipient: "replacement-b");
        Check(disclosure.Store.ListConnectionRequests("manager", "replacement-scope").Single().Id == "new-project-request",
            "revised manager scope can inspect only correctly rebound current work");
        var changedBody = new Fixture(root, "request-fingerprint"); var frozen = changedBody.Request("immutable");
        Denied(() => changedBody.Store.RequestConnections(new("immutable", "a", ["b2"], frozen.ExpiresAt, frozen.PolicyRevision)), "request_conflict", "request ID cannot select new recipients");

        var closed = new Fixture(root, "manager-close"); var preserved = closed.Request("normal-exit"); closed.Approve(preserved);
        closed.Store.CloseSession("manager");
        Check(closed.Store.Send("a", new("b", "after-manager-exit", "asynchronous approved work")).MessageId.Length > 0,
            "normal manager close preserves already approved finite worker routes");
        Denied(() => closed.Store.ManagementScopes("manager"), "unauthorized", "closed manager has no further management tool authority");
        closed.Reopen();
        Check(closed.Store.ReadInbox("b").Single().ExpiresAt == preserved.ExpiresAt, "normal manager exit and restart never extend original authority deadline");
        closed.Clock.Advance(TimeSpan.FromSeconds(301));
        Check(closed.Store.ReadInbox("b").Count == 0 && closed.Store.ListRoutes().Count == 0, "approved connection expires without the manager being online");
        var senderClosed = new Fixture(root, "sender-close"); var closingRequest = senderClosed.Request("accepted-before-exit"); senderClosed.Approve(closingRequest);
        senderClosed.Store.Send("a", new("b", "offline", "accepted before worker exit")); senderClosed.Store.CloseSession("a"); senderClosed.Reopen();
        Check(senderClosed.Store.ReadInbox("b").Single().ExpiresAt == closingRequest.ExpiresAt,
            "worker Close preserves accepted outgoing work under the original managed authority deadline");
        senderClosed.Clock.Advance(TimeSpan.FromSeconds(301));
        Check(senderClosed.Store.ReadInbox("b").Count == 0, "worker closure cannot extend separately explicit route authority");

        foreach (var revokeScope in new[] { false, true })
        {
            var revoked = new Fixture(root, "security-revoke-" + revokeScope); var work = revoked.Request("revoke"); revoked.Approve(work);
            var queued = revoked.Store.Send("a", new("b", "before-revocation", "cancelled work"));
            if (revokeScope) revoked.Store.RevokeManagerScope("scope"); else revoked.Store.Revoke("manager");
            revoked.Store.CloseSession("manager"); revoked.Reopen();
            Check(revoked.Store.ListRoutes().Count == 0 && revoked.Store.ReadInbox("b").Count == 0, "security revocation cancels derived routes and survives later normal exit/restart");
            Check(revoked.Store.Status("a", queued.MessageId).State == "revoked", "explicit authority revocation cancels accepted unprocessed work");
        }
        var owner = new Fixture(root, "owner-override"); var overridden = owner.Request("owner-route"); owner.Approve(overridden);
        var formerlyManaged = owner.Store.Send("a", new("b", "old-managed-authority", "must cancel"));
        owner.Store.SetRoute("a", "b", true);
        var independentlyOwned = owner.Store.Send("a", new("b", "independent-owner-message", "must remain"));
        owner.Store.RevokeManagerScope("scope");
        Check(owner.Store.Status("a", formerlyManaged.MessageId).State == "revoked"
            && owner.Store.ReadInbox("b").Single().MessageId == independentlyOwned.MessageId,
            "revocation follows admission provenance after owner route replacement and preserves independent messages");
        Check(owner.Store.Send("a", new("b", "owner-authority", "explicit owner action")).MessageId.Length > 0,
            "manager revocation cannot remove separately owner-approved routing");
        foreach (var cause in new[] { "request", "scope", "session" })
        {
            var handover = new Fixture(root, "handover-revoke-" + cause); var original = handover.Request("original"); handover.Approve(original);
            var derived = handover.Store.Send("a", new("b", "before-handover", "derived old authority"));
            handover.Store.Handover("b", "b2"); handover.Store.SetRoute("a", "b2", true);
            var independent = handover.Store.Send("a", new("b2", "new-owner-authority", "independent work"));
            if (cause == "request") handover.Store.RevokeConnection(original.Id, "manager", "scope");
            else if (cause == "scope") handover.Store.RevokeManagerScope("scope");
            else handover.Store.Revoke("manager");
            handover.Reopen();
            Check(handover.Store.Status("a", derived.MessageId).State == "revoked"
                && handover.Store.ReadInbox("b2").Single().MessageId == independent.MessageId,
                "handover-before-" + cause + "-revocation cancels only work admitted under the old approval");
        }
        var dead = new Fixture(root, "dead-letter-revocation", new(MaxProcessingAttempts: 1, LeaseSeconds: 1));
        var deadApproval = dead.Request("dead-approval"); dead.Approve(deadApproval);
        var deadMessage = dead.Store.Send("a", new("b", "dead", "unprocessed under revoked authority"));
        dead.Store.ReadInbox("b"); dead.Clock.Advance(TimeSpan.FromSeconds(2)); dead.Store.ReadInbox("b");
        Check(dead.Store.Status("a", deadMessage.MessageId).State == "dead", "revocation fixture reaches a real bounded dead letter");
        dead.Store.SetRoute("a", "b", true); dead.Store.RevokeConnection(deadApproval.Id, "manager", "scope");
        Check(dead.Store.Status("a", deadMessage.MessageId).State == "revoked", "revocation cancels dead unprocessed work by admission provenance");
        Denied(() => dead.Store.RequeueDeadLetter(deadMessage.MessageId), "not_retryable", "owner route cannot requeue a message admitted under a revoked approval");

        var retainedPrincipal = new Fixture(root, "principal-retention");
        var longEnd = retainedPrincipal.Clock.GetUtcNow().AddDays(30).ToUnixTimeSeconds();
        retainedPrincipal.Store.RegisterSession(new("long-manager", "synthetic", "project-b", "/synthetic/b", QueueStore.HashToken(Fixture.Token("long-manager")), longEnd));
        retainedPrincipal.Store.BindWorkerSession("long-manager", "r", retainedPrincipal.Revision);
        retainedPrincipal.Store.CreateManagerScope(retainedPrincipal.Scope with { Id = "long-sibling-scope", ManagerSession = "long-manager" }, retainedPrincipal.Revision);
        retainedPrincipal.Clock.Advance(TimeSpan.FromDays(8)); retainedPrincipal.Store.PruneConnectionRequests();
        retainedPrincipal.Store.RegisterSession(new("current-manager", "synthetic", "project-b", "/synthetic/b", QueueStore.HashToken(Fixture.Token("current-manager")), longEnd));
        retainedPrincipal.Store.RegisterSession(new("current-worker", "synthetic", "project-a", "/synthetic/a", QueueStore.HashToken(Fixture.Token("current-worker")), longEnd));
        retainedPrincipal.Store.BindWorkerSession("current-worker", "s", retainedPrincipal.Revision);
        retainedPrincipal.Store.CreateManagerScope(retainedPrincipal.Scope with { Id = "current-scope", ManagerSession = "current-manager",
            ExpiresAt = retainedPrincipal.Clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds() }, retainedPrincipal.Revision);
        var retainedRequest = retainedPrincipal.Store.RequestConnections(new("retained-principal", "current-worker", ["long-manager"],
            retainedPrincipal.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), retainedPrincipal.Revision));
        Denied(() => retainedPrincipal.Store.DecideConnection(retainedRequest.Id, retainedRequest.Fingerprint, retainedRequest.PolicyRevision, true, "current-manager", "current-scope"),
            "management_denied", "pruning an expired scope cannot forget a still-active sibling's pinned principal");

        var ceiling = new Fixture(root, "ceiling-revocation"); var ceilingRequest = ceiling.Request("ceiling"); ceiling.Approve(ceilingRequest);
        ceiling.Store.SetProfileCeiling("s", "r", false, ceiling.Revision);
        Check(ceiling.Store.ListRoutes().Count == 0 && ceiling.Store.ManagementScopes("manager").Count == 0, "owner ceiling removal invalidates dependent management scope and routes");
        ceiling.Store.SetProfileCeiling("s", "r", true, ceiling.Revision);
        var fresh = ceiling.Request("new-after-ceiling");
        Denied(() => ceiling.Approve(fresh), "management_denied", "restoring a ceiling never resurrects revoked delegation");

        var duplicate = new Fixture(root, "concurrent-approval"); var simultaneous = duplicate.Request("one-decision");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => duplicate.Approve(simultaneous))));
        Check(results.All(x => x.State == "approved") && duplicate.Store.ListRoutes().Count == 1, "concurrent exact approvals commit one route set");
        var race = new Fixture(root, "revoke-race"); var raceRequest = race.Request("race");
        await Task.WhenAll(Task.Run(() => { try { race.Approve(raceRequest); } catch (SwitchboardException error) when (error.Code == "management_denied") { } }),
            Task.Run(() => race.Store.RevokeManagerScope("scope")));
        Check(race.Store.ListRoutes().Count == 0, "approval/revocation write race cannot leave a route after revocation");

        var clock = new Fixture(root, "clock"); var timed = clock.Request("clock-fence"); clock.Clock.Advance(TimeSpan.FromSeconds(-1));
        Denied(() => clock.Approve(timed), "policy_clock_rollback", "backward clock blocks management decisions");
        var expiring = new Fixture(root, "expiry"); var expiry = expiring.Request("too-late", seconds: 1); expiring.Clock.Advance(TimeSpan.FromSeconds(2));
        Denied(() => expiring.Approve(expiry), "request_expired", "delayed approval cannot renew requested absolute expiry");
        var limited = new Fixture(root, "grant-lifetime");
        var excessive = limited.Request("excessive", seconds: 601);
        Denied(() => limited.Approve(excessive), "scope_exceeds_ceiling", "manager cannot approve beyond its exact grant ceiling");
        var prune = new Fixture(root, "retention"); var retained = prune.Request("finite-retention"); prune.Approve(retained);
        prune.Clock.Advance(TimeSpan.FromDays(8));
        Check(prune.Store.PruneConnectionRequests() == 1 && prune.Store.PolicyStatus().Requests == 0
            && prune.Store.PolicyAudit(limit: 100).Any(x => x.Action == "policy.connection_approved"), "finite detail pruning retains decision audit and monotonic policy revision");

        var cli = new Fixture(root, "cli"); var stdout = new StringWriter(); var stderr = new StringWriter();
        int Run(params string[] args) { stdout.GetStringBuilder().Clear(); stderr.GetStringBuilder().Clear(); return OperatorCli.Run([cli.Database, .. args], stdout, stderr, clock: cli.Clock); }
        Check(Run("policy") == 0 && stdout.ToString().Contains("revision"), "operator can discover current policy revision");
        Check(Run("connections-request", "--id", "cli-request", "--sender", "a", "--recipients", "b", "--expires-at", cli.Clock.GetUtcNow().AddMinutes(3).ToString("O"), "--revision", cli.Revision.ToString()) == 0,
            "CLI creates a reviewable request without JSON or new credentials");
        using var cliRequest = JsonDocument.Parse(stdout.ToString()); var proof = cliRequest.RootElement.GetProperty("fingerprint").GetString()!;
        Check(Run("approval-approve", "cli-request", "--fingerprint", proof, "--revision", cli.Revision.ToString()) == 0, "CLI owner decision binds displayed request fingerprint and policy revision");
        Check(Run("policy-audit") == 0 && stdout.ToString().Contains("connection_approved"), "operator audit explains who approved the exact request");
        Check(Run("approval-revoke", "cli-request") == 0 && cli.Store.ListRoutes().Count == 0, "operator revocation completes the practical approval workflow");
    }

    private sealed class Fixture
    {
        internal readonly FakeClock Clock = new(DateTimeOffset.UtcNow);
        internal readonly string Database;
        internal QueueStore Store;
        internal ManagerScope Scope;
        private readonly QueueLimits? limits;
        internal long Revision => Store.PolicyStatus().Revision;
        internal static string Token(string id) => "synthetic-approval-token-" + id + new string('q', 32);
        internal Fixture(string root, string name, QueueLimits? limits = null)
        {
            this.limits = limits;
            Database = Path.Combine(root, "approval-" + name + ".db"); Store = new(Database, Clock, limits);
            foreach (var profile in new[] { new WorkerProfile("s", "synthetic", "project-a", "/synthetic/a", 1200),
                         new WorkerProfile("r", "synthetic", "project-b", "/synthetic/b", 1200), new WorkerProfile("other", "synthetic", "project-c", "/synthetic/c", 1200) })
                Store.PutWorkerProfile(profile, Revision);
            foreach (var (id, profile) in new[] { ("a", "s"), ("a2", "s"), ("b", "r"), ("b2", "r"), ("manager", "r"), ("c", "other") })
            {
                var p = Store.PolicyStatus().Profiles.Single(x => x.Profile.Id == profile).Profile;
                Store.RegisterSession(new(id, p.Harness, p.Project, p.Workspace, QueueStore.HashToken(Token(id)), Clock.GetUtcNow().AddHours(2).ToUnixTimeSeconds()));
                Store.BindWorkerSession(id, profile, Revision);
            }
            Store.SetProfileCeiling("s", "r", true, Revision); Store.SetProfileCeiling("s", "other", true, Revision);
            Scope = new("scope", "manager", "owner-approved-manager", "s", ["r"], Clock.GetUtcNow().AddSeconds(600).ToUnixTimeSeconds(), 600);
            Store.CreateManagerScope(Scope, Revision);
        }
        internal QueueStore Reopen() => Store = new(Database, Clock, limits);
        internal ConnectionApproval Request(string id, string recipient = "b", int seconds = 300)
            => Store.RequestConnections(new(id, "a", [recipient], Clock.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds(), Revision));
        internal ConnectionApproval Approve(ConnectionApproval request)
            => Store.DecideConnection(request.Id, request.Fingerprint, request.PolicyRevision, true, "manager", "scope");
    }
}
