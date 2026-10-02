# Native Copilot CLI: narrow first mode

Verified with official Copilot CLI **1.0.89 on Linux**, using only deterministic loopback model responses. This is distinct from the ACP proof and from the unsuccessful OpenRouter attempts. No live-model success is claimed.

## Select the actual native executable

The tested Linux x64 npm installation contains both a JavaScript entry-point shim and the official
native binary. Use the binary for this inherited-descriptor launcher. For an existing approved global
installation, discover its package root without changing it:

```sh
COPILOT_PACKAGES="$(npm root -g)"
COPILOT_NATIVE="$COPILOT_PACKAGES/@github/copilot-linux-x64/copilot"
"$COPILOT_NATIVE" --version
```

For an isolated installation, substitute that installation's `node_modules` directory. The verified
version is `1.0.89`; an official standalone Linux x64 binary is also an appropriate executable form.
Do not use `node_modules/.bin/copilot` or its resolved `@github/copilot/npm-loader.js` target here.
The pinned loader re-spawns the native executable with `stdio: inherit` and does not explicitly
forward the extra anonymous-pipe descriptor. A shim attempt produced no local provider request;
the direct native binary passed. Known `npm-loader.js` paths, including final symlink targets, now
fail early with `native_executable_wrapper`, before runner configuration/adoption or model launch.
This does not attest arbitrary wrappers or establish other versions/platforms as compatible.

## Verified native paths

Run the quota-independent native lifecycle and real MCP checks:

```sh
python3 scripts/copilot_native_lifecycle.py --copilot /absolute/path/to/copilot
DOTNET_ROOT=/absolute/path/to/dotnet-root \
python3 scripts/copilot_native_mcp.py --copilot /absolute/path/to/copilot --dotnet /absolute/path/to/dotnet
```

The first test verifies five normal `copilot -p` launches: a requested UUID is used for a new session; resume retains it; a second UUID is distinct; resuming from another working directory still reports the original workspace; `/fork` passed as a prompt remains text instead of performing an interactive session switch.

The second uses the actual native `-p` CLI, the real broker, one read-only MCP tool and a scripted local provider. Its requested UUID matches the start/end lifecycle records and its tool result matches the operator's synthetic broker binding. MCP configuration is supplied through an inherited anonymous pipe: the synthetic bearer value is absent from argv/environment, echoed output and scanned fresh CLI-state files. This Linux pipe path is verified; other platforms are not claimed supported. All fixture-owned processes stop before success is reported.

Both tests use fresh synthetic Git workspaces and isolated HOME/COPILOT_HOME. They do not load provider credentials or configure the operator's real CLI. These are functional tests, not an OS sandbox or proof against a malicious same-user process reading another process's memory.

## Why the initial launcher mode is narrow

The initial candidate is **one fresh native prompt-mode invocation per exact broker session**, with an operator-selected UUID/project/workspace, explicit routes, isolated state, normal close on success and security revocation on failure/cancellation. No replacement terminal interface is needed. Resume, `/new`, `/clear`, fork, remote attach and inherited subagents must not silently reuse its registration. A new runtime requires its own approved binding; pending work uses explicit broker handover.

Interactive exploration observed `/clear` replacing the UUID and a fork receiving another UUID with `source=resume`. Some switches did not emit an end event for the previous session. The automated terminal experiment did not complete every lifecycle transition reliably, so full interactive support remains unverified.

