using Switchboard;

// Regression for finite pending-request pages and immutable expiry classification.
internal static class ApprovalMaintenanceCases
{
    internal static void Run(Action<bool, string> check, string root)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var path = Path.Combine(root, "approval-request-maintenance.db");
        var queue = new QueueStore(path, clock);
        long Revision() => queue.PolicyStatus().Revision;
        string Token(string id) => "synthetic-maintenance-credential-" + id + new string('x', 32);
        queue.PutWorkerProfile(new("writers", "synthetic", "example", "/synthetic/writer", 600), Revision());
        queue.PutWorkerProfile(new("readers", "synthetic", "example", "/synthetic/reader", 600), Revision());
        foreach (var id in new[] { "writer", "reader", "manager" })
        {
            var workspace = id == "writer" ? "/synthetic/writer" : "/synthetic/reader";
            queue.RegisterSession(new(id, "synthetic", "example", workspace,
                QueueStore.HashToken(Token(id)), clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()));
            queue.BindWorkerSession(id, id == "writer" ? "writers" : "readers", Revision());
        }
        queue.SetProfileCeiling("writers", "readers", true, Revision());
        queue.CreateManagerScope(new("scope", "manager", "synthetic-owner-approved-principal", "writers", ["readers"],
            clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(), 600), Revision());
        var old = queue.RequestConnections(new("a-expired-first", "writer", ["reader"],
            clock.GetUtcNow().AddSeconds(1).ToUnixTimeSeconds(), Revision()));
        clock.Advance(TimeSpan.FromSeconds(2));
        var fresh = queue.RequestConnections(new("z-current-work", "writer", ["reader"],
            clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), old.PolicyRevision));
        check(queue.ListConnectionRequests("manager", "scope", "pending", limit: 1).Single().Id == fresh.Id,
            "expired approvals do not hide actionable work on a bounded pending page");
        var expired = queue.ListConnectionRequests(state: "expired").Single();
        check(expired.Id == old.Id && expired.Fingerprint == old.Fingerprint && expired.ExpiresAt == old.ExpiresAt,
            "operator expiry classification preserves the reviewed proof and original deadline");
        try { queue.DecideConnection(old.Id, old.Fingerprint, old.PolicyRevision, true, "manager", "scope"); }
        catch (SwitchboardException error) when (error.Code == "request_expired")
        {
            check(queue.ListRoutes().Count == 0, "late decision cannot turn expired work into a grant");
            queue = new QueueStore(path, clock);
            check(queue.ListConnectionRequests(state: "expired").Single().Fingerprint == old.Fingerprint,
                "expiry classification survives restart without renewing the request");
            return;
        }
        throw new Exception("Expected finite request expiry to reject the old approval");
    }
}
