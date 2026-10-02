# Connection requests and delegated managers

This foundation adds reusable worker profiles and a reviewable connection workflow to the existing
exact-session broker. It does not register live agents, issue credentials, deploy a service or claim
that every standalone client supports manager tools. The generic standalone and Codex bridges
continue to expose only messaging. The native Copilot launcher supports explicit manager opt-in;
a directly configured authenticated MCP client may also use these separately authorized tools.

## Trust and identity

1. The owner defines a worker profile: an exact harness, project and trusted workspace reference.
   The reference must come from the operator or runner, not message text or a model-supplied path.
   A descriptive project name is not proof of an actual process working directory.
2. The trusted runner registers each distinct session using an already approved, session-specific
   credential and no routes. It binds that session to the exact current profile revision.
   Profile membership does not create message or management permissions.
3. The trusted runner submits an immutable connection request for the exact sender and recipients,
   original absolute deadline and current policy revision. The review shows their stored bindings,
   the request fingerprint and the requested direction. Reverse routes require another request.
4. The owner can decide it locally, or explicitly delegate a finite management scope to a particular
   authenticated manager session and trusted principal. The manager may approve, deny or revoke only
   inside the configured sender/recipient profile ceilings and enabled actions. No transitive
   delegation, profile editing, credential issuance or self-expansion is available through MCP,
   including approval of access to another owner-pinned manager session of the same principal.

A manager's natural-language judgment can be influenced by untrusted request context. It never
overrides the enforced ceiling. Decisions bind the exact request ID, fingerprint and policy revision.
Profile edits fence the old session/profile association and the old manager's frozen profile scope;
new scope requires an explicit owner action. Changing an unrelated policy revision invalidates pending
decisions conservatively, so create a new request after reviewing the current policy.

## Small operator walkthrough

Use the existing `switchboard admin DATABASE ...` entry point. `--help` lists all commands. Start with
`init`, then `policy` to obtain the current revision. All configuration below is local operator work;
the database must be outside worker-writeable directories.

```text
profile --id builders --harness copilot --project example --workspace /trusted/example --revision 1
profile --id reviewers --harness codex --project example --workspace /trusted/example-review --revision 2
profile-route builders reviewers allow --revision 3
```

Register the exact worker and manager sessions through the existing `register` command, supplying
their existing approved credential environment variables or hashes. No command creates a credential.
Then bind the worker sessions to the profiles:

```text
profile-bind build-session builders --revision 4
profile-bind review-session reviewers --revision 4
```

To delegate review to a manager, use `manager-grant` with its exact existing session, a trusted
principal, the sender profile, allowed recipient profiles, enabled actions and an absolute expiry with
an explicit timezone offset. The maximum scope lifetime is one day and cannot outlive that manager
session's credential deadline. For example, the arguments are:

```text
manager-grant --id example-manager --session manager-session --principal owner-pinned-manager
  --sender-profile builders --recipient-profiles reviewers --actions approve,deny,revoke
  --max-route-seconds 1800 --expires-at <approved-absolute-deadline> --revision 4
```

Inspect `policy` again. The trusted runner can now submit:

```text
connections-request --id request-001 --sender build-session --recipients review-session
  --expires-at <original-absolute-route-deadline> --revision 5
approvals --state pending
```

The manager's authenticated MCP flow is `switchboard_management_scopes`,
`switchboard_approval_requests`, then `switchboard_decide_connection` with the displayed scope ID,
request ID, fingerprint, policy revision and approve/deny decision. An ordinary worker cannot obtain
authority by naming a manager scope. The same review can be completed locally with
`approval-approve REQUEST --fingerprint HASH --revision REVISION` or `approval-deny`.

After approval, `routes` and the worker's `switchboard_session_info` show the exact connection. Use
the ordinary send/read/ack flow. `policy-audit` records the trusted actor, scope, request fingerprint and
policy revision; it omits credentials and message bodies. `approval-revoke REQUEST` removes that
approval's managed routes. `manager-revoke SCOPE` removes all remaining routes from that delegation.

Expired requests leave the pending page automatically. Inspect their unchanged fingerprint and
deadline with `approvals --state expired`; an expired request cannot be approved or renewed by replay.

## Preparing a worker in one transaction

After the owner profiles/ceilings and exact recipients exist, `worker-prepare` combines registration,
profile binding and connection request creation. It derives harness, project and workspace from the
current trusted profile, accepts one existing approved session credential, and creates no route:

```text
worker-prepare --profile builders --session NEW_EXACT_SESSION --token-env APPROVED_SESSION_TOKEN
  --session-expires-at <frozen-credential-deadline> --request UNIQUE_REQUEST --recipients review-session
  --expires-at <frozen-route-deadline> --revision CURRENT_REVISION
worker-status UNIQUE_REQUEST --fingerprint SAVED_REQUEST_HASH
```

