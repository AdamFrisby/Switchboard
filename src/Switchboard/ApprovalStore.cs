using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Switchboard;

/// <summary>
/// Trusted runners create profiles, bindings and requests through local operator access. Managers may
/// decide only immutable requests inside owner-issued ceilings; they cannot provision or delegate.
/// </summary>
public sealed partial class QueueStore
{
    private static readonly JsonSerializerOptions PolicyJson = new(JsonSerializerDefaults.Web)
        { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private sealed record FrozenConnection(ConnectionRequest Request, SessionView Sender, string SenderProfile,
        SessionView[] Recipients, string[] RecipientProfiles);

    private static void InitializeApprovals(SqliteConnection db, SqliteTransaction tx) => Run(db, tx, """
        CREATE TABLE IF NOT EXISTS policy_control(id INTEGER PRIMARY KEY CHECK(id=1),revision INTEGER NOT NULL,last_seen INTEGER NOT NULL);
        INSERT OR IGNORE INTO policy_control(id,revision,last_seen) VALUES(1,1,0);
        CREATE TABLE IF NOT EXISTS worker_profiles(id TEXT PRIMARY KEY,body TEXT NOT NULL,revision INTEGER NOT NULL,enabled INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS profile_ceilings(sender TEXT NOT NULL REFERENCES worker_profiles(id),recipient TEXT NOT NULL REFERENCES worker_profiles(id),PRIMARY KEY(sender,recipient));
        CREATE TABLE IF NOT EXISTS session_profiles(session_id TEXT PRIMARY KEY REFERENCES sessions(id),profile_id TEXT NOT NULL REFERENCES worker_profiles(id),profile_revision INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS manager_scopes(id TEXT PRIMARY KEY,session_id TEXT NOT NULL REFERENCES sessions(id),body TEXT NOT NULL,profile_sha256 TEXT NOT NULL,revoked INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS connection_requests(id TEXT PRIMARY KEY,body TEXT NOT NULL,fingerprint TEXT NOT NULL,policy_revision INTEGER NOT NULL,
          expires_at INTEGER NOT NULL,created_at INTEGER NOT NULL,state TEXT NOT NULL,actor TEXT,scope_id TEXT REFERENCES manager_scopes(id));
        CREATE TABLE IF NOT EXISTS managed_routes(sender TEXT NOT NULL REFERENCES sessions(id),recipient TEXT NOT NULL REFERENCES sessions(id),
          request_id TEXT NOT NULL REFERENCES connection_requests(id),scope_id TEXT REFERENCES manager_scopes(id),expires_at INTEGER NOT NULL,PRIMARY KEY(sender,recipient));
        CREATE INDEX IF NOT EXISTS connection_request_state ON connection_requests(state,expires_at,id);
        """);

    private long PolicyTime(SqliteConnection db, SqliteTransaction tx)
    {
        var now = Now;
        if (now < Scalar<long>(db, tx, "SELECT last_seen FROM policy_control WHERE id=1"))
            throw new SwitchboardException("policy_clock_rollback", "Management decisions are paused while the clock is behind its last observed time");
        Run(db, tx, "UPDATE policy_control SET last_seen=$now WHERE id=1", ("$now", now)); return now;
    }
    private static long Revision(SqliteConnection db, SqliteTransaction? tx) => Scalar<long>(db, tx, "SELECT revision FROM policy_control WHERE id=1");
    private static void ExpireConnectionRequests(SqliteConnection db, SqliteTransaction tx, long now)
        => Run(db, tx, "UPDATE connection_requests SET state='expired' WHERE state='pending' AND expires_at<=$now", ("$now", now));
    private static void ExpectedRevision(SqliteConnection db, SqliteTransaction tx, long expected)
    { if (expected != Revision(db, tx)) throw new SwitchboardException("policy_changed", "Policy changed; inspect the current policy and create a new reviewed request"); }
    private long AdvanceRevision(SqliteConnection db, SqliteTransaction tx)
    {
        var revision = Revision(db, tx);
        if (revision == long.MaxValue) throw new SwitchboardException("policy_revision_exhausted", "Policy revision capacity exhausted; restrictive revocation remains available");
        Run(db, tx, "UPDATE policy_control SET revision=revision+1 WHERE id=1"); return revision + 1;
    }
    private static WorkerProfileView Profile(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var command = Command(db, tx, "SELECT body,revision,enabled FROM worker_profiles WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new SwitchboardException("profile_missing", "Unknown worker profile");
        return new(JsonSerializer.Deserialize<WorkerProfile>(reader.GetString(0), PolicyJson)!, reader.GetInt64(1), reader.GetInt32(2) == 1);
    }
    private SessionView SessionViewCore(SqliteConnection db, SqliteTransaction tx, string id, bool requireActive = true)
    {
        if (requireActive) Active(db, tx, id);
        using var command = Command(db, tx, "SELECT harness,project,workspace,expires_at FROM sessions WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new SwitchboardException("not_found", "Unknown session");
        return new(id, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), "active");
    }
    private string BoundProfile(SqliteConnection db, SqliteTransaction tx, SessionView session)
    {
        string profile; long revision;
        using (var command = Command(db, tx, "SELECT profile_id,profile_revision FROM session_profiles WHERE session_id=$id", ("$id", session.Id)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new SwitchboardException("profile_binding_missing", "Trusted operator must bind this exact session to its worker profile");
            profile = reader.GetString(0); revision = reader.GetInt64(1);
        }
        var current = Profile(db, tx, profile);
        if (!current.Enabled || current.Revision != revision || current.Profile.Harness != session.Harness
            || current.Profile.Project != session.Project || current.Profile.Workspace != session.Workspace)
            throw new SwitchboardException("profile_binding_changed", "Session no longer matches its trusted profile revision");
        return profile;
    }
    private static void ProfileShape(WorkerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidId(profile.Id, "profile ID"); ValidId(profile.Harness, "harness"); ValidId(profile.Project, "project");
        if (string.IsNullOrWhiteSpace(profile.Workspace) || profile.Workspace.Length > 4096 || profile.Workspace.Any(char.IsControl)
            || profile.MaxRouteSeconds is < 1 or > 86400)
            throw new SwitchboardException("invalid_profile", "Require an exact trusted workspace and route lifetime of 1..86400 seconds");
    }
    public WorkerProfileView PutWorkerProfile(WorkerProfile profile, long expectedPolicyRevision)
    {
        ProfileShape(profile);
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); PolicyTime(db, tx); ExpectedRevision(db, tx, expectedPolicyRevision);
        var body = JsonSerializer.Serialize(profile, PolicyJson);
        if (Scalar<string>(db, tx, "SELECT body FROM worker_profiles WHERE id=$id AND enabled=1", ("$id", profile.Id)) == body)
        { var same = Profile(db, tx, profile.Id); tx.Commit(); return same; }
        var exists = Scalar<long>(db, tx, "SELECT count(*) FROM worker_profiles WHERE id=$id", ("$id", profile.Id)) != 0;
        if (!exists && Scalar<long>(db, tx, "SELECT count(*) FROM worker_profiles") >= 128) throw Capacity();
        PolicyBytes(db, tx, body);
        RemoveManagedRoutes(db, tx, "sender IN (SELECT session_id FROM session_profiles WHERE profile_id=$profile) OR recipient IN (SELECT session_id FROM session_profiles WHERE profile_id=$profile)", ("$profile", profile.Id));
        CancelProfileMessages(db, tx, profile.Id);
        Run(db, tx, "UPDATE manager_scopes SET revoked=1 WHERE json_extract(body,'$.senderProfile')=$profile OR EXISTS(SELECT 1 FROM json_each(body,'$.recipientProfiles') WHERE value=$profile)", ("$profile", profile.Id));
        ExpireManagedRoutes(db, tx);
        var revision = AdvanceRevision(db, tx);
        Run(db, tx, "INSERT INTO worker_profiles VALUES($id,$body,$revision,1) ON CONFLICT(id) DO UPDATE SET body=excluded.body,revision=excluded.revision,enabled=1",
            ("$id", profile.Id), ("$body", body), ("$revision", revision));
        Audit(db, tx, "policy.profile_written", profile.Id, $"owner; revision={revision}"); tx.Commit(); return new(profile, revision, true);
    }
    public void BindWorkerSession(string session, string profileId, long expectedPolicyRevision)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); PolicyTime(db, tx); ExpectedRevision(db, tx, expectedPolicyRevision);
        BindWorkerSessionCore(db, tx, session, profileId); tx.Commit();
    }
    private void BindWorkerSessionCore(SqliteConnection db, SqliteTransaction tx, string session, string profileId)
    {
        var binding = SessionViewCore(db, tx, session); var profile = Profile(db, tx, profileId);
        if (!profile.Enabled || binding.Harness != profile.Profile.Harness || binding.Project != profile.Profile.Project || binding.Workspace != profile.Profile.Workspace)
            throw new SwitchboardException("profile_binding_mismatch", "Trusted session harness, project and workspace must exactly match the owner profile");
        using (var command = Command(db, tx, "SELECT profile_id,profile_revision FROM session_profiles WHERE session_id=$id", ("$id", session)))
        using (var reader = command.ExecuteReader()) if (reader.Read())
        {
            if (reader.GetString(0) != profileId || reader.GetInt64(1) != profile.Revision)
                throw new SwitchboardException("immutable_binding", "Use a new exact session for a changed profile revision");
            return;
        }
        if (Scalar<long>(db, tx, "SELECT count(*) FROM session_profiles") >= CapacityBound(db,tx,"retainedBindings",10000)) throw Capacity();
        Run(db, tx, "INSERT INTO session_profiles VALUES($session,$profile,$revision)", ("$session", session), ("$profile", profileId), ("$revision", profile.Revision));
        Audit(db, tx, "policy.session_bound", session, $"owner; profile={profileId}; revision={profile.Revision}");
    }
    public void SetProfileCeiling(string senderProfile, string recipientProfile, bool allow, long expectedPolicyRevision)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); PolicyTime(db, tx); ExpectedRevision(db, tx, expectedPolicyRevision);
        var sender = Profile(db, tx, senderProfile); var recipient = Profile(db, tx, recipientProfile);
        if (allow && (!sender.Enabled || !recipient.Enabled)) throw new SwitchboardException("profile_disabled", "Disabled profiles cannot receive new policy ceilings");
        if (!allow && Scalar<long>(db, tx, "SELECT count(*) FROM profile_ceilings WHERE sender=$sender AND recipient=$recipient",
            ("$sender", senderProfile), ("$recipient", recipientProfile)) == 0) { tx.Commit(); return; }
        if (allow) AdvanceRevision(db, tx); else if (Revision(db, tx) < long.MaxValue) AdvanceRevision(db, tx);
        Run(db, tx, allow ? "INSERT OR IGNORE INTO profile_ceilings VALUES($sender,$recipient)" : "DELETE FROM profile_ceilings WHERE sender=$sender AND recipient=$recipient",
            ("$sender", senderProfile), ("$recipient", recipientProfile));
        if (!allow)
        {
            Run(db, tx, "UPDATE messages SET state='revoked',lease_receipt=NULL,lease_until=NULL WHERE authority_request_id IS NOT NULL AND state IN ('pending','leased','dead') AND sender IN (SELECT session_id FROM session_profiles WHERE profile_id=$sender) AND original_recipient IN (SELECT session_id FROM session_profiles WHERE profile_id=$recipient)",
                ("$sender", senderProfile), ("$recipient", recipientProfile));
            RemoveManagedRoutes(db, tx, "sender IN (SELECT session_id FROM session_profiles WHERE profile_id=$sender) AND recipient IN (SELECT session_id FROM session_profiles WHERE profile_id=$recipient)",
                ("$sender", senderProfile), ("$recipient", recipientProfile));
            Run(db, tx, "UPDATE manager_scopes SET revoked=1 WHERE json_extract(body,'$.senderProfile')=$sender AND EXISTS(SELECT 1 FROM json_each(body,'$.recipientProfiles') WHERE value=$recipient)",
                ("$sender", senderProfile), ("$recipient", recipientProfile));
            ExpireManagedRoutes(db, tx);
        }
        Audit(db, tx, allow ? "policy.ceiling_allowed" : "policy.ceiling_revoked", senderProfile, "owner; recipient=" + recipientProfile); tx.Commit();
    }
    public ManagerScopeView CreateManagerScope(ManagerScope scope, long expectedPolicyRevision)
    {
        ValidId(scope.Id, "scope ID"); ValidId(scope.Principal, "trusted manager principal");
        if (scope.RecipientProfiles is null || scope.RecipientProfiles.Length is < 1 or > 32 || scope.RecipientProfiles.Distinct(StringComparer.Ordinal).Count() != scope.RecipientProfiles.Length
            || scope.MaxRouteSeconds is < 1 or > 86400 || !(scope.Approve || scope.Deny || scope.Revoke)) throw new SwitchboardException("invalid_scope", "Invalid bounded manager scope");
        scope = scope with { RecipientProfiles = scope.RecipientProfiles.Order(StringComparer.Ordinal).ToArray() };
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); var now = PolicyTime(db, tx); ExpectedRevision(db, tx, expectedPolicyRevision);
        var manager = SessionViewCore(db, tx, scope.ManagerSession);
        if (scope.ExpiresAt <= now || scope.ExpiresAt > manager.ExpiresAt || scope.ExpiresAt > now + 86400)
            throw new SwitchboardException("invalid_scope", "Manager scope must expire within this exact session and the next 24 hours");
        var sourceProfile = Profile(db, tx, scope.SenderProfile);
        if (!sourceProfile.Enabled || scope.MaxRouteSeconds > sourceProfile.Profile.MaxRouteSeconds) throw new SwitchboardException("scope_exceeds_ceiling", "Manager lifetime exceeds the owner profile ceiling");
        foreach (var recipient in scope.RecipientProfiles)
        {
            RequireCeiling(db, tx, scope.SenderProfile, recipient);
            if (scope.MaxRouteSeconds > Profile(db, tx, recipient).Profile.MaxRouteSeconds)
                throw new SwitchboardException("scope_exceeds_ceiling", "Manager lifetime exceeds a recipient profile ceiling");
        }
        var profileHash = ScopeProfileHash(db, tx, scope);
        var body = JsonSerializer.Serialize(scope, PolicyJson);
        var existing = Scalar<string>(db, tx, "SELECT body FROM manager_scopes WHERE id=$id", ("$id", scope.Id));
        if (existing is not null)
        {
            if (existing != body || Scalar<string>(db, tx, "SELECT profile_sha256 FROM manager_scopes WHERE id=$id", ("$id", scope.Id)) != profileHash)
                throw new SwitchboardException("immutable_scope", "Scope IDs cannot be expanded, rebound or renewed");
            var revoked = Scalar<long>(db, tx, "SELECT revoked FROM manager_scopes WHERE id=$id", ("$id", scope.Id)) != 0;
            tx.Commit(); return new(scope, revoked);
        }
        if (Scalar<long>(db, tx, "SELECT count(*) FROM manager_scopes") >= CapacityBound(db,tx,"retainedScopes",256)) throw Capacity();
        PolicyBytes(db, tx, body);
        AdvanceRevision(db, tx);
        Run(db, tx, "INSERT INTO manager_scopes(id,session_id,body,profile_sha256) VALUES($id,$session,$body,$hash)", ("$id", scope.Id), ("$session", scope.ManagerSession), ("$body", body), ("$hash", profileHash));
        Audit(db, tx, "policy.manager_delegated", scope.Id, $"owner; principal={scope.Principal}; session={scope.ManagerSession}"); tx.Commit(); return new(scope, false);
    }
    public void RevokeManagerScope(string scopeId)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (Scalar<long>(db, tx, "SELECT count(*) FROM manager_scopes WHERE id=$id AND revoked=1", ("$id", scopeId)) == 1) { tx.Commit(); return; }
        if (Run(db, tx, "UPDATE manager_scopes SET revoked=1 WHERE id=$id", ("$id", scopeId)) == 0) throw new SwitchboardException("not_found", "Unknown manager scope");
        CancelApprovalMessages(db, tx, "scope_id=$scope", ("$scope", scopeId));
        RemoveManagedRoutes(db, tx, "scope_id=$scope", ("$scope", scopeId));
        Audit(db, tx, "policy.manager_revoked", scopeId, "owner; managed routes and unprocessed messages cancelled"); tx.Commit();
    }
    private ManagerScope RequireManager(SqliteConnection db, SqliteTransaction tx, string session, string scopeId, string? action = null)
    {
        var now = PolicyTime(db, tx); Active(db, tx, session);
        var body = Scalar<string>(db, tx, "SELECT body FROM manager_scopes WHERE id=$scope AND session_id=$session AND revoked=0", ("$scope", scopeId), ("$session", session))
            ?? throw new SwitchboardException("management_denied", "No active owner-issued management scope for this authenticated session");
        var scope = JsonSerializer.Deserialize<ManagerScope>(body, PolicyJson)!;
        if (scope.ExpiresAt <= now || action == "approve" && !scope.Approve || action == "deny" && !scope.Deny || action == "revoke" && !scope.Revoke)
            throw new SwitchboardException("management_denied", "Requested action exceeds current manager authority");
        if (Scalar<string>(db, tx, "SELECT profile_sha256 FROM manager_scopes WHERE id=$id", ("$id", scopeId)) != ScopeProfileHash(db, tx, scope))
            throw new SwitchboardException("management_denied", "Owner profile revisions changed; delegation cannot expand to replacement scope");
        return scope;
    }
    private static string ScopeProfileHash(SqliteConnection db, SqliteTransaction tx, ManagerScope scope)
        => Hash(JsonSerializer.Serialize(new { sender = Profile(db, tx, scope.SenderProfile),
            recipients = scope.RecipientProfiles.Select(x => Profile(db, tx, x)).ToArray() }, PolicyJson));
    private static void RequireCeiling(SqliteConnection db, SqliteTransaction tx, string sender, string recipient)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM profile_ceilings c JOIN worker_profiles s ON s.id=c.sender JOIN worker_profiles r ON r.id=c.recipient WHERE c.sender=$s AND c.recipient=$r AND s.enabled=1 AND r.enabled=1", ("$s", sender), ("$r", recipient)) != 1)
            throw new SwitchboardException("scope_exceeds_ceiling", "Owner has not allowed this exact profile relationship");
    }
    private void RequireConnectionScope(SqliteConnection db, SqliteTransaction tx, FrozenConnection frozen, ManagerScope? scope)
    {
        if (BoundProfile(db, tx, SessionViewCore(db, tx, frozen.Sender.Id)) != frozen.SenderProfile)
            throw new SwitchboardException("profile_binding_changed", "Sender profile binding changed");
        for (var i = 0; i < frozen.Recipients.Length; i++)
        {
            if (BoundProfile(db, tx, SessionViewCore(db, tx, frozen.Recipients[i].Id)) != frozen.RecipientProfiles[i])
                throw new SwitchboardException("profile_binding_changed", "Recipient profile binding changed");
            RequireCeiling(db, tx, frozen.SenderProfile, frozen.RecipientProfiles[i]);
        }
        if (scope is not null && (frozen.SenderProfile != scope.SenderProfile
            || frozen.RecipientProfiles.Any(x => !scope.RecipientProfiles.Contains(x, StringComparer.Ordinal))
            || IsManagerPrincipalSession(db, tx, frozen.Sender.Id, scope) || frozen.Recipients.Any(x => IsManagerPrincipalSession(db, tx, x.Id, scope))))
            throw new SwitchboardException("management_denied", "Request is outside manager scope or would grant authority to the manager itself");
    }
    private static bool IsManagerPrincipalSession(SqliteConnection db, SqliteTransaction tx, string session, ManagerScope scope)
        => session == scope.ManagerSession || Scalar<long>(db, tx, "SELECT count(*) FROM manager_scopes WHERE session_id=$session AND json_extract(body,'$.principal')=$principal",
            ("$session", session), ("$principal", scope.Principal)) > 0;
    public ConnectionApproval RequestConnections(ConnectionRequest request)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var result = RequestConnectionsCore(db, tx, request); tx.Commit(); return result;
    }
    private ConnectionApproval RequestConnectionsCore(SqliteConnection db, SqliteTransaction tx, ConnectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidId(request.Id, "request ID"); ValidId(request.Sender, "sender");
        if (request.Recipients is null || request.Recipients.Length is < 1 or > 32 || request.Recipients.Contains(request.Sender, StringComparer.Ordinal)
            || request.Recipients.Distinct(StringComparer.Ordinal).Count() != request.Recipients.Length) throw new SwitchboardException("invalid_request", "Request 1..32 distinct exact recipients other than the sender");
        request = request with { Recipients = request.Recipients.Order(StringComparer.Ordinal).ToArray() };
        var now = PolicyTime(db, tx); ExpectedRevision(db, tx, request.PolicyRevision);
        var sender = SessionViewCore(db, tx, request.Sender); var senderProfile = BoundProfile(db, tx, sender);
        var recipients = request.Recipients.Select(x => SessionViewCore(db, tx, x)).ToArray();
        var profiles = recipients.Select(x => BoundProfile(db, tx, x)).ToArray();
        var frozen = new FrozenConnection(request, sender, senderProfile, recipients, profiles);
        if (request.ExpiresAt <= now || request.ExpiresAt > sender.ExpiresAt || recipients.Any(x => request.ExpiresAt > x.ExpiresAt)
            || request.ExpiresAt > now + Profile(db, tx, senderProfile).Profile.MaxRouteSeconds
            || profiles.Any(x => request.ExpiresAt > now + Profile(db, tx, x).Profile.MaxRouteSeconds))
            throw new SwitchboardException("invalid_request", "Requested absolute authority deadline exceeds the bound session or profile ceiling");
        RequireConnectionScope(db, tx, frozen, null);
        var body = JsonSerializer.Serialize(frozen, PolicyJson); var fingerprint = Hash(body);
        var old = Scalar<string>(db, tx, "SELECT fingerprint FROM connection_requests WHERE id=$id", ("$id", request.Id));
        if (old is not null)
        {
            if (old != fingerprint) throw new SwitchboardException("request_conflict", "Request ID is already bound to different immutable content");
            return Approval(db, tx, request.Id);
        }
        if (Scalar<long>(db, tx, "SELECT count(*) FROM connection_requests") >= CapacityBound(db,tx,"retainedRequests",4096)) throw Capacity();
        PolicyBytes(db, tx, body);
        Run(db, tx, "INSERT INTO connection_requests VALUES($id,$body,$fingerprint,$revision,$expires,$now,'pending',NULL,NULL)",
            ("$id", request.Id), ("$body", body), ("$fingerprint", fingerprint), ("$revision", request.PolicyRevision), ("$expires", request.ExpiresAt), ("$now", now));
        EnqueueApprovalEvents(db, tx, request.Id);
        Audit(db, tx, "policy.connection_requested", request.Id, $"trusted runner; fingerprint={fingerprint}; revision={request.PolicyRevision}");
        return Approval(db, tx, request.Id);
    }
    private static FrozenConnection Frozen(SqliteConnection db, SqliteTransaction tx, string id)
        => JsonSerializer.Deserialize<FrozenConnection>(Scalar<string>(db, tx, "SELECT body FROM connection_requests WHERE id=$id", ("$id", id))
            ?? throw new SwitchboardException("not_found", "Unknown connection request"), PolicyJson)!;
    private static ConnectionApproval Approval(SqliteConnection db, SqliteTransaction tx, string id)
    {
        var frozen = Frozen(db, tx, id);
        using var command = Command(db, tx, "SELECT fingerprint,state,actor,scope_id FROM connection_requests WHERE id=$id", ("$id", id)); using var reader = command.ExecuteReader(); reader.Read();
        return new(id, reader.GetString(0), frozen.Request.PolicyRevision, frozen.Sender, frozen.SenderProfile, frozen.Recipients,
            frozen.Request.ExpiresAt, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }
    public ConnectionApproval DecideConnection(string requestId, string fingerprint, long expectedPolicyRevision, bool approve,
        string? managerSession = null, string? scopeId = null)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); var now = PolicyTime(db, tx);
        if ((managerSession is null) != (scopeId is null)) throw new SwitchboardException("management_denied", "An exact manager session and scope are required together");
        var scope = managerSession is null ? null : RequireManager(db, tx, managerSession, scopeId!, approve ? "approve" : "deny");
        ExpireConnectionRequests(db, tx, now);
        var frozen = Frozen(db, tx, requestId); var current = Approval(db, tx, requestId);
        if (current.Fingerprint != fingerprint || current.PolicyRevision != expectedPolicyRevision)
            throw new SwitchboardException("request_conflict", "Decision does not match the reviewed immutable request");
        RequireConnectionScope(db, tx, frozen, scope);
        if (current.State == "expired") throw new SwitchboardException("request_expired", "Connection request expired before decision");
        if (current.State != "pending")
        {
            if (current.State != (approve ? "approved" : "denied") || current.ManagerScopeId != scopeId)
                throw new SwitchboardException("request_decided", "Request already has a different terminal decision");
            tx.Commit(); return current;
        }
        ExpectedRevision(db, tx, expectedPolicyRevision);
        if (current.ExpiresAt <= now) throw new SwitchboardException("request_expired", "Connection request expired before decision");
        if (scope is not null && (current.ExpiresAt > scope.ExpiresAt || current.ExpiresAt > now + scope.MaxRouteSeconds))
            throw new SwitchboardException("scope_exceeds_ceiling", "Requested lifetime exceeds delegated manager authority");
        if (approve)
        {
            if (Scalar<long>(db, tx, "SELECT count(*) FROM managed_routes") + frozen.Recipients.Length > CapacityBound(db,tx,"managedRoutes",4096)) throw Capacity();
            foreach (var recipient in frozen.Recipients)
            {
                if (Scalar<long>(db, tx, "SELECT count(*) FROM routes WHERE sender=$s AND recipient=$r", ("$s", frozen.Sender.Id), ("$r", recipient.Id)) != 0)
                    throw new SwitchboardException("route_exists", "A requested route is already owned by another decision; inspect current routing");
                Run(db, tx, "INSERT INTO routes VALUES($s,$r); INSERT INTO managed_routes VALUES($s,$r,$request,$scope,$expires)",
                    ("$s", frozen.Sender.Id), ("$r", recipient.Id), ("$request", requestId), ("$scope", scopeId), ("$expires", current.ExpiresAt));
            }
        }
        var actor = scope is null ? "owner" : scope.Principal + "/" + scope.ManagerSession;
        Run(db, tx, "UPDATE connection_requests SET state=$state,actor=$actor,scope_id=$scope WHERE id=$id",
            ("$state", approve ? "approved" : "denied"), ("$actor", actor), ("$scope", scopeId), ("$id", requestId));
        Audit(db, tx, approve ? "policy.connection_approved" : "policy.connection_denied", requestId, $"actor={actor}; scope={scopeId}; fingerprint={fingerprint}; revision={expectedPolicyRevision}");
        var result = Approval(db, tx, requestId); tx.Commit(); return result;
    }
    public void RevokeConnection(string requestId, string? managerSession = null, string? scopeId = null)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if ((managerSession is null) != (scopeId is null)) throw new SwitchboardException("management_denied", "An exact manager session and scope are required together");
        var scope = managerSession is null ? null : RequireManager(db, tx, managerSession, scopeId!, "revoke");
        var current = Approval(db, tx, requestId);
        // Revocation must remain possible after a worker closes, expires or its profile is replaced.
        if (scope is not null && (current.ManagerScopeId != scopeId || current.SenderProfile != scope.SenderProfile))
            throw new SwitchboardException("management_denied", "Manager may revoke only approvals issued under its exact current scope");
        if (current.State is not ("approved" or "revoked")) throw new SwitchboardException("request_decided", "Only approved connections can be revoked");
        if (current.State == "revoked") { tx.Commit(); return; }
        CancelApprovalMessages(db, tx, "id=$request", ("$request", requestId));
        RemoveManagedRoutes(db, tx, "request_id=$request", ("$request", requestId));
        Run(db, tx, "UPDATE connection_requests SET state='revoked' WHERE id=$id", ("$id", requestId));
        Audit(db, tx, "policy.connection_revoked", requestId, scope is null ? "owner" : scope.Principal + "/" + scope.ManagerSession); tx.Commit();
    }
    private void RemoveManagedRoutes(SqliteConnection db, SqliteTransaction tx, string filter, params (string, object?)[] parameters)
    {
        // filter is an internal constant expression, never caller-provided SQL.
        var routes = new List<(string Sender, string Recipient, string Request)>();
        using (var command = Command(db, tx, "SELECT sender,recipient,request_id FROM managed_routes WHERE " + filter, parameters))
        using (var reader = command.ExecuteReader()) while (reader.Read()) routes.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        foreach (var route in routes)
            Run(db, tx, "DELETE FROM routes WHERE sender=$s AND recipient=$r; DELETE FROM managed_routes WHERE sender=$s AND recipient=$r; UPDATE messages SET state='revoked',lease_receipt=NULL,lease_until=NULL WHERE authority_request_id=$request AND sender=$s AND original_recipient=$r AND state IN ('pending','leased','dead')",
                ("$s", route.Sender), ("$r", route.Recipient), ("$request", route.Request));
    }
    private static void CancelApprovalMessages(SqliteConnection db, SqliteTransaction tx, string filter, params (string, object?)[] parameters)
        => Run(db, tx, "UPDATE messages SET state='revoked',lease_receipt=NULL,lease_until=NULL WHERE state IN ('pending','leased','dead') AND authority_request_id IN (SELECT id FROM connection_requests WHERE " + filter + ")", parameters);
    private static void CancelProfileMessages(SqliteConnection db, SqliteTransaction tx, string profile)
        => Run(db, tx, "UPDATE messages SET state='revoked',lease_receipt=NULL,lease_until=NULL WHERE authority_request_id IS NOT NULL AND state IN ('pending','leased','dead') AND (sender IN (SELECT session_id FROM session_profiles WHERE profile_id=$profile) OR original_recipient IN (SELECT session_id FROM session_profiles WHERE profile_id=$profile))", ("$profile", profile));
    private void ExpireManagedRoutes(SqliteConnection db, SqliteTransaction tx)
    {
        if (Scalar<long>(db, tx, "SELECT count(*) FROM managed_routes") == 0
            && Scalar<long>(db, tx, "SELECT count(*) FROM messages WHERE authority_request_id IS NOT NULL AND state IN ('pending','leased','dead')") == 0) return;
        var now = PolicyTime(db, tx);
        CancelApprovalMessages(db, tx, "state='revoked' OR scope_id IN (SELECT g.id FROM manager_scopes g JOIN sessions s ON s.id=g.session_id WHERE g.revoked=1 OR s.revoked=1)");
        RemoveManagedRoutes(db, tx,
            "expires_at<=$now OR scope_id IN (SELECT g.id FROM manager_scopes g JOIN sessions s ON s.id=g.session_id WHERE g.revoked=1 OR s.revoked=1)", ("$now", now));
    }
    private long ManagedRouteDeadline(SqliteConnection db, SqliteTransaction tx, string sender, string recipient)
    {
        var result = Scalar<long>(db, tx, "SELECT expires_at FROM managed_routes WHERE sender=$s AND recipient=$r", ("$s", sender), ("$r", recipient));
        return result == 0 ? long.MaxValue : result;
    }
    public PolicyOverview PolicyStatus()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        ExpireConnectionRequests(db, tx, Now);
        var profiles = new List<WorkerProfileView>(); var ceilings = new List<ProfileConnection>();
        using (var command = Command(db, tx, "SELECT body,revision,enabled FROM worker_profiles ORDER BY id"))
        using (var reader = command.ExecuteReader()) while (reader.Read()) profiles.Add(new(JsonSerializer.Deserialize<WorkerProfile>(reader.GetString(0), PolicyJson)!, reader.GetInt64(1), reader.GetInt32(2) == 1));
        using (var command = Command(db, tx, "SELECT sender,recipient FROM profile_ceilings ORDER BY sender,recipient"))
        using (var reader = command.ExecuteReader()) while (reader.Read()) ceilings.Add(new(reader.GetString(0), reader.GetString(1)));
        var result = new PolicyOverview(Revision(db, tx), profiles, ceilings, (int)Scalar<long>(db, tx, "SELECT count(*) FROM connection_requests"), (int)Scalar<long>(db, tx, "SELECT count(*) FROM managed_routes"));
        tx.Commit(); return result;
    }
    public IReadOnlyList<ManagerScopeView> ManagementScopes(string session)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); var now = PolicyTime(db, tx); Active(db, tx, session);
        var result = new List<ManagerScopeView>();
        using (var command = Command(db, tx, "SELECT body FROM manager_scopes WHERE session_id=$session AND revoked=0 ORDER BY id", ("$session", session)))
        using (var reader = command.ExecuteReader()) while (reader.Read())
        { var scope = JsonSerializer.Deserialize<ManagerScope>(reader.GetString(0), PolicyJson)!; if (scope.ExpiresAt > now) result.Add(new(scope, false)); }
        tx.Commit(); return result;
    }
    public IReadOnlyList<ConnectionApproval> ListConnectionRequests(string? managerSession = null, string? scopeId = null,
        string? state = null, int limit = 20, string? afterId = null)
    {
        if (limit is < 1 or > 100 || state is not (null or "pending" or "approved" or "denied" or "revoked" or "expired"))
            throw new SwitchboardException("invalid_argument", "Use a known request state and limit 1..100");
        if ((managerSession is null) != (scopeId is null)) throw new SwitchboardException("management_denied", "Exact session and scope must be supplied together");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var scope = managerSession is null ? null : RequireManager(db, tx, managerSession, scopeId!);
        ExpireConnectionRequests(db, tx, Now);
        var ids = new List<string>();
        using (var command = Command(db, tx, "SELECT id FROM connection_requests WHERE ($state IS NULL OR state=$state) AND ($after IS NULL OR id>$after) ORDER BY id", ("$state", state), ("$after", afterId)))
        using (var reader = command.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
        var result = new List<ConnectionApproval>();
        foreach (var id in ids)
        {
            var frozen = Frozen(db, tx, id); var approval = Approval(db, tx, id);
            if (scope is not null && (frozen.SenderProfile != scope.SenderProfile
                || frozen.RecipientProfiles.Any(x => !scope.RecipientProfiles.Contains(x, StringComparer.Ordinal))
                || IsManagerPrincipalSession(db, tx, frozen.Sender.Id, scope) || frozen.Recipients.Any(x => IsManagerPrincipalSession(db, tx, x.Id, scope)))) continue;
            if (scope is not null)
            {
                try
                {
                    if (BoundProfile(db, tx, frozen.Sender) != frozen.SenderProfile
                        || frozen.Recipients.Where((recipient, index) => BoundProfile(db, tx, recipient) != frozen.RecipientProfiles[index]).Any()) continue;
                }
                catch (SwitchboardException error) when (error.Code is "profile_binding_changed" or "profile_binding_missing") { continue; }
            }
            result.Add(approval); if (result.Count >= limit) break;
        }
        tx.Commit(); return result;
    }
    public IReadOnlyList<PolicyAuditEntry> PolicyAudit(long after = 0, int limit = 50)
    {
        if (after < 0 || limit is < 1 or > 100) throw new SwitchboardException("invalid_argument", "Audit cursor and limit are invalid");
        using var db = Open(); using var command = Command(db, null, "SELECT sequence,at,action,subject,detail FROM audit WHERE sequence>$after AND action LIKE 'policy.%' ORDER BY sequence LIMIT $limit", ("$after", after), ("$limit", limit));
        using var reader = command.ExecuteReader(); var result = new List<PolicyAuditEntry>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return result;
    }
    public int PruneConnectionRequests()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false); var now = PolicyTime(db, tx); ExpireManagedRoutes(db, tx);
        var events = Run(db, tx, "DELETE FROM outbox WHERE approval_request_id IN (SELECT id FROM connection_requests WHERE expires_at<$cutoff AND NOT EXISTS(SELECT 1 FROM managed_routes r WHERE r.request_id=connection_requests.id))", ("$cutoff", now - 7 * 86400));
        var count = Run(db, tx, "DELETE FROM connection_requests WHERE expires_at<$cutoff AND NOT EXISTS(SELECT 1 FROM managed_routes r WHERE r.request_id=connection_requests.id)", ("$cutoff", now - 7 * 86400));
        var scopes = Run(db, tx, "DELETE FROM manager_scopes WHERE NOT EXISTS(SELECT 1 FROM connection_requests r WHERE r.scope_id=manager_scopes.id) AND json_extract(body,'$.expiresAt')<$cutoff AND EXISTS(SELECT 1 FROM sessions s WHERE s.id=manager_scopes.session_id AND (s.revoked=1 OR s.closed=1 OR s.expires_at<=$now))", ("$cutoff", now - 7 * 86400), ("$now", now));
        if (count > 0 || scopes > 0 || events > 0) Audit(db, tx, "policy.requests_pruned", "database", $"owner; removed={count}; scopes={scopes}; events={events}; seven-day post-expiry retention; audit retained"); tx.Commit(); return count;
    }
    private static SwitchboardException Capacity() => new("policy_capacity", "Bounded policy storage is full; inspect retained records before accepting more requests");
    private static void PolicyBytes(SqliteConnection db, SqliteTransaction tx, string addition)
    {
        var maximum = CapacityBound(db,tx,"policyBytes",16L * 1024 * 1024);
        var bytes = Scalar<long>(db, tx, "SELECT used FROM capacity_usage WHERE name='policy_bytes'");
        if (bytes + System.Text.Encoding.UTF8.GetByteCount(addition) > maximum) throw Capacity();
    }
}
