# Standalone Codex: exact-thread bridge proof

Reviewed on **2026-09-30**. This is an experimental, reusable component and a synthetic protocol proof. **It does not replace the normal interactive Codex CLI, launch Codex, or install a native-CLI adapter.** No Codex app-server session, account credential, model call, production grant, or external callback was used in its verification. Version/help/schema metadata commands were read-only.

The ordinary HTTP MCP server remains usable independently; see [clients](clients.md). Generic MCP connectivity is not evidence that two Codex threads have distinct authenticated Switchboard principals.

## What is available

- `Switchboard.Standalone`: a small library with a dry-run-only executable entry point
- `BrokerToolClient`: a bounded stateless MCP 2.0 HTTP client, protocol `2026-07-28`, with matching protocol/method/name headers and per-request metadata from the existing pinned [official C# SDK constants](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.2.0/src/ModelContextProtocol.Core/Protocol/MetaKeys.cs)
- `ToolCatalog`: fetches the broker catalog, forwards only the four known messaging tools and optional read-only `switchboard_session_info`, and copies discovered input schemas into experimental Codex dynamic-tool declarations; additional advertised tools are never automatically authorized
- `ExactThreadBridge`: one host-confirmed exact `thread.id`, one newly generated runtime generation, one authenticated broker client; callbacks must match both identity boundaries
- `StandaloneSession`: optional **operator-only** registration helper, with a random credential held privately in launcher memory; it stores only the verifier, grants no routes, and revokes the session on normal disposal or catalog startup failure
- Executable specs with a fake app-server and an ephemeral real loopback broker

There is no app-server transport, process manager, replacement terminal UI, scheduler, wake mechanism, or real-host lifecycle adapter here. `dry-run` is deliberately the only launch command. The four messaging tools do not register identities or change grants. The optional discovery tool returns only the authenticated session and its currently allowed recipients.

## Use it without changing your normal CLI workflow

From the repository root, with the repository's pinned .NET SDK:

```sh
dotnet restore tests/Switchboard.Standalone.Specs/Switchboard.Standalone.Specs.csproj --locked-mode
dotnet build tests/Switchboard.Standalone.Specs/Switchboard.Standalone.Specs.csproj --no-restore
dotnet run --project src/Switchboard.Standalone --no-build -- dry-run \
  --project example-project \
  --workspace /absolute/path/to/project \
  --broker http://127.0.0.1:5080/mcp
dotnet run --project tests/Switchboard.Standalone.Specs --no-build
```

The dry-run validates the operator-supplied project, absolute workspace and endpoint (HTTPS or a literal loopback IP for HTTP), then describes the integration stages. It creates no session and performs no network request. No hand-edited policy JSON, secret environment variable, or Codex configuration change is needed for this proof.

The reusable classes can be referenced by another .NET host. There are no new direct NuGet dependencies: the projects reference the existing broker project and use its pinned dependencies plus the framework/BCL.

## Why a native CLI hook is not the shipped identity adapter

The official [MCP guide](https://learn.chatgpt.com/docs/extend/mcp) documents shared Codex-host configuration, bearer authentication and header helpers. It does not establish a third-party, server-attested per-thread bearer binding. A configured server connection must not be treated as a unique conversation identity.

The official [hooks guide](https://learn.chatgpt.com/docs/hooks) exposes `session_id`, working directory and tool arguments, but states that subagent hooks use the parent session ID, some tool paths bypass the hook path, and MCP hook failures or unavailable servers do not block operations. It describes hooks as a guardrail rather than a complete enforcement boundary. These are useful lifecycle signals, but the reviewed contract does not establish the exact-thread, unforgeable, fail-closed identity path required here. Passing a hook's `session_id` or `cwd` into model-callable tool arguments would not solve that gap.

No hook, header helper or environment filter is installed by this project. No normal CLI invocation is intercepted.

## Experimental protocol boundary

The official [app-server reference](https://learn.chatgpt.com/docs/app-server) provides `thread/start`, host-issued `thread.id`, experimental `dynamicTools` and `item/tool/call`. Its `thread.sessionId` can identify a shared tree root, so the bridge deliberately ignores it for identity. App-server messages omit the `jsonrpc` member; Switchboard MCP requests include it.

The implementation follows these official source contracts, reviewed from upstream `main` on the date above:

- [`DynamicToolSpec` source](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/dynamic_tools.rs): the current canonical `type: "function"` union, `name`, `description`, `inputSchema`, and `deferLoading`
- [`ThreadStartParams` source](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/src/protocol/v2/thread.rs): imports the canonical dynamic-tool types and gates `dynamicTools` as experimental
- [`DynamicToolCallParams` schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/DynamicToolCallParams.json): `threadId`, `turnId`, `callId`, `tool`, `arguments`, optional `namespace`
- [`DynamicToolCallResponse` schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/DynamicToolCallResponse.json): `contentItems` and `success`; text items use `type: "inputText"`

These are a dated compatibility target. Read-only checks of the build environment's installed `codex-cli 0.159.0-alpha.7` matched all ten schema assertions on 2026-09-30; no app-server or model runtime was started. This is not verification of the operator's installation or native CLI behavior. Earlier releases used flat dynamic-tool declarations without `type`; check the exact installed version before any approved live pilot. The bridge does not silently downgrade schemas or attempt fallback authentication.

To compare already exported schemas without running Codex, use `python3 scripts/check_codex_schema.py --schema-dir PATH --cli-version VERSION`. It verifies the tool declaration, host thread/workspace response, callback attribution and response content shapes, and reports SHA-256 hashes. The export itself is the installed CLI's read-only `app-server generate-json-schema --experimental --out PATH` command. Schema compatibility does not establish runtime, fork, reconnect, approval or native terminal compatibility.

### Binding and call sequence

1. The trusted operator chooses the project, absolute workspace, broker endpoint, lifetime and intended routes. A model prompt, workspace claim, or hook payload cannot supply that authority.
2. If approved, use `StandaloneSession.Register` against the protected local broker database. The helper generates a fresh random secret and unique broker session ID, retains the secret in memory, and registers its hash. No route is added. Use the separate local operator CLI to grant exact routes; see [identity and operations](identity-and-operations.md).
3. `ConnectAsync` fetches the MCP catalog. An incompatible/missing required tool aborts setup and revokes the new registration. The bearer is used only in broker HTTP Authorization. It is never inserted into a dynamic tool, host request, process argument, environment, config file, URL, or log by this component.
4. A separately implemented trusted transport owner initializes app-server with experimental APIs, sends `initialized`, and sends the bridge's `ThreadStartRequest`. The request sketch uses the trusted workspace, read-only sandbox and `untrusted` approval policy. It starts no turn by itself.
5. Before the first turn, pass the **correlated response from that host transport** to `BindThreadStartResponseAsync`. The bridge verifies the exact response ID, success, `thread.id`, absence of fork provenance, and a required string `result.cwd` matching the approved workspace. Missing, null or non-string workspace evidence prevents activation. Equivalent native absolute paths and trailing directory separators are normalized; path comparison ignores case only on Windows. A different reported workspace is never adopted. It binds once; neither notifications nor model arguments may establish or replace the binding.
6. Only the trusted transport owner calls `DispatchAsync`, passing the generation captured when that connection was created **out of band**. Do not read a generation from callback parameters. The bridge checks exact `threadId`, required call attribution, namespace, tool allowlist and argument names before invoking its private authenticated broker client.
7. Stop dispatching and dispose the registration when that transport ends, setup fails, or the runtime is replaced. Never reconnect a different host to an old bridge. Local dispatch and HTTP are closed even if database revocation fails. `IsLocallyClosed` is separate from `RevocationConfirmed`; a failed revoke raises `revocation_unconfirmed`, and later `DisposeAsync` retries until confirmed. The operator must retry or explicitly revoke an unconfirmed session. Any in-flight operation may already have been accepted; closing is not a rollback. A forced process crash cannot execute disposal, so sessions also expire and the operator can explicitly revoke them.

`BindThreadStartResponseAsync` is an in-process trusted-host API, not an authentication endpoint. A caller who passes attacker-controlled JSON as a host response defeats the surrounding trust premise. This component does not attest the host binary or protect against a compromised launcher.

### Calls, retries and approvals

- Unknown, missing, forked or replaced exact thread IDs fail closed, even when `sessionId` matches. Fresh dispatcher instances get fresh runtime generations. One instance cannot rebind. Resume/handover support is intentionally not implemented.
- The broker continues to enforce authentication, expiration, routing, sender identity, dedupe and lease receipts on every actual operation. Model-supplied `sender`, credentials or registration fields are rejected. Project membership is never a grant.
- Repeated `(turnId, callId)` is rejected without repeating a broker operation or replaying previously authorized data. Changed tool/argument bytes produce a distinct conflict error. Only fingerprints are retained, bounded to 4,096 calls per runtime; they are not durable. A caller recovering a lost response must choose a new call ID and follow the broker's send/lease recovery contract.
- Broker transport errors return an unsuccessful, redacted tool response and are not automatically retried. An ambiguous send needs the same stable `dedupe_key`; a lost inbox response can leave a lease until expiry. Message processing is still at least once, not exactly-once side effects.
- The HTTP client explicitly disables proxy use and does not follow redirects, use cookies, log tokens, or support external Events callbacks. Plain HTTP requires a literal loopback IP address; DNS names including `localhost` are rejected. It bounds response size/time, correlates JSON/SSE response IDs, and accepts only the broker's text tool results.
- Non-tool server requests return an unsupported-request error. **No approval is granted.** A real transport host must leave approval handling with an explicit trusted user interface or stop the turn; forwarding every server request into this component is not a complete app-server client. It must not convert a bridge error into acceptance.

A secret being absent from model arguments is necessary, not sufficient OS isolation. Before live use, the launcher memory and broker database/admin surface must be inaccessible to agent-controlled execution. Same-user process memory, debugger access, writable binaries and access to the database cannot be secured by environment filtering alone. Managed strings are not guaranteed to be zeroed after disposal. No live isolation claim is made by the synthetic tests.

## Small decision before an authorized live pilot

The native CLI should remain the user's interface. The app-server reference now documents connecting that terminal UI with `codex --remote` to a local app-server. This is a possible experimental route, but it changes launch setup and does not by itself prove that a second bridge client owns the dynamic-tool callbacks or preserves approvals. **Do not adopt it as the default workflow without choosing and validating that setup.**

If the operator chooses a pilot:

1. Approve the exact local workspace/project, installed Codex binary/version, protected launcher/database location, test accounts, short session lifetime and harmless route pair. Separately approve any required new persistent access. Keep model quota use bounded.
2. Inspect the installed version's `generate-json-schema --experimental` output, without starting a model turn. Compare dynamic tools, callback attribution, response content and approval schemas with the dated contracts above. Stop on mismatch.
3. Decide whether to test a trusted app-server host or the existing CLI via its documented remote mode. For the latter, prove per-client dynamic-tool request ownership and normal CLI approval prompts before wiring credentials. This repository does not supply that transport layer.
4. Register isolated short-lived principals only after the host/isolation design is accepted. Grant only the exact A→B route. Prove unknown/fork/replacement IDs cannot call as A, then perform one harmless send/read/ack/status cycle and verify reverse-route denial.
5. Test disconnect/restart, revoke, lost response and approval refusal. Revoke/close the test principals and record the installed version, commands, isolation arrangement and observed results. Do not claim normal native-CLI compatibility until those checks pass.

Verification on 2026-09-30: locked restore passed; both new projects built with **0 warnings / 0 errors**; **71 standalone assertions passed**, including an actual MCP2 send/read/ack/status round-trip on loopback, exact-thread/generation denials, route and credential revocation, proxy/redirect refusal, literal-loopback restrictions, required host workspace evidence, native workspace normalization, startup cleanup and retry after a synthetic database revocation failure. The Windows case-insensitive branch is present with a platform-conditional regression, but this validation run was on Linux. The dry-run command also passed, and a live `start` command was rejected.

Current real-host outcome: **not run**. The protocol boundary and broker interaction are tested only with synthetic fixtures; no unattended processing or wake-on-event is implied.
