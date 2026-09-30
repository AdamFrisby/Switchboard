# Synthetic MCP end-to-end journey

Run the entire operator-to-client journey with no Codex quota, app-server process,
model, hosted API, real agent credentials, real grants, or external callbacks:

```sh
./tests/Switchboard.EndToEnd/run.sh
```

Requires the repository's .NET 10 SDK (`global.json`) and Bash. If `dotnet` is not on
`PATH`, select an installed SDK explicitly:

```sh
DOTNET=/absolute/path/to/dotnet ./tests/Switchboard.EndToEnd/run.sh
```

The script performs a locked restore and single-node Release build, then launches
the harness. Restore may contact the configured NuGet package/audit source; the
**test journey itself uses only loopback and local files**. No new NuGet packages
are added: the project inherits the broker's pinned official MCP C# SDK 2.2.0 and
SQLite dependencies. NuGet audit remains enabled. CPU count is capped at two,
managed heap at 1 GiB per process, shared compilation disabled.

A warm-cache run is normally around 70–100 seconds. One real production 60-second
lease must expire; no test-only broker settings, fake clock, direct broker SQL,
or `QueueStore` calls shortcut it. Runtime has a three-minute safety deadline;
restore/build time is additional. Nine bounded progress lines and one lease-wait
notice precede a final `PASS`. Any failed assertion returns a nonzero exit code.

For an already-built project (including PowerShell/other shells), run:

```sh
dotnet tests/Switchboard.EndToEnd/bin/Release/net10.0/Switchboard.EndToEnd.dll --dotnet /absolute/path/to/dotnet
```

## What actually runs

The controller copies the complete build output to a fresh private temporary
fixture before starting anything. Every broker restart and operator command uses
that same frozen binary copy. Concurrent source edits cannot change a run midway.

- A real `Switchboard.dll serve` subprocess, with an OS-assigned
  `http://127.0.0.1` port and Events disabled
- Ordinary `Switchboard.dll admin DATABASE ...` subprocesses for `init`,
  `register`, `sessions`, `routes`, `route`, `messages`, `handover`, `revoke`, and
  `status`; no bootstrap JSON or internal store calls
- Separate client subprocesses using the official SDK's `McpClient.CreateAsync`,
  `ListToolsAsync`, and `CallToolAsync` over Streamable HTTP; the SDK constructs
  protocol metadata, rather than a hand-written JSON-RPC approximation
- Four independently authenticated synthetic identities on the same harness:
  A and B have different projects/workspaces; C shares A's project but has another
  workspace; B's prospective successor has B's project/workspace and a new exact
  session ID. Shared harness, project, or workspace never grants a route
- A separate receiver-owned SQLite ledger for each client, outside the broker DB

Synthetic credentials are created afresh in memory. Each CLI registration or
client process receives only its own synthetic token through a child-specific
environment entry; tokens do not go in argv, policy files, progress output, or
message arguments. Child environments use a minimal allowlist rather than
inheriting host broker settings, proxies, or real credentials. The controller
never prints raw process/SDK exception text. Message bodies are generic synthetic
strings, not instructions or domain-specific application data.

The fixture uses distinct temporary operator storage, workspaces and receiver
ledgers. It is a functional acceptance test, **not an OS sandbox isolation
proof**: the test controller owns all its synthetic child processes and files.
It neither installs client configuration nor contacts a pre-existing broker.

## Acceptance coverage

1. **Setup and identity:** initialize an empty registry, register through normal
   CLI, initialize four independent SDK clients, discover exactly five
   session/messaging tools and verify immutable authenticated bindings
2. **Access boundaries:** reject missing/unknown credentials with HTTP 401,
   browser-origin traffic with 403, expose no `/admin` HTTP endpoint or MCP
   operator tools; prove default deny and no same-harness/project/workspace
   authority inheritance
3. **A → B:** grant one exact route, send, inspect pending status, retry the same
   send/key (same ID), reject changed-body dedupe reuse, reject another session's
   status/ack, read, commit a synthetic effect, ack, repeat ack and observe
   processing from the sender
4. **B → A reply:** deny the reverse route, explicitly grant it, send/read/process
   a reply preserving parent/conversation/hop, then explicitly deny that route
5. **Abrupt process loss:** send another message, have B commit its effect and
   idempotency record, forcibly kill B **before ack**, forcibly kill the broker,
   and start fresh processes using the same fixture. Verify the allowed A → B
   route and denied B → A route persist, accepted-send dedupe persists, the live
   lease is not lost, and B's application ledger survives
6. **Real lease retry:** wait until 61 seconds after the committed first receipt,
   read the same message at attempt two with a fresh receipt, reject the old
   receipt, suppress its already committed effect, ack and observe processed
   status with two delivery attempts
7. **Live denial and handover:** deny an existing route and verify both ack of a
   leased message and read of another genuinely pending message are fenced;
   restore it, finish the guard message, then explicitly hand over a live lease
   to B's registered successor. Verify the predecessor is unauthorized, no
   routes are copied, the transferred message is policy-blocked in operator
   diagnostics, and it becomes readable only after a new exact route grant.
   The old lease receipt stays invalid; ID and original recipient are preserved
8. **Revocation:** explicitly revoke the successor, reject its credential, cancel
   its pending inbound work and remove its remaining route
9. **Final restart:** forcibly restart the broker again, verify acknowledged work
   stays processed, both revoked sessions stay unauthorized, all denials persist,
   and the CLI overview reports five processed messages, one revoked message,
   two active/two revoked sessions, and no subscriptions

The ordinary spec suites remain complementary:

```sh
dotnet run --project tests/Switchboard.Specs --no-build --configuration Release
dotnet run --project tests/Switchboard.Standalone.Specs --no-build --configuration Release
```

This bounded journey verifies lease retry, not eight successive lease expiries or
operator dead-letter requeue; the fast executable specs cover retry budgets and
requeue rules. It also does not claim real Codex/ChatGPT authentication, runtime
thread attribution, hosted wake-on-event behavior, callback delivery, power-loss
hardware durability, backup/restore, disk-full handling, or production readiness.

## Why the receiver ledger matters

Broker send acceptance and processing acknowledgement are separate. A receiver
can commit an effect and disappear before its ack reaches the broker. The broker
correctly redelivers the message after its lease expires.

`ReceiverLedger.cs` deliberately commits a message-ID record and a counter
increment in the **same SQLite transaction**, with WAL and `synchronous=FULL`.
The restart opens that persistent ledger, detects the existing message ID and
body fingerprint, and declines another increment before acknowledging the new
lease. The test checks both the persisted effect count and handled-message count.
No application effect is stored in the broker database.

This demonstrates receiver-side idempotency for this transactional synthetic
effect. It does **not** make arbitrary API calls, payments, emails, or other
external effects exactly once. Real consumers need an atomic local transaction,
an external idempotency key, or an appropriate application-specific outbox.

## Cleanup and failures

On success, assertion failure, or Ctrl+C, the controller stops only the child
process handles it created, waits for them to exit, and removes only its freshly
allocated `switchboard-e2e-*` temporary directory. It never searches by process
name or kills a pre-existing server. No credentials or fixture databases are
retained as test output. A forcibly killed controller cannot execute cleanup;
as with other process harnesses, that exceptional case requires the operator to
inspect its own abandoned test processes/temporary directory.

Failure output names the assertion or exception type without dumping credentials,
HTTP headers, raw subprocess output or the receiver lease receipt. When changing
the test, preserve that property; a verbose raw SDK/transport dump can defeat the
credential hygiene the journey is intended to demonstrate.
