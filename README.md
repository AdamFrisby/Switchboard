# Switchboard

A small C# / SQLite message broker for agent **sessions**, with MCP tools, optional MCP Events wake-ups, and deny-by-default routing.

**Private development repository. MIT licensed; publication is a separate decision.**

## First milestone

- Exact session identity bound by a trusted operator/runner to a harness, project and workspace
- Different sessions in the same harness can have different routing permissions
- SQLite WAL inbox and atomic event outbox, stable IDs, idempotency fingerprints and processing leases
- Explicit processing acknowledgement, expiry, backpressure, bounded retries and conversation budgets
- Revocation and explicit successor handover without inheriting the predecessor's grants
- Official MCP C# SDK 2.2.0 for HTTP MCP, including 2026-07-28 and legacy tool clients
- Optional authenticated MCP Events subscriptions, callback verification, encrypted signing secrets and Standard Webhooks delivery
- Executable synthetic specifications, including loopback HTTP protocol tests; no external agent connections

This is infrastructure for messaging. Agent startup, task management, model execution and business/CRM state belong in adapters and existing orchestration systems.

## Run the synthetic demonstration

Requires the .NET SDK pinned in `global.json`.

```sh
dotnet restore Switchboard.slnx --locked-mode
dotnet build Switchboard.slnx --no-restore
dotnet run --project tests/Switchboard.Specs --no-build
```

For an actual abrupt-process recovery check (approximately 65 seconds, Python 3 standard library only):

```sh
dotnet build Switchboard.slnx --configuration Release --no-restore
python3 scripts/crash_recovery.py
```

That harness starts only its own loopback server processes, disables HTTP proxies, kills and restarts those processes, and verifies send/dedupe, lease recovery, stale-receipt rejection and acknowledged processing. It never targets an existing server.

The test program provisions only synthetic sessions in generated databases under ignored `artifacts/`. It checks isolation, restart/retry behavior and a real loopback MCP HTTP server. Its callback transport is a fake; it does not connect a real agent, grant persistent access or deliver to an external service.

## Start a local broker

A trusted operator must first supply an operator-owned policy file. See [identity and operations](docs/identity-and-operations.md). There are no default credentials and no registration tool.

```sh
export Switchboard__Database=/operator-owned/switchboard.db
export Switchboard__Policy=/operator-owned/switchboard.policy.json
export ASPNETCORE_URLS=http://127.0.0.1:5080
dotnet run --project src/Switchboard
```

Use `/mcp` with a session-specific bearer credential. `/health` reports readiness of the process and whether the events feature is enabled. Keep loopback binding for development; external hosting requires TLS, protected storage and explicit configuration. Events are disabled unless configured.

## Model-facing tools

| Tool | Purpose |
| --- | --- |
| `switchboard_send` | Enqueue for an exact allowed recipient; stable `dedupe_key` makes retries safe |
| `switchboard_read_inbox` | Lease messages for the authenticated session |
| `switchboard_ack` | Acknowledge processing with the current lease receipt |
| `switchboard_message_status` | Inspect a message sent by the authenticated session |

Tools cannot choose the sender, claim a project, register an identity, widen routes, revoke another session or designate a successor.

## Delivery promises

Send success means the message and any matching wake-up outbox rows are durably committed. It does **not** mean the recipient has run. A webhook `2xx` means callback receipt, not agent processing. Processing leases can expire and be redelivered after a crash, so recipients must make side effects idempotent. There is no exactly-once side-effect promise or strict ordering guarantee.

Clients without Events support call the durable inbox tool. An ordinary MCP connection alone does not wake a sleeping agent. Expired, unsubscribed or failed wake-ups do not destroy inbox messages. Replays through the Events protocol are not supported; it returns `cursor: null` and the inbox provides recovery.

## Details

- [Architecture and durability](docs/architecture.md)
- [Identity and operator controls](docs/identity-and-operations.md)
- [MCP Events integration](docs/mcp-events.md)
- [Adapter contract](docs/adapter-contract.md)
- [Dependency review](docs/dependencies.md)
- [Security policy and deployment gates](SECURITY.md)

Current scope is a reviewed, synthetic first slice. Real Codex/other-runner adapters and a real ChatGPT Events end-to-end test remain gated on explicit access/setup approval. It does not integrate with CodeyBox, Agnes, JobTrack or Tally yet.

Hosted CI is not installed because the existing GitHub credential lacks workflow permission. Local build/spec results are the current evidence; an uninstalled workflow is provided in `docs/ci-template.yml`.
