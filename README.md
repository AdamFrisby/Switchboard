# Switchboard

A small C# / SQLite message broker for agent **sessions**, with MCP tools, optional MCP Events wake-ups, and deny-by-default routing.

[Operator guide](deploy/mcp/README.md) · [Connect a client](deploy/mcp/CLIENT.md) · [Transfer files](deploy/mcp/ATTACHMENTS.md)

Use exact-message reads for event notifications. Optional project groups, persistent identities, signed local wakes and attachment storage require explicit operator setup. Keep credentials and deployment state outside this public repository.

## First milestone

- Exact session identity bound by a trusted operator/runner to a harness, project and workspace
- Different sessions in the same harness can have different routing permissions
- Reusable trusted worker profiles, reviewed connection requests and finite owner-delegated manager approvals
- SQLite WAL inbox and atomic event outbox, stable IDs, idempotency fingerprints and processing leases
- Explicit processing acknowledgement, expiry, backpressure, bounded retries and conversation budgets
- Normal closure preserves accepted outgoing work; security revocation cancels it; explicit successor handover inherits no grants
- Official MCP C# SDK 2.2.0 for HTTP MCP, including 2026-07-28 and legacy tool clients
- Optional authenticated MCP Events for inbox and scoped approval wakes, callback verification, encrypted signing secrets and Standard Webhooks delivery
- Executable synthetic specifications and actual MCP client interoperability checks on loopback

This is infrastructure for messaging. Agent startup, task management, model execution and business/CRM state belong in adapters and existing orchestration systems.

## Verify the complete synthetic journey

```sh
bash scripts/check.sh --journey
```

This performs a locked Release build, both specification suites and the real operator/server/official-SDK-client [end-to-end journey](docs/end-to-end.md). The journey takes about 68 seconds because it waits for a real processing lease after killing its own receiver and broker processes. It verifies recovery without repeating the receiver's committed effect. No model quota, account key or external callback is required.

For the optional real Copilot CLI with a deterministic fake provider, see [Copilot acceptance](docs/copilot.md) and the [native prompt-mode checks](docs/copilot-native.md).

## Run individual checks

Requires the .NET SDK pinned in `global.json`.

```sh
dotnet restore Switchboard.slnx --locked-mode
dotnet build Switchboard.slnx --no-restore
dotnet run --project tests/Switchboard.Specs --no-build
dotnet run --project tests/Switchboard.Standalone.Specs --no-build
```

For an actual abrupt-process recovery check (approximately 65 seconds, Python 3 standard library only):

```sh
dotnet build Switchboard.slnx --configuration Release --no-restore
python3 scripts/crash_recovery.py
```

That harness starts only its own loopback server processes, disables HTTP proxies, kills and restarts those processes, and verifies send/dedupe, lease recovery, stale-receipt rejection and acknowledged processing. It never targets an existing server.

The test program provisions only synthetic sessions in generated databases under ignored `artifacts/`. It checks isolation, restart/retry behavior and a real loopback MCP HTTP server. Callback coverage includes fake handlers and an isolated real HTTPS fixture; it does not connect a hosted agent, grant persistent access or deliver to an external service.

## Try the operator workflow

The [1.0 readiness audit](docs/1.0-readiness.md) identifies the supported workflow, current evidence,
remaining runner/hosting acceptance and practical fleet limits.
For Linux x64, the [foreground bundle](docs/linux-bundle.md) packages the broker, saved runner,
checksummed wrappers and a self-contained synthetic acceptance walkthrough. It installs no service.

After the Release build, run `python3 scripts/operator_walkthrough.py`. The [step-by-step operator acceptance guide](docs/operator-acceptance.md) covers initialization, two exact synthetic sessions, denied/allowed routes, offline delivery, restart, inspection, successor recovery, revocation and cleanup. It uses the committed local MCP terminal client, with no model/provider or pre-existing credentials.

For reusable profiles and scoped manager approval, follow the [connection approval walkthrough](docs/connection-approvals.md).
The [saved runner setup](docs/runner.md) provides configure/prepare/status/launch commands with
immutable receipts and one-shot launch admission, using existing approved credentials.
Trusted runners still provision exact session identity; an owner or explicitly delegated manager can
approve only the reviewed finite relationships. The new policy commands never generate credentials. On Linux, `python3 scripts/approval_walkthrough.py`
reproduces preparation, scoped manager approval, gated native launch and offline delivery with
deterministic test clients and temporary synthetic credentials.
The [retention commands](docs/retention.md) preview and scrub old terminal payloads while preserving
dedupe, acknowledgement and admission metadata. A separate preview-first operation can remove whole
expired conversations after all participants irreversibly close/revoke, reclaiming message capacity
while retaining identity tombstones. Storage counts make remaining capacity explicit.
An optional [owner-only capacity policy](docs/operational-capacity.md) adds transactional row/byte
limits and reserved containment space. It requires explicit preview/CAS apply; legacy defaults,
retention and route approval remain unchanged. No fleet preset is implicitly enabled.
Expired abandoned identities can first be retired with a separate preview-first command when no
unprocessed direct or manager-authorized work depends on them; normal closed sessions stay unchanged.
The [backup commands](docs/backup-snapshots.md) create checked, private, backup-only snapshots and
inspect their digests. Explicit recovery to a fresh path disables every restored identity, route and
callback before fresh operator registration; it never automatically replays historical work.

