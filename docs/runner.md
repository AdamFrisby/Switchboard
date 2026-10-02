# Saved standalone runner setup

The Linux `runner` command saves the nonsecret parts of an approved standalone setup and the exact
preparation receipt for each fresh invocation. It composes the existing trusted operator API and
native Copilot launcher. It does not issue credentials, approve routes, install a daemon or run a
model until the explicit `launch` command. No hand-edited JSON is required.

Use one stable operator-owned state directory per configured worker profile. Keep it, the broker
database and the selected Copilot executable outside the actual worker workspace. Symbolic links
are refused in these paths; select the resolved real executable rather than an npm symlink.
Known `npm-loader.js` shims are rejected explicitly; use the [native platform binary](copilot-native.md#select-the-actual-native-executable).
State directories/files must be owner-only. New state uses private modes; existing modes are never changed.
The operator must prevent untrusted processes from altering the state or database. This is not a
sandbox against another process with the same OS privileges.

## Configure once from an approved profile

Build Release and follow [operator setup](identity-and-operations.md) to initialize/start the local
broker. Define the worker profile and directed ceiling, register intended recipients and give the
manager its explicit finite delegation as in [connection approvals](connection-approvals.md).
The worker profile's harness must be `copilot-native`, its project operator-selected, and its
workspace the actual canonical clean messaging directory. Configuration creates no access.

```sh
CLIENT_DLL=/trusted/switchboard/Switchboard.Standalone.dll
STATE=/operator-owned/switchboard-runners/builders

dotnet "$CLIENT_DLL" runner configure --state "$STATE" \
  --database /operator-owned/switchboard/state.db --broker http://127.0.0.1:5080/mcp \
  --copilot /trusted/copilot/actual-executable --profile builders --timeout-seconds 600
```

The resulting versioned configuration freezes the database path, exact loopback endpoint,
executable path, profile revision, harness/project/workspace, runtime and management opt-in. Its
SHA256 detects mismatches; it is not an authentication signature. Repeating identical configuration
is harmless. A changed profile or different configuration requires explicit review and a new state
directory; no old binding is retargeted. Use `--management-tools true` only for an intended manager
whose separately approved scope already exists. This option grants no management authority.

## Prepare, inspect and wait for a decision

Obtain the existing approved per-session credential through the operator's protected workflow.
Provide its environment-variable name, not its value. Choose a fresh lowercase UUID session, unique
request ID, exact existing recipients, and fixed absolute credential and route expiries with timezone
offsets. Do not recalculate these inputs when retrying an uncertain preparation.

```sh
dotnet "$CLIENT_DLL" runner prepare --state "$STATE" \
  --session "$FRESH_SESSION_UUID" --request "$UNIQUE_REQUEST_ID" \
  --recipients "$EXACT_RECIPIENT_SESSION" --token-env APPROVED_SESSION_CREDENTIAL \
  --session-expires-at "$FROZEN_CREDENTIAL_EXPIRY" --expires-at "$FROZEN_ROUTE_EXPIRY"

dotnet "$CLIENT_DLL" runner status --state "$STATE" --request "$UNIQUE_REQUEST_ID"
```

Preparation saves an immutable intent **before** the broker transaction. It derives identity from
the saved current trusted profile, registers/binds the exact session and requests the reviewed
relationships. It creates no route. The result is normally pending. The manager must separately
inspect and decide the exact fingerprint/policy revision using its scoped MCP tools, or the owner
can use the existing `approval-approve`/`approval-deny` commands. This command does not poll a manager,
wake an unsupported client, interpret natural-language approval or start the worker while pending.

If preparation committed but saving its result was interrupted, `status` finds only a broker record
whose exact original identity, recipients, deadlines and policy revision match the saved intent, and
reconstructs its proof. An identical `prepare` retry also verifies the credential binding. An unrelated
policy change does not prevent reconciling an already accepted request; it still applies to any new
admission or pending decision. If the original operation never committed and policy changed, the old
intent is not rewritten: make a newly reviewed request instead. A changed worker profile fails closed.

Each status result distinguishes `not_prepared`, `prepared` and `record_unavailable`, and reports current
readiness. Retained proof with a pruned broker record is unavailable, not an invitation to recreate it.

## Launch once against the saved approval

Provide the same existing credential and the explicit approved BYOK environment described in
[native setup](copilot-native.md). Provider values are supplied only to the existing native launcher;
they are not stored in runner files. Put the intended prompt in a local UTF-8 file (maximum 32,768
characters); it is read at launch and is not copied into config or receipts.

```sh
dotnet "$CLIENT_DLL" runner launch --state "$STATE" --request "$UNIQUE_REQUEST_ID" \
  --token-env APPROVED_SESSION_CREDENTIAL --prompt-file /operator-owned/approved-prompt.txt
```

Current approval, exact recipients, credential, profile and original deadlines are rechecked. Pending,
denied, revoked or expired requests start no child. Once otherwise admitted, the command persists
a one-shot launch record **before** invoking the native launcher. The native launcher retains its
authenticated local/remote checks, finite startup/runtime, private config pipe, environment filtering
and normal Close versus security-revoke cleanup. Readiness checks are point-in-time, not an atomic
lease across the filesystem, broker and child process.

`status` reports `not_started`, `admitted_unknown`, `completed` or `failed_or_unconfirmed`. Every prior
admission blocks a second invocation, even after failure or cancellation. A startup failure after
admission is conservatively consumed too. `completed` means the native command returned success;
it does not prove a downstream effect or processing ACK. A model/provider output is never an ACK.

After a killed runner, inspect the exact broker session, receipts and any consumer effect ledger.
Explicitly revoke residual authority or hand over eligible work as appropriate. Use a fresh approved
session for a new model run. Never delete, copy back or reset runner state to repeat the old run, and
never run the same session from another state directory or the raw native command concurrently.
The runner is an operator workflow guard, not a global anti-replay boundary against its operator.

## Restart, files and operating limits

Restarting the broker preserves its database. Restarting a runner command reads its original
configuration/intent/proof and reconciles current broker state; it never starts work automatically.
Preserve both the stable runner directory and database through a normal stopped-version upgrade.
Quarantined backup recovery disables historical authority; old runner records do not bypass it.

Writes use bounded JSON and flushed, closed staging files. Unix publication atomically creates a
new hard-link name; Windows uses a same-directory no-replace move. Existing destinations are never
replaced, and losing writers clean only their own private stages. This supports
process interruption/restart; directory fsync and arbitrary power-loss rollback are not claimed.
Malformed, duplicate or unknown JSON fields, changed immutable records and incompatible versions
fail closed. A leftover `.stage-*` file is not a committed receipt or evidence a model ran. Do not
delete an admitted launch to work around uncertainty. Logs/errors suppress raw exception details;
config and receipts contain no credentials, token hashes, provider configuration or prompt.

This first runner has a **bounded pilot envelope**, not an indefinite fleet promise. Its state retains
at most 4,096 request directories. By default, the broker retains 4,096 requests for seven days beyond expiry,
10,000 session/profile bindings and 100,000 messages. An explicit [capacity policy](operational-capacity.md)
can adjust its supported operational bounds; it does not enlarge this runner's 4,096-directory cap.
Request reconciliation now uses an exact broker key, including after a capacity-policy change. For 70 workers, hourly fresh requests fill the
request bound in about 58 hours; hourly full session rotations fill bindings in roughly six days.
Choose a smaller explicit churn/load envelope and inspect capacity before starting. Existing
maintenance remains explicit and does not archive session bindings. See [the readiness audit](1.0-readiness.md)
for the measured scope and remaining release gates.

Only fresh Linux native prompt mode is supported. The official Copilot 1.0.89 native binary now passes
the [saved-worker and nine-tool manager fixtures](copilot-native.md#owner-delegated-manager-sessions)
using deterministic local provider responses. Hosted Events wake, interactive/fork/resume handling,
live credential delivery and production installation remain separate setup/acceptance gates.
