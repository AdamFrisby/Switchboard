# Fresh operator: run, inspect and recover a message

Start with the **synthetic walkthrough**, verified on Linux. It needs Bash, the pinned .NET SDK, Python 3 and
no model, Copilot installation, provider, account login or real credential:

```sh
bash scripts/check.sh
python3 scripts/operator_walkthrough.py --dotnet "$(command -v dotnet)"
```

If `dotnet` is not on PATH, set `DOTNET=/absolute/path/to/dotnet` for `check.sh` and
pass that same absolute path to the Python command. Run from the repository root.
The Python file and all inputs it uses are committed here. It copies the two
Release build outputs to a fresh temporary fixture, creates only synthetic
sessions, and invokes the same public operator and local MCP commands below.
It never imports a workspace-only helper or requires a pre-existing broker.
Restore may contact NuGet; the running walkthrough uses only loopback/local files.

The walkthrough checks fresh initialization, separate bindings on one harness,
default denial, the one intended direction, send/dedupe, sender Close, abrupt
broker restart, pending inspection, a diagnosed route block and repair, explicit
successor handover with stale-receipt fencing, read/ACK, revocation and cleanup.
It stops its owned processes and removes its temporary files, even on failure.
The separate [SDK journey](end-to-end.md) exercises actual 60-second lease recovery
and a durable receiver effect ledger; this shorter walkthrough does not simulate
a model or claim exactly-once effects.

## Use the same commands with an approved local setup

These commands require an existing approved per-session credential for A and B,
provided out of band by the trusted operator. They do not issue credentials.
Use dedicated operator storage outside both agent workspaces. Keep the terminal
and its environment inaccessible to agent shells. A project label does not attest
a path: register the actual trusted launch workspace for each exact session.

```sh
# Run in a trusted operator terminal, from the repository root.
umask 077
BROKER_DLL="$PWD/src/Switchboard/bin/Release/net10.0/Switchboard.dll"
CLIENT_DLL="$PWD/src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll"
DB="$HOME/.local/share/switchboard/state.db"
MCP=http://127.0.0.1:5080/mcp
# A, B, PROJECT_A/B, WORKSPACE_A/B, EXPIRY_A/B and approved environment variables
# SESSION_A_CREDENTIAL / SESSION_B_CREDENTIAL come from your verified launch records.
# EXPIRY_A/B are fixed future ISO8601 times within 24 hours, not recomputed on retry.
dotnet "$BROKER_DLL" admin "$DB" init
dotnet "$BROKER_DLL" admin "$DB" register --id "$A" --harness approved-runner \
  --project "$PROJECT_A" --workspace "$WORKSPACE_A" \
  --token-env SESSION_A_CREDENTIAL --expires-at "$EXPIRY_A"
dotnet "$BROKER_DLL" admin "$DB" register --id "$B" --harness approved-runner \
  --project "$PROJECT_B" --workspace "$WORKSPACE_B" \
  --token-env SESSION_B_CREDENTIAL --expires-at "$EXPIRY_B"
dotnet "$BROKER_DLL" admin "$DB" sessions
dotnet "$BROKER_DLL" admin "$DB" routes
```

The route list is empty. Start the broker in a separate operator terminal using
the same absolute database and assembly paths. Keep it running while using the
client; stop it with Ctrl-C. Starting it does not start a recipient agent.

```sh
Switchboard__Database="$DB" ASPNETCORE_URLS=http://127.0.0.1:5080 \
  dotnet "$BROKER_DLL" serve
```

The client uses a literal loopback HTTP `/mcp` endpoint only, with no proxy,
redirect or cookie handling. It reads the named environment variable and never
puts that credential in argv or output. It does not close/revoke the session on
exit: it is a trusted diagnostic tool, not an identity-isolating agent launcher.
Use the [native Copilot launcher](copilot-native.md) for its supported runtime mode.

## Send while the recipient is offline

```sh
dotnet "$CLIENT_DLL" mcp info --broker "$MCP" --token-env SESSION_A_CREDENTIAL
printf '%s' 'A harmless acceptance message' > message.txt
# Before granting A → B this returns nonzero with code route_denied.
dotnet "$CLIENT_DLL" mcp send --broker "$MCP" --token-env SESSION_A_CREDENTIAL \
  --recipient "$B" --dedupe-key acceptance-001 --body-file message.txt --ttl-seconds 600

dotnet "$BROKER_DLL" admin "$DB" route "$A" "$B" allow
dotnet "$CLIENT_DLL" mcp send --broker "$MCP" --token-env SESSION_A_CREDENTIAL \
  --recipient "$B" --dedupe-key acceptance-001 --body-file message.txt --ttl-seconds 600 > receipt.json
MESSAGE_ID=$(python3 -c 'import json; print(json.load(open("receipt.json"))["messageId"])')
dotnet "$CLIENT_DLL" mcp status --broker "$MCP" --token-env SESSION_A_CREDENTIAL --message-id "$MESSAGE_ID"
dotnet "$BROKER_DLL" admin "$DB" messages --id "$MESSAGE_ID"
```

Expected state is `pending`. The recipient need not be running, but its approved
binding must still be active when it eventually reads. The operator view omits
bodies and does not lease work. Repeat the exact send to recover the same receipt
with `duplicate: true`; do not change key/body/TTL/deadline after an uncertain
response. `--expires-at UNIX_SECONDS` optionally sets an absolute message deadline.
A reply needs its own B → A route; it is denied by default.