Use `--token-hash` instead of `--token-env` when the runner already has the approved credential hash.
Both expiries are absolute with an explicit timezone offset; preparation limits the credential to
24 hours and the route to the existing session/profile ceilings. Save all inputs and the returned
request fingerprint. Replaying identical preparation while still valid under the same policy revision creates no new session,
request, route or audit. Wrong recipients, disabled scope, stale revision or invalid expiry roll the
whole preparation back, so no half-registered worker is left behind. After any policy change, an exact preparation retry returns `policy_changed` even if it previously
succeeded. Inspect the saved receipt with `worker-status` instead of silently editing its immutable
inputs; an unrelated policy change does not cancel an already-approved valid route.

`worker-status` reports `ready`, `blockedBy` and the exact reviewable request. Pending, denied,
expired or revoked authority is never ready. Readiness requires all requested routes still belong to
that same approval and the current sessions/profiles/ceilings remain valid. An independently replaced
owner route does not count as the old request's approval. Normal manager Close preserves valid
existing readiness; security or delegation revocation ends it. A status result is a point-in-time
check, not a lease: every actual broker operation continues to check current authority.

The recipient remains an exact separately registered session. This command does not spawn a process,
create credentials, auto-approve work, run a polling worker or treat a claimed path as trusted proof.
Use the native launch command with both `--approval-request` and `--approval-fingerprint` to
require this saved receipt before starting the worker. The [native approval gate](copilot-native.md#launch-only-against-a-saved-connection-approval)
rechecks current authority, exact initial recipients and the original deadline; it creates no grant.

## Lifecycle and limits

- Each managed route has the request's original absolute expiry. A message accepted through it is
  capped by that deadline even when its requested TTL is longer. Sender Close, retries, restart and
  recipient handover cannot extend the frozen message deadline.
- Normal manager Close ends future management access while already approved routes retain their
  original deadline. Explicit manager-session security revocation or delegation revocation cancels
  its derived routes and unprocessed messages. A late Close cannot restore revoked authority.
- Removing an owner profile ceiling revokes dependent manager scopes and managed routes. Adding the
  ceiling again does not resurrect those scopes. Changes to a worker profile cancel affected managed
  routes and require fresh session/profile binding under a new session identity.
- An explicit owner `route ... allow|deny` replaces managed ownership for that pair. A later manager
  revoke cannot remove an independently owner-approved route or independently owner-accepted messages.
  Each managed message retains immutable admission approval provenance through handover or route
  ownership changes; revocation still cancels that approval's unprocessed work. Existing messages
  keep their original capped expiry; the owner action does not lengthen them.
- Approval and revocation use SQLite write transactions. Exact decision replays do not regrant removed
  routes. Manager identity, current scope and current worker validity are rechecked at decision time.
- Policy decisions fail closed when the clock moves behind their last committed observation. Hosts
  still require a trustworthy system clock, as do session and message expiry throughout the broker.
- Capacity is explicit: 128 profiles, 256 retained manager scopes, 10,000 session/profile bindings,
  4,096 retained requests, 4,096 managed routes, 32 recipients per request/scope, and 16 MiB of policy
  JSON. Full storage rejects additional admissions. No second queue or scheduler is introduced.
- `policy-prune` removes request detail and unused expired scopes after seven days beyond their
  original expiry, including associated approval notification rows. A scope's principal association is retained while its pinned session remains active,
  so pruning cannot enable self-approval through a sibling session. Decision audit remains retained.
  Revocation also cancels dead-letter work; requeue cannot revive a revoked admission.
  Full broker message/session/audit retention and
  automated maintenance are separate operational work; this command does not pretend to provide it.

The native Copilot launcher now supports an explicit `--management-tools true` option, with
matching current scopes checked against the local registry and actual broker before launch.
Follow the [native manager setup](copilot-native.md#owner-delegated-manager-sessions). Ordinary
native launches and the generic standalone/Codex bridges keep their messaging-only catalogs.

An Events-capable manager can subscribe to the scoped [approval-request wake](mcp-events.md#wake-a-delegated-approval-manager).
It receives IDs and must inspect current authorized detail before deciding. Callback setup remains
separately approved, and ordinary MCP/Copilot support does not imply wake support.

The executable regression suite uses synthetic identities only. Further integration work includes
the trusted launcher's ergonomic request/resume flow, real-client manager/wake validation and
operator acceptance at the intended scale. A thin UI can consume these same decisions later
without redefining the authority model.
