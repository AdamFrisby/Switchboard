using Microsoft.Data.Sqlite;

namespace Switchboard;

public sealed record WorkerReadiness(ConnectionApproval Request, bool Ready, string? BlockedBy);

public sealed partial class QueueStore
{
    /// <summary>Trusted local runner only: atomically register from the current owner profile, bind
    /// its revision and request exact relationships. Accepts an existing credential hash; grants none.</summary>
    public ConnectionApproval PrepareWorker(string profileId, string sessionId, string tokenHash,
        long sessionExpiresAt, ConnectionRequest request)
    {
        ValidId(profileId, "profile ID"); ValidId(sessionId, "session ID");
        if (request is null || request.Sender != sessionId)
            throw new SwitchboardException("invalid_request", "Connection sender must be the exact worker being prepared");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var now = PolicyTime(db, tx); ExpectedRevision(db, tx, request.PolicyRevision);
        if (sessionExpiresAt <= now || sessionExpiresAt > now + 86400)
            throw new SwitchboardException("invalid_binding", "Prepared workers require an original absolute credential expiry within 24 hours");
        var profile = Profile(db, tx, profileId);
        if (!profile.Enabled) throw new SwitchboardException("profile_disabled", "The owner profile must be enabled before preparing a worker");
        RegisterSessionCore(db, tx, new(sessionId, profile.Profile.Harness, profile.Profile.Project,
            profile.Profile.Workspace, tokenHash, sessionExpiresAt));
        BindWorkerSessionCore(db, tx, sessionId, profileId);
        var result = RequestConnectionsCore(db, tx, request);
        tx.Commit(); return result;
    }

    /// <summary>Current local readiness, not a lease or substitute for broker checks at every operation.
    /// Only the exact reviewed request's still-owned routes qualify; a replacement owner route does not.</summary>
    public WorkerReadiness InspectWorkerRequest(string requestId, string fingerprint)
    {
        ValidId(requestId, "request ID");
        if (fingerprint is null || fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))
            throw new SwitchboardException("invalid_argument", "Require the saved request fingerprint");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var now = PolicyTime(db, tx); ExpireConnectionRequests(db, tx, now); ExpireManagedRoutes(db, tx);
        var current = Approval(db, tx, requestId);
        if (!string.Equals(current.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new SwitchboardException("request_conflict", "Request fingerprint differs from the saved preparation receipt");
        string? blocked = current.State != "approved" ? current.State : current.ExpiresAt <= now ? "expired" : null;
        if (blocked is null)
        {
            try { RequireConnectionScope(db, tx, Frozen(db, tx, requestId), null); }
            catch (SwitchboardException error) when (error.Code is "unauthorized" or "profile_binding_changed" or "profile_binding_missing" or "scope_exceeds_ceiling")
            { blocked = error.Code; }
        }
        if (blocked is null && current.Recipients.Any(recipient => Scalar<long>(db, tx, """
            SELECT count(*) FROM routes r JOIN managed_routes m ON m.sender=r.sender AND m.recipient=r.recipient
            WHERE r.sender=$sender AND r.recipient=$recipient AND m.request_id=$request AND m.expires_at>$now
            """, ("$sender", current.Sender.Id), ("$recipient", recipient.Id), ("$request", requestId), ("$now", now)) != 1))
            blocked = "approval_route_unavailable";
        tx.Commit(); return new(current, blocked is null, blocked);
    }
}