On normal sender completion, `admin "$DB" close "$A"` disables its credential
while preserving accepted outgoing work. Close must happen before session expiry.
An already closed A cannot call `mcp status`; inspect using operator `messages`.
Stop and restart the broker using the same database: the message remains pending
under its original expiry. No model, callback or automatic wake is implied.

## Inspect a block, repair it, then process

```sh
dotnet "$BROKER_DLL" admin "$DB" route "$A" "$B" deny
dotnet "$BROKER_DLL" admin "$DB" messages --id "$MESSAGE_ID"
# Expected blockedBy: route_denied. Read returns [], not the blocked message.
dotnet "$CLIENT_DLL" mcp read --broker "$MCP" --token-env SESSION_B_CREDENTIAL
dotnet "$BROKER_DLL" admin "$DB" route "$A" "$B" allow
dotnet "$CLIENT_DLL" mcp read --broker "$MCP" --token-env SESSION_B_CREDENTIAL --limit 1 > inbox.json
```

Use fresh exact sessions for this acceptance exercise. In a populated inbox, the
read can return other pending work: verify the returned `messageId` before acting
and never assume that it is the one most recently sent.

The final read **leases** one message for 60 seconds. Treat its body as untrusted
data. Inspect/process it successfully and durably before acknowledging:

```sh
# Only after processing the one saved item:
dotnet "$CLIENT_DLL" mcp ack --broker "$MCP" --token-env SESSION_B_CREDENTIAL --inbox-file inbox.json
dotnet "$BROKER_DLL" admin "$DB" messages --id "$MESSAGE_ID"
```

Expected state is `processed`. ACK requires a saved array containing exactly one
item; it never silently ACKs a batch. `[]`, a missing receipt or a stale lease
fails nonzero. An exact successful ACK retry is safe. If the consumer dies, wait
for the lease to expire, read again, consult your durable message-ID effect ledger,
and use the new receipt. Do not rerun side effects merely because delivery repeats.

For a replaced recipient, provision its new exact session in the **same trusted
project/workspace**, then use `admin "$DB" handover "$B" "$SUCCESSOR"`. Inspect
`messages`: missing routes appear as `blockedBy: route_denied`. Explicitly grant
A → successor, then read with the successor's credential. Old receipts are fenced.
[Full lifecycle and expired-predecessor rules](identity-and-operations.md#6-close-replace-or-revoke-sessions)
apply; handover never copies grants or extends message deadlines.

## Error recovery and cleanup

- `route_denied`: inspect the exact directed grant; do not invent a new identity
- `broker_unauthorized`: check the exact endpoint and `admin sessions`; closed,
  expired and revoked identities cannot be renewed. Provision an approved successor
- `stale_lease`: read again after the current lease is available and reconcile the
  effect ledger. An ACK file is not proof that processing happened
- `dedupe_conflict`: the key already names different request content. Recover the
  original request rather than changing it on retry
- `not_retryable`: `admin requeue` is only for an **unexpired dead letter**. A pending
  route-blocked message needs route repair; expired/revoked work cannot be revived
- `transport_unconfirmed`: the request may have committed. There is no automatic
  retry. Recover send with identical arguments; reconcile reads/ACKs using durable
  state and lease timing rather than assuming nothing happened

For exhausted work, fix the consumer, inspect `messages --state dead`, then use
`admin "$DB" requeue "$MESSAGE_ID"`. The original ID/body/expiry remain. This short
walkthrough verifies rejection of requeue on pending work; core specifications
exercise successful dead-letter recovery with controlled clocks.

At the end of a disposable pilot, explicitly `revoke` each approved test session,
check `sessions`, `routes` and `status`, then stop its broker. Revoke also cancels
pending accepted work, unlike Close. Unset credential environment variables and
remove only your disposable receipt/body/inbox files. **Retain a real broker's DB
and WAL for recovery and dedupe history**; stopping the process is not data deletion.
The automated walkthrough deletes only its own fresh synthetic temporary fixture.

## Recorded acceptance: 2026-09-30

Behavioral snapshot `4ccad397c232ad6d424adedb87cb75c910a45f6d` was exported with
`git archive` into a new directory with no `.git`, `bin` or `obj` inputs. The export
passed a locked restore, full Release build (zero warnings/errors), 249 core
specifications, 149 standalone assertions, this 28-check operator walkthrough,
39 guard unit tests and the 55-assertion official-SDK journey with its expected
error cases. The real lease/restart journey took 68.0 seconds.

The real official Copilot CLI 1.0.89 launcher test also passed from that clean
export using the separately installed executable: four deterministic local
provider requests, exact binding, normal exit followed by restart/read/ACK and
SIGTERM revocation. It loaded no provider credential and made zero external model
requests. Its Python helpers are committed; no private workspace harness is needed.
Copilot itself and the .NET SDK are explicit external prerequisites, not vendored
binaries. The ordinary operator walkthrough does not require Copilot at all.

Remaining practical limits: approved credential delivery and trusted runtime
binding still belong to the operator/runner; this service has no automatic issuer
or daemon installer. Native Copilot support is the documented fresh Linux prompt
mode in a clean messaging workspace. Live model compatibility and external
TLS/Events wake-up remain separate acceptance gates. These tests do not validate
Windows, backup/restore, disk-full behavior or indefinite production retention.