## Start a local broker

Initialize a database in a trusted operator directory, then start the service. Neither step grants agent access:

```sh
dotnet run --project src/Switchboard -- admin /operator-owned/switchboard.db init
Switchboard__Database=/operator-owned/switchboard.db \
  ASPNETCORE_URLS=http://127.0.0.1:5080 dotnet run --project src/Switchboard -- serve
```

Use the [operator guide](docs/identity-and-operations.md) to register approved exact sessions, grant routes, inspect queues, and recover dead letters. There are no default credentials or model-callable registration/delegation-creation tools, and no required hand-edited JSON. Scoped manager tools manage only existing owner-approved authority ceilings. Optional policy bootstrap is atomic and one-time; restarts preserve current database policy.

Clients call `/mcp` with their session-specific bearer credential. See [client setup](docs/clients.md) for actual SDK/Codex/ChatGPT support and the remaining exact-session/live-host gates. Events are disabled until explicitly configured.

## Model-facing tools

| Tool | Purpose |
| --- | --- |
| `switchboard_session_info` | Discover your trusted session binding and currently allowed recipient IDs |
| `switchboard_send` | Enqueue for an exact allowed recipient; stable `dedupe_key` makes retries safe |
| `switchboard_read_inbox` | Lease messages for the authenticated session |
| `switchboard_ack` | Acknowledge processing with the current lease receipt |
| `switchboard_message_status` | Inspect a message sent by the authenticated session |
| `switchboard_management_scopes` | Inspect current owner-issued scopes for this exact manager session |
| `switchboard_approval_requests` | Review immutable requests within one delegated scope |
| `switchboard_decide_connection` | Approve/deny the exact reviewed fingerprint and policy revision |
| `switchboard_revoke_connection` | Revoke this scope's previously approved relationships and unprocessed work |

Messaging tools cannot choose the sender, claim a project, register an identity, change routes, revoke another session or designate a successor. The four management tools require explicit owner delegation; they may approve only frozen exact-session relationships within its current ceiling, never expand their own authority.

## Delivery promises

Send success means the message and any matching wake-up outbox rows are durably committed. It does **not** mean the recipient has run. A webhook `2xx` means callback receipt, not agent processing. Processing leases can expire and be redelivered after a crash, so recipients must make side effects idempotent. There is no exactly-once side-effect promise or strict ordering guarantee.

Clients without Events support call the durable inbox tool. An ordinary MCP connection alone does not wake a sleeping agent. Expired, unsubscribed or failed wake-ups do not destroy inbox messages. Replays through the Events protocol are not supported; it returns `cursor: null` and the inbox provides recovery.

## Details

- [Architecture and durability](docs/architecture.md)
- [Identity and operator controls](docs/identity-and-operations.md)
- [MCP Events integration](docs/mcp-events.md)
- [Adapter contract](docs/adapter-contract.md)
- [Explicit isolated group setup](docs/isolated-groups.md)
- [Dependency review](docs/dependencies.md)
- [Security policy and deployment gates](SECURITY.md)

Validation includes broker and standalone suites, a process-isolated official-SDK journey, 70-session/15-project synthetic MCP acceptance, and real Copilot ACP/native checks with a deterministic local provider. See the dated [implementation and validation milestones](docs/milestones.md) for counts and limits. A separate Tally adapter has completed synthetic wire/recovery tests against the broker; commercial state stays outside this project. The [Codex bridge](docs/standalone.md) remains a synthetic protocol component. The [native Copilot launcher](docs/copilot-native.md) has real five-tool messaging lifecycle evidence; its nine-tool manager opt-in is tested with the official native Copilot executable, actual MCP and a deterministic local provider. Interactive/fork/resume behavior, live-model completion and hosted manager wake remain separate acceptance gates. CodeyBox, Agnes and JobTrack lifecycle integrations are not implemented.

Hosted CI is not installed. Local build/spec results are the current evidence; an uninstalled workflow is provided in `docs/ci-template.yml`.
