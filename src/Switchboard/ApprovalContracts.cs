namespace Switchboard;

/// <summary>Owner-attested exact runner scope. A workspace reference is never a model assertion.</summary>
public sealed record WorkerProfile(string Id, string Harness, string Project, string Workspace, int MaxRouteSeconds = 3600);
public sealed record WorkerProfileView(WorkerProfile Profile, long Revision, bool Enabled);
public sealed record ProfileConnection(string SenderProfile, string RecipientProfile);
/// <summary>Owner-issued, non-delegable management authority bound to one authenticated session.</summary>
public sealed record ManagerScope(string Id, string ManagerSession, string Principal, string SenderProfile,
    string[] RecipientProfiles, long ExpiresAt, int MaxRouteSeconds = 3600,
    bool Approve = true, bool Deny = true, bool Revoke = true);
public sealed record ManagerScopeView(ManagerScope Scope, bool Revoked);
public sealed record ConnectionRequest(string Id, string Sender, string[] Recipients, long ExpiresAt, long PolicyRevision);
public sealed record ConnectionApproval(string Id, string Fingerprint, long PolicyRevision, SessionView Sender,
    string SenderProfile, IReadOnlyList<SessionView> Recipients, long ExpiresAt, string State,
    string? DecisionActor, string? ManagerScopeId);
public sealed record PolicyOverview(long Revision, IReadOnlyList<WorkerProfileView> Profiles,
    IReadOnlyList<ProfileConnection> Ceilings, int Requests, int ManagedRoutes);
public sealed record PolicyAuditEntry(long Sequence, long At, string Action, string Subject, string Detail);
