using System.Globalization;

namespace Switchboard;

public static class ApprovalCli
{
    public const string Help = """

        Reusable worker profiles and connection approval (trusted local operator commands):
          ... policy
          ... profile --id PROFILE --harness NAME --project PROJECT --workspace TRUSTED_REFERENCE
              [--max-route-seconds 3600] --revision CURRENT_POLICY_REVISION
          ... profile-bind SESSION PROFILE --revision CURRENT_POLICY_REVISION
          ... profile-route SENDER_PROFILE RECIPIENT_PROFILE allow|deny --revision CURRENT_POLICY_REVISION
          ... manager-grant --id SCOPE --session EXACT_MANAGER_SESSION --principal TRUSTED_PRINCIPAL
              --sender-profile PROFILE --recipient-profiles PROFILE,PROFILE --expires-at ISO8601
              [--max-route-seconds 3600] [--actions approve,deny,revoke] --revision CURRENT_POLICY_REVISION
          ... manager-revoke SCOPE
          ... connections-request --id REQUEST --sender SESSION --recipients SESSION,SESSION
              --expires-at ISO8601 --revision CURRENT_POLICY_REVISION
          ... approvals [--state pending|approved|denied|revoked|expired] [--limit 20] [--after REQUEST_ID]
          ... approval-approve REQUEST --fingerprint REVIEWED_HASH --revision REVIEWED_POLICY_REVISION
          ... approval-deny REQUEST --fingerprint REVIEWED_HASH --revision REVIEWED_POLICY_REVISION
          ... approval-revoke REQUEST
          ... policy-audit [--after SEQUENCE] [--limit 50]
          ... policy-prune

        First register each exact session with an existing approved credential and no routes, then bind
        its trusted harness/project/workspace to a profile. A profile is a policy template, not an identity.
        Profile ceilings permit approval; they do not create routes. Request content cannot grant access.
        Manager MCP tools can inspect/decide only requests inside owner-issued scope, cannot approve
        their own access or delegate, and never issue credentials. Exact recipients remain session IDs.
        Managed authority has an absolute deadline; message acceptance is capped by that deadline.
        Normal manager Close ends management access but preserves approved routes until their original
        expiry. Security/delegation revocation cancels derived routes. Explicit owner route commands replace
        managed route ownership. Prune removes expired request detail after seven days; audit is retained.
        """;
    private static readonly string[] Commands = ["policy", "profile", "profile-bind", "profile-route", "manager-grant", "manager-revoke", "connections-request", "approvals", "approval-approve", "approval-deny", "approval-revoke", "policy-audit", "policy-prune"];
    public static bool Handles(string name) => Commands.Contains(name, StringComparer.Ordinal);
    internal static object Run(QueueStore store, string[] args)
    {
        Dictionary<string, string> Options(int offset, params string[] allowed) => OperatorCli.Options(args[offset..], allowed);
        string Need(Dictionary<string, string> options, string name) => OperatorCli.Required(options, name);
        long Revision(Dictionary<string, string> options) => long.Parse(Need(options, "revision"), CultureInfo.InvariantCulture);
        static long Expiry(string value)
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || !(value.EndsWith('Z') || value.Length >= 6 && value[^3] == ':' && value[^6] is '+' or '-'))
                throw new SwitchboardException("invalid_argument", "Use an absolute ISO8601 expiry with an explicit offset");
            return date.ToUnixTimeSeconds();
        }
        static int Maximum(Dictionary<string, string> options) => options.TryGetValue("max-route-seconds", out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : 3600;
        switch (args[0])
        {
            case "policy" when args.Length == 1: return store.PolicyStatus();
            case "profile":
                var profile = Options(1, "id", "harness", "project", "workspace", "max-route-seconds", "revision");
                return store.PutWorkerProfile(new(Need(profile, "id"), Need(profile, "harness"), Need(profile, "project"), Need(profile, "workspace"), Maximum(profile)), Revision(profile));
            case "profile-bind" when args.Length >= 3:
                var bind = Options(3, "revision"); store.BindWorkerSession(args[1], args[2], Revision(bind));
                return new { session = args[1], profile = args[2], bound = true };
            case "profile-route" when args.Length >= 4 && args[3] is "allow" or "deny":
                var route = Options(4, "revision"); store.SetProfileCeiling(args[1], args[2], args[3] == "allow", Revision(route)); return store.PolicyStatus();
            case "manager-grant":
                var manager = Options(1, "id", "session", "principal", "sender-profile", "recipient-profiles", "expires-at", "max-route-seconds", "actions", "revision");
                var actions = manager.GetValueOrDefault("actions", "approve,deny,revoke").Split(',');
                if (actions.Any(x => x is not ("approve" or "deny" or "revoke")) || actions.Distinct().Count() != actions.Length) throw new SwitchboardException("invalid_argument", "Choose explicit approve,deny,revoke actions");
                return store.CreateManagerScope(new(Need(manager, "id"), Need(manager, "session"), Need(manager, "principal"), Need(manager, "sender-profile"),
                    Need(manager, "recipient-profiles").Split(','), Expiry(Need(manager, "expires-at")), Maximum(manager), actions.Contains("approve"), actions.Contains("deny"), actions.Contains("revoke")), Revision(manager));
            case "manager-revoke" when args.Length == 2: store.RevokeManagerScope(args[1]); return new { scope = args[1], revoked = true };
            case "connections-request":
                var request = Options(1, "id", "sender", "recipients", "expires-at", "revision");
                return store.RequestConnections(new(Need(request, "id"), Need(request, "sender"), Need(request, "recipients").Split(','), Expiry(Need(request, "expires-at")), Revision(request)));
            case "approvals":
                var list = Options(1, "state", "limit", "after"); return store.ListConnectionRequests(state: list.GetValueOrDefault("state"),
                    limit: list.TryGetValue("limit", out var count) ? int.Parse(count, CultureInfo.InvariantCulture) : 20, afterId: list.GetValueOrDefault("after"));
            case "approval-approve" or "approval-deny" when args.Length >= 2:
                var decision = Options(2, "fingerprint", "revision"); return store.DecideConnection(args[1], Need(decision, "fingerprint"), Revision(decision), args[0] == "approval-approve");
            case "approval-revoke" when args.Length == 2: store.RevokeConnection(args[1]); return new { request = args[1], revoked = true };
            case "policy-audit":
                var audit = Options(1, "after", "limit"); return store.PolicyAudit(audit.TryGetValue("after", out var after) ? long.Parse(after, CultureInfo.InvariantCulture) : 0,
                    audit.TryGetValue("limit", out var limit) ? int.Parse(limit, CultureInfo.InvariantCulture) : 50);
            case "policy-prune" when args.Length == 1: return new { removed = store.PruneConnectionRequests() };
            default: throw new SwitchboardException("invalid_argument", "Unknown policy command or argument; see --help");
        }
    }
}
