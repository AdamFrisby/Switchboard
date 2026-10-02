# Standalone operator guide

The broker is a headless .NET service with local operator commands. No dashboard or hand-edited policy JSON is required for the normal setup path. It does not launch or grant access to real agents automatically. For a runnable fresh-operator exercise and the local MCP terminal client, start with the [acceptance walkthrough](operator-acceptance.md).

## 1. Initialize private storage and start the broker

Build once, then use the Release assembly. Choose storage owned by the trusted operator, outside agent-writeable workspaces.

```sh
dotnet build Switchboard.slnx --configuration Release
BROKER_DLL="$PWD/src/Switchboard/bin/Release/net10.0/Switchboard.dll"
DB="$HOME/.local/share/switchboard/state.db"
dotnet "$BROKER_DLL" admin "$DB" init
Switchboard__Database="$DB" ASPNETCORE_URLS=http://127.0.0.1:5080 \
  dotnet "$BROKER_DLL" serve
```

Initialization creates no session or route grants. On Unix, new database files start owner-readable/writable only, and `admin init` creates new parent directories privately. Existing filesystem permissions are not silently changed. Windows relies on the operator directory's ACLs. A hostile process with the operator's own OS privileges is outside this isolation boundary; agent sandboxes must not be able to read broker secrets or alter its database.

`GET /health` reports process availability, whether a registry exists, and Events configuration. It is not an end-to-end agent readiness guarantee. The default host allowlist is loopback. External access requires an approved TLS hosting setup and exact `Switchboard__AllowedHosts`; do not send bearer credentials over public plaintext HTTP.

## 2. Register an approved exact session

Registration is a **trusted operator/runner operation**. Project/workspace assertions must come from verified launch records, never model arguments. Use a unique session ID per runtime, not a reusable project alias. The registered binding cannot be retargeted or renewed in place.

After credential/session setup has been explicitly approved, an operator terminal can read an existing session-specific credential from a named environment variable:

```sh
dotnet "$BROKER_DLL" admin "$DB" register \
  --id "$EXACT_SESSION_ID" --harness codex \
  --project "$VERIFIED_PROJECT_ID" --workspace "$VERIFIED_WORKSPACE_REFERENCE" \
  --token-env APPROVED_SESSION_CREDENTIAL --ttl-minutes 60
```

The variable is read only by this operator command; its name and value are not put in the broker's model tool arguments. The broker stores only a SHA-256 hash and the command prints only session metadata. Do not inherit an operator credential into unrelated agent processes or assume an environment variable hides it from model-accessible shells. A trusted bridge must keep its credential outside that execution context.

For a runner that already has a hash, use `--token-hash SHA256` instead. Choose exactly one credential input. CLI expiry defaults to one hour and is limited to 24 hours; `--expires-at` accepts a future ISO8601 time instead of TTL. Repeating an exact binding is harmless, but a different binding or expiry under the same ID is rejected. For a registration retry, reuse the original fixed `--expires-at` value; rerunning `--ttl-minutes` later computes a different expiry and is not the same request. An expired, closed or revoked ID cannot be reactivated this way. Use a new approved session and explicit handover.

**This command does not prove a Codex conversation owns that session.** A normal shared MCP config can reuse a token across conversations. [Client setup](clients.md) separates generic HTTP transport from the exact-session adapter requirement; real Codex/ChatGPT activation remains a verified pilot step.

## 3. Grant exact directed routes

```sh
dotnet "$BROKER_DLL" admin "$DB" route "$SENDER_SESSION" "$RECIPIENT_SESSION" allow
dotnet "$BROKER_DLL" admin "$DB" routes
```

For new sends, both endpoints must already be active. A valid pre-expiry closed sender can also receive an explicit outgoing route for its already accepted work; this does not restore its credential or permit new sends. Replying requires a separate reverse grant. Same harness, directory or project grants no implicit permission. The agent can call `switchboard_session_info` to discover its own bound ID and only its currently allowed recipients; it cannot register, widen routes or enumerate the entire registry.

The database is the control-plane authority. A denied route stays denied after restart:

```sh
dotnet "$BROKER_DLL" admin "$DB" route "$SENDER_SESSION" "$RECIPIENT_SESSION" deny
```

## 4. Inspect without accidentally claiming work

```sh
dotnet "$BROKER_DLL" admin "$DB" sessions
dotnet "$BROKER_DLL" admin "$DB" status
dotnet "$BROKER_DLL" admin "$DB" messages --recipient "$SESSION" --state pending
dotnet "$BROKER_DLL" admin "$DB" messages --recipient "$SESSION" --state dead --limit 20
dotnet "$BROKER_DLL" admin "$DB" messages --recipient "$SESSION" --state dead --before "$LAST_MESSAGE_ID"
dotnet "$BROKER_DLL" admin "$DB" messages --id "$MESSAGE_ID" --body
```

Diagnostics print JSON and never expose tokens or hashes. Message inspection does not acquire a processing lease. Bodies are omitted unless the trusted operator explicitly adds `--body`. Pages are newest first; use the last returned `messageId` as `--before` with the same filters to reach older work, or use `--id` for an exact lookup. Pagination observes current state, so requeued/processed entries may disappear from a dead-letter filter. Metadata explains policy blocks such as a missing route or unavailable session, and distinguishes cumulative deliveries from the current retry budget.

## 5. Recover a dead letter deliberately

Fix the consumer first, then explicitly requeue unexpired dead work:

```sh
dotnet "$BROKER_DLL" admin "$DB" requeue "$MESSAGE_ID"
```

