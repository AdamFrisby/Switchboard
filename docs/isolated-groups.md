# Explicit isolated group addition

This trusted local operator command adds an explicitly approved isolated set of sessions and routes
to an already initialized registry. It adds no database schema, MCP tools or Events and keeps the
general bootstrap-only startup safeguard. Current capacity accounting and quarantined-recovery
fences apply to it in the same transaction as all other operator admission.

The same authority contract was first delivered as the narrow `c2205ea` compatibility repair on
`62ffa5a`. That separate artifact deliberately omitted later capacity/recovery migrations for its
pinned installation. Upgrade the broker normally before using the current-main implementation;
do not mix old and new writers.

Stop the broker and its writers. Using the existing operator-owned database and approved credential
hashes, run:

```sh
dotnet Switchboard.dll admin /private/broker.sqlite add-isolated-group \
  /private/diagnostic-group.json --require-existing /private/base-policy.json
```

Both files use the existing lower-camel policy shape: `sessions`, `routes`, and optional empty/null
`revoke`. Each session specifies `id`, `harness`, `project`, `workspace`, `tokenHash` and `expiresAt`.
Routes specify `sender` and `recipient`. Keep the exact approved original Unix-second deadlines;
this explicit policy path does not replace them with the ordinary registration CLI's 24-hour default
limit. Each file is bounded to 256 KiB, 32 sessions and 256 routes. Duplicate/unknown fields, duplicate
IDs/hashes/routes, cross-group routes, self-routes, nonempty revocations and overlapping base/group
identities reject. These are trusted operator assertions, never model-supplied claims.

The required base policy authenticates configuration continuity before additions: its existing
session identities, hashes, original expiry, active state and required direct routes must match in
the same immediate SQLite transaction. A wrong capability-derived hash therefore cannot reserve
the absent diagnostic IDs before later HTTP authentication fails.

The group has two outcomes:

- Every group ID is absent: register the exact bindings and declared internal routes atomically
- Every group ID exists: verify exact active bindings and the exact isolated direct-route set, without
  adding an audit, repairing a missing route or changing anything

Partial, closed/revoked/expired, changed, successor-bound, managed-route or externally connected
state fails closed. Credential reuse and any insertion failure roll back the whole addition. The
command never deletes or resets an existing database, creates credentials, changes unrelated routes,
renews old work or subscribes a callback. Result JSON contains only `created`, `sessions` and `routes`.

For Tally, its separately approved deployment supplies only `tally-diagnostics` and `sig-diagnostics`
and the two directions between them. `gateway` and `agent` are the required existing base. The Tally
host also checks both diagnostic bindings before exposing the facade. Enabling this command does
not authorize any other live group or an external deployment.

Focused synthetic coverage checks the wrong-key rollback, correct retry, exact verify-only replay,
concurrent creators, removed route and terminal-session rejection, controlled second-route failure,
strict parsing and preservation of existing message/subscription/outbox/schema/clock/deadline state.
Run `dotnet run --project tests/Switchboard.Specs -c Release --no-build -- --isolated-group-check`
after the pinned locked restore/build. Tally's independent process fixture additionally owns the
old deployed-state startup transition and final package checks.

Current-main tests also cover capacity denial with complete counter/audit rollback, exact replay at
full capacity, and refusing a historical policy after quarantined recovery. The command cannot
rehabilitate recovered identities or clear the permanent bootstrap fence.