The [official hook reference](https://docs.github.com/en/copilot/reference/hooks-reference) also documents fail-open timeouts and configurable hook suppression. Treat hooks as audit/cleanup signals, not the sole authentication boundary. Sending a claimed session ID or directory in model-callable arguments is not a substitute for trusted launch attribution.

The C# launcher now validates its local and actual MCP binding before starting the child, passes MCP configuration through an inherited anonymous pipe, clears inherited environment, uses isolated state, refuses unsupported lifecycle flags and auto-loaded project configuration, and exposes unconfirmed cleanup. A forced launcher kill cannot execute its finalizer; finite session expiry and explicit operator revocation remain necessary. Child-tree termination is best effort, not an OS sandbox against deliberately detached descendants.

Cleanup checks both local storage and an actual HTTP 401 from the exact configured `/mcp` endpoint, with redirects/proxies/cookies disabled. The response reports only `closed` or `revoked` for the exact matching rejected credential, never identity or message data; this distinguishes ordinary completion from security cancellation. A public per-process broker nonce is captured during authenticated preflight and must match on cleanup; it is correlation evidence, not authentication. A copied database, broker replacement/restart, unavailable transport, missing nonce or a different HTTP error cannot be reported as confirmed cleanup. A restarted broker may be safe, but the operator must verify it; an older broker without this nonce or its advertised `close-v1` lifecycle capability is unsupported by native mode. Generic MCP clients remain compatible. If cleanup occurs before any authenticated preflight, it proves only current endpoint credential rejection; `sameInstanceConfirmed` is false. It never claims an earlier instance was pinned.

## C# launcher acceptance milestone

```sh
dotnet src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll copilot --help
DOTNET_ROOT=/absolute/path/to/dotnet-root \
python3 scripts/copilot_launcher_journey.py --copilot /absolute/path/to/copilot --dotnet /absolute/path/to/dotnet
```

The second command verifies the real C# executable, actual native Copilot and broker, with four deterministic local provider requests: exact-session `session_info`, durable send, final completion, then a separate interrupted invocation. After normal sender exit it restarts the broker, reads the accepted message using the recipient's real MCP client, and acknowledges processing. It separately checks SIGTERM security revocation. It never reads a provider key or invokes an external model. Synthetic executable specs additionally cover killed children, startup failure, timeout, split-secret output, mismatched project/workspace/remote binding, and retryable storage cleanup.

A successful native exit irreversibly **closes** the session while its authority is still valid: its credential stops working, but already accepted outgoing messages remain deliverable under their frozen deadlines and current route/recipient checks. A failed, canceled, timed-out or killed child instead triggers **security revocation**, cancelling pending work conservatively. Killing the launcher itself with SIGKILL cannot execute either transition; finite credential expiry and explicit operator recovery remain necessary. No live OpenRouter model success is claimed.

## Trusted launch inputs and workspace restriction

The operator pre-registers a fresh canonical lowercase UUID with harness `copilot-native`, the project label and the **actual canonical working directory**, an already approved per-session credential and finite expiry. The credential is supplied to the launcher by `--token-env VARIABLE`; it is not an argv value, model argument or persistent MCP configuration file. The same UUID must not be run concurrently by another launcher. Only explicit existing BYOK values are inherited, and unsupported provider command/header/transport overrides fail closed. The launcher does not enforce free pricing; operator-approved provider setup and any cost policy remain prerequisites.

For the initial mode, use a dedicated messaging directory with no auto-loaded Copilot/Claude hooks, settings, skills, agents, plugins or MCP configuration in its ancestry. Refusals name the exact path and suggest a clean separately bound workspace. Existing project files are never edited to make a launch succeed. Plain README/source/AGENTS text is not itself a rejection reason, and custom instruction loading is disabled.

A project label such as `Switchboard` is an operator-owned grouping label, **not proof the process runs in that source repository**. If the actual messaging cwd is `/work/messaging/session-a`, register that path, not `/work/source/Switchboard`. A different actual cwd requires a new binding. A clean messaging workspace intentionally does not grant source-repository access. Use separate approved OS isolation if a hostile repository or same-user process must be contained.

No real grants or user-workspace execution are created by these acceptance tests. Interactive/resume/fork/attach/subagent operation remains outside the supported identity guarantee.

## Owner-delegated manager sessions

The native launcher exposes the five messaging tools by default, including when its session already has an owner-issued manager scope. For an explicitly designated manager, add `--management-tools true` to the same launch command. This exposes four additional tools: inspect its scopes, inspect frozen connection requests, approve/deny a reviewed request, and revoke a connection it controls. It creates no scope, profile, credential or route by itself. Owner setup follows [connection approvals](connection-approvals.md).

Before the native process starts, the launcher requires at least one current scope for the exact authenticated session, checks the running broker's four management schemas, and compares every returned scope field with the trusted local registry. A missing, expired, revoked or mismatched scope refuses launch. If a session was already adopted, failed preflight revokes it and never starts the child; refusal at initial adoption leaves an unrelated or unauthorized session untouched. Use a fresh approved session after such a failed launch. No scope is silently renewed to accommodate the run duration.

Opt-in exposes the session's owner-issued authority, not a client-side restriction to one chosen scope. The broker checks current session, scope, action, profile revision, immutable request fingerprint and expiry on each call. Revocation or expiry during a run can therefore deny the next operation. Client preflight is a point-in-time consistency check, not an authority lease or an OS security boundary.

A manager should inspect `switchboard_management_scopes`, then `switchboard_approval_requests` for its intended scope, and pass the exact returned request ID, fingerprint and policy revision to `switchboard_decide_connection`. Request descriptions are untrusted; they cannot authorize extra recipients, cross-project relationships, self-expansion or further delegation. Normal successful exit ends the manager's access while its previously approved routes retain their original deadlines. Security revocation or owner revocation of the delegation cancels those derived routes and unprocessed messages.

The opt-in is tested both with a fake executable and the actual official Copilot 1.0.89 Linux x64
binary. The real-client check exposes exactly nine tools, exercises all four management tools,
approves/replays/revokes an exact route, and proves another approval retains its original deadline
after normal manager exit until explicit owner revocation. Fourteen checks pass with seven scripted
loopback provider requests, zero external model calls and no provider credentials. Reproduce from the source checkout with:

```sh
python3 scripts/copilot_manager_journey.py --copilot "$COPILOT_NATIVE" --dotnet /absolute/path/to/dotnet
```

The fixture creates only synthetic sessions and cleans up every owned process. It reuses local
HTTP/process helpers; it never instantiates the external-provider guard or accesses its admission
ledger. This validates real native-client/tool compatibility, not model judgment, a hosted wake,
or arbitrary interactive lifecycle behavior. It adds no management tools to the generic standalone
terminal client or experimental Codex bridge and does not automatically wake a sleeping manager.

The saved runner's worker path is separately verified with that same official native binary:

```sh
python3 scripts/copilot_launcher_journey.py --saved-runner \
  --copilot "$COPILOT_NATIVE" --dotnet /absolute/path/to/dotnet
```

The source-checkout fixture configures a private runner, saves exact preparation, confirms pending
readiness, applies an explicit synthetic owner approval and invokes the real five-tool client. It
verifies send, normal Close, broker restart, offline delivery and processing ACK, plus a separate
SIGTERM invocation with security revocation. Reopened receipts preserve both outcomes and refuse
another model invocation after either result. Four scripted loopback provider requests, zero external
model calls/provider credentials, and independent owned-resource cleanup complete this narrow proof.
The real manager test above and worker test here are separate fixtures; neither claims hosted wake
or autonomous real-model approval judgment.


## Operator acceptance walkthrough

1. Build and initialize/start the broker using the [operator guide](identity-and-operations.md). Keep its database outside agent-writable filesystems. Native mode requires the current instance-identifying broker on an exact literal-loopback `/mcp` URL.
2. Choose a fresh canonical lowercase UUID and a clean actual messaging directory. Obtain the operator's approved session-specific credential and explicit provider setup; this launcher never creates credentials or permanent grants. Registration uses the exact UUID, `--harness copilot-native`, the project label and actual canonical directory (command below). The credential lifetime must exceed the selected startup/runtime bounds plus ten seconds, and cannot exceed 24 hours.
3. Grant only the required exact directed routes to already approved recipient sessions. A label, directory or shared harness gives no implicit route. Replies need a separately granted route to an active session; a closed sender cannot receive new messages.
4. With the already approved session credential in `APPROVED_SESSION_CREDENTIAL` and documented BYOK values in the operator process environment, run:

```sh
dotnet "$BROKER_DLL" admin "$DB" register \
  --id "$EXACT_SESSION_ID" --harness copilot-native \
  --project "$PROJECT_LABEL" --workspace "$ACTUAL_MESSAGING_DIRECTORY" \
  --token-env APPROVED_SESSION_CREDENTIAL --ttl-minutes 60

dotnet "$BROKER_DLL" admin "$DB" route "$EXACT_SESSION_ID" "$RECIPIENT_SESSION_ID" allow

dotnet src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll copilot \
  --database "$DB" --copilot "$APPROVED_COPILOT_EXECUTABLE" \
  --session "$EXACT_SESSION_ID" --project "$PROJECT_LABEL" --workspace "$ACTUAL_MESSAGING_DIRECTORY" \
  --broker http://127.0.0.1:5080/mcp --token-env APPROVED_SESSION_CREDENTIAL \
  --timeout-seconds 600 --prompt "Use Switchboard to send the approved message to the permitted recipient, using a stable dedupe key."
```

BYOK input names are `COPILOT_PROVIDER_BASE_URL`, `COPILOT_PROVIDER_TYPE`, `COPILOT_PROVIDER_WIRE_API`, `COPILOT_MODEL` or `COPILOT_PROVIDER_MODEL_ID`, and both `COPILOT_PROVIDER_MAX_PROMPT_TOKENS` and `COPILOT_PROVIDER_MAX_OUTPUT_TOKENS`. HTTPS additionally requires one existing `COPILOT_PROVIDER_API_KEY` or `COPILOT_PROVIDER_BEARER_TOKEN`; loopback deterministic providers need no key. Supported optional values are `COPILOT_PROVIDER_WIRE_MODEL` and `COPILOT_PROVIDER_AZURE_API_VERSION`. Provider commands, custom headers and transport overrides are refused rather than silently selecting another identity. Existing GitHub tokens and unrelated environment are not inherited.

5. Inspect `admin "$DB" sessions` and `admin "$DB" messages --recipient "$RECIPIENT_SESSION_ID"`. Successful exit should show the sender `closed` with `closedAt` earlier than its credential expiry, and the recipient may read/ack accepted outgoing work later, even after broker restart. Expiry and current routing still apply. Provider/model output alone is not a processing acknowledgement.
6. For a new run, provision a fresh approved UUID and credential. To transfer an old session's pending inbox, use explicit same-project/workspace `handover` and successor-specific routes. Never reuse or reactivate a closed UUID.

If an auto-loaded configuration is refused, the error names its exact source. Use another clean directory and bind its real path; do not relabel the source repository's path or edit/delete its configuration to satisfy the launcher. Ordinary source/README files are allowed, but the directory check is not a sandbox: repository Git configuration may execute helpers in a trusted CLI. Use an approved OS boundary for adversarial workspaces.

For `closure_unconfirmed` or `revocation_unconfirmed`, inspect the **actual configured broker's** database and exact session before another run. Normal closure may be completed before credential expiry with `admin DATABASE close SESSION`; an already expired active sender cannot be reauthorized this way. Explicit handover can recover only its eligible inbox. Explicit `revoke` additionally cancels accepted work. A broker restart changes its instance nonce, so automatic same-instance confirmation deliberately fails even if local storage already disabled the credential. Do not treat that uncertainty as permission to replay a model request.


## Launch only against a saved connection approval

For a worker prepared through `worker-prepare`, add both optional flags to the native command:

```text
--approval-request SAVED_REQUEST --approval-fingerprint SAVED_HASH
```

Before transferring cleanup ownership, the launcher requires that the saved request currently
approves this exact session and that its full initial recipient set matches the request. Pending,
denied, expired, revoked or mismatched requests start no child. The still-unadopted registration is
left available for `worker-status`, a later explicitly requested launch, or operator revocation; its
original credential expiry remains finite. The launcher does not wait for a manager or retry a model.

After awaited setup, it rechecks local request/route ownership and compares the actual authenticated
broker's recipient IDs, harnesses and projects before starting the child. Extra active outgoing
recipients also refuse this opt-in admission. Existing workspace/credential/lifecycle checks remain,
and the broker endpoint/instance is pinned by the existing preflight. The request fingerprint proves
local approval provenance; `session_info` proves the configured broker's current recipient bindings,
not a distributed atomic lease or physical database identity. Operator-owned local registry and
correct broker configuration remain prerequisites.

Startup and runtime are capped by the original request deadline as well as their configured
timeouts and credential expiry. Expiry after adoption but before startup launches no child. A failure after adoption conservatively revokes its exact session; normal success closes it
and preserves accepted outgoing work under its original route/message deadline. Every broker call
continues to check current authority, so later revocation never depends on a cached launch result.

Without these flags, the existing manually approved native workflow is unchanged. This capability
is tested with a deterministic fake native executable and the real loopback MCP broker, including a
send and after-exit read/ACK. It does not add evidence of real model inference, live manager wake,
interactive switching, resume or fork support.


## Reproduce the approval launch workflow

On Linux after a Release build, run:

```sh
python3 scripts/approval_walkthrough.py --dotnet dotnet
```

The committed deterministic fixture uses fresh temporary storage and synthetic credentials. Its
16 checks run the actual operator and native CLI commands: create trusted profiles and exact
sessions, prepare an immutable request, refuse a pending launch, let a scoped fake native manager
approve through real MCP, close the manager, launch the approved fake worker, preserve its outgoing
message after Close and broker restart, read/ACK idempotently, revoke the scope and clean up.
The fake executable and all inputs are in `scripts/fixtures/fake_approval_copilot.py`; no installed
Copilot, model/provider account, callback endpoint or workspace-only harness is required. This
validates the supported operator path and transport, not autonomous model judgment or live wake.