The same message ID, body, dedupe identity, original expiry and cumulative delivery count are preserved. Only the processing retry budget resets. This can redeliver work whose external side effect happened before a lost acknowledgement, so the consumer still needs idempotent processing. Current sender/recipient validity, route grants and queue capacity are rechecked. Processed, expired or revoked work cannot be revived this way.

For active Events subscribers, requeue emits a new logical wake-up event while keeping the message ID. Its retries retain that new event ID. Superseded transport attempts cannot overwrite the fresh wake-up; transitions remain in the audit log. An expired or revoked request needs a new authorized application decision, not a silent TTL extension.

## 6. Close, replace or revoke sessions

```sh
dotnet "$BROKER_DLL" admin "$DB" close "$SESSION"
dotnet "$BROKER_DLL" admin "$DB" handover "$PREVIOUS_SESSION" "$SUCCESSOR_SESSION"
dotnet "$BROKER_DLL" admin "$DB" revoke "$SESSION"
```

Normal `close` irreversibly disables credential authentication, new sends, reads, ACKs, status queries and callbacks, and removes unusable routes into that closed recipient. Outgoing routes remain for already accepted messages: those messages keep their original sender, body, IDs and deadlines and remain deliverable while the recipient is active, the route is allowed and the sender has not been explicitly revoked. A normal Close must commit its authority decision before credential expiry, recorded as immutable `closedAt`; subsequent credential expiry does not shorten those accepted messages. Closing an already expired active session is rejected, rather than restoring outgoing eligibility. Direct owner routes have no independent expiry; managed approval routes have an immutable authority deadline that also caps their accepted messages. Current route denial and the message deadline remain separate controls. Close never renews either credential or message lifetime. Its retained inbox is inaccessible except through an explicit successor handover.

Provision the successor first, bound to the same verified project/workspace. Handover moves only unexpired pending/live-leased incoming messages, invalidates old receipts and closes the predecessor. **Changed lifecycle semantics:** active-predecessor handover now preserves accepted outgoing work instead of security-revoking it. It never copies routes or callback subscriptions. Grant the successor only the routes it needs; accepted messages from an already closed sender can receive an explicit operator route without re-enabling that sender's tools. One durable successor is recorded: a repeated identical handover is a no-op, and a competing successor is rejected. `sessions` exposes that recorded successor after restart. A revoked predecessor cannot be handed over. An expired predecessor may have its eligible inbox recovered, but its late closure timestamp cannot authorize outgoing messages. Historical closed rows lacking a provable closure timestamp migrate fail-closed for outgoing delivery. Attempt budgets remain bounded; exhausted transferred work becomes dead. Processed/expired/dead/revoked messages are not resurrected. Existing successor subscriptions are not automatically replayed for transferred work; read the durable inbox as the recovery path.

Explicit revoke cancels pending inbound and outbound work and stops subscriptions. If preserving work for a successor is intended, close or hand over before cancelling the predecessor's queue. Close/send/read/ack/handover/revoke decisions serialize in SQLite transactions. A late normal close cannot restore a revoked session. If handover commits before a later predecessor revoke, transferred inbox rows already belong to the successor; revoking the predecessor does not undo that committed transfer.

## Optional one-time policy bootstrap

Existing JSON policy files remain supported for trusted automation:

```sh
dotnet "$BROKER_DLL" admin "$DB" bootstrap /operator-owned/initial-policy.json
```

A policy contains `sessions` (`id`, `harness`, `project`, `workspace`, `tokenHash`, `expiresAt`), explicit `routes` (`sender`, `recipient`) and optional `revoke` IDs. Import is atomic and only applies to an empty registry; any invalid binding/route rolls back every grant. Once configured, use explicit operator commands. The old `Switchboard__Policy` server setting is now an optional one-time bootstrap: it is ignored after any session exists. Restarting never replays old grants or requires an obsolete/expired bootstrap file.

`status` counts unexpired subscriptions whose owner is active. Approval subscriptions also require
a currently valid manager scope; revoked/expired/profile-invalidated scope configuration is retained
for recovery but is not counted as active. Inbox subscriptions are unaffected by a separate approval
scope revocation. These counts describe current authorization, not callback reachability; inspect
`eventDeliveries` for received, pending, leased, cancelled or dead transport outcomes.

## Operational limits and backup

MCP exposes messaging and explicitly owner-delegated connection-approval tools. Registration, profile/ceiling changes, delegation creation, raw route editing, handover and retention remain on the trusted local operator surface. There is no unrestricted HTTP administration endpoint. Protect database access accordingly. Defaults, retry/retention limits and delivery semantics are in [architecture](architecture.md). At the retained-record cap, new sends fail with backpressure instead of deleting dedupe history silently. Use the preview-first payload and retired-conversation controls in [retention](retention.md); keep session/token tombstones and plan session/audit archival before sustained production load.

Use the [checked backup-only snapshot commands](backup-snapshots.md) to capture committed SQLite/WAL state without overwriting files. They mark snapshots so the current broker cannot accidentally serve old authority. Keep the callback encryption key separately protected. Explicit digest-pinned quarantined recovery creates a new database with every historical credential, route, delegation and callback disabled. Even an empty recovered registry refuses old-policy bootstrap. Use fresh authorized registration and deliberate application-aware work recovery. Disk-full/power-loss and broader process-kill fault handling remain rollout gates.

Containment retries record state changes once. Repeating a completed session revoke, denying an
already absent route or profile ceiling, stopping an already stopped subscription, or pruning an
empty selection does not append another audit record. An unknown session revoke remains a no-op;
it does not reserve that identifier against future registration. Current caller and policy-revision
checks still apply. Normal manager closure and later security revocation remain distinct transitions.
