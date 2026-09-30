# Native Copilot CLI: narrow first mode

Verified with official Copilot CLI **1.0.89 on Linux**, using only deterministic loopback model responses. This is distinct from the ACP proof and from the unsuccessful OpenRouter attempts. No live-model success is claimed.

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

The initial candidate is **one fresh native prompt-mode invocation per exact broker session**, with an operator-selected UUID/project/workspace, explicit routes, isolated state and revoke-on-exit. No replacement terminal interface is needed. Resume, `/new`, `/clear`, fork, remote attach and inherited subagents must not silently reuse its registration. A new runtime requires its own approved binding; pending work uses explicit broker handover.

Interactive exploration observed `/clear` replacing the UUID and a fork receiving another UUID with `source=resume`. Some switches did not emit an end event for the previous session. The automated terminal experiment did not complete every lifecycle transition reliably, so full interactive support remains unverified.

The [official hook reference](https://docs.github.com/en/copilot/reference/hooks-reference) also documents fail-open timeouts and configurable hook suppression. Treat hooks as audit/cleanup signals, not the sole authentication boundary. Sending a claimed session ID or directory in model-callable arguments is not a substitute for trusted launch attribution.

The C# launcher now validates its local and actual MCP binding before starting the child, passes MCP configuration through an inherited anonymous pipe, clears inherited environment, uses isolated state, refuses unsupported lifecycle flags and auto-loaded project configuration, and exposes unconfirmed cleanup. A forced launcher kill cannot execute its finalizer; finite session expiry and explicit operator revocation remain necessary. Child-tree termination is best effort, not an OS sandbox against deliberately detached descendants.

Cleanup checks both local storage and an actual HTTP 401 from the exact configured `/mcp` endpoint, with redirects/proxies/cookies disabled. A public per-process broker nonce is captured during authenticated preflight and must match on cleanup; it is correlation evidence, not authentication. A copied database, broker replacement/restart, unavailable transport, missing nonce or a different HTTP error cannot be reported as confirmed cleanup. A restarted broker may be safe, but the operator must verify it; an older broker without this nonce is unsupported by native mode. Generic MCP clients remain compatible.

## C# launcher acceptance milestone

```sh
dotnet src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll copilot --help
DOTNET_ROOT=/absolute/path/to/dotnet-root \
python3 scripts/copilot_launcher_journey.py --copilot /absolute/path/to/copilot --dotnet /absolute/path/to/dotnet
```

The second command verifies the real C# executable, actual native Copilot and broker, with three deterministic local provider requests: one exact-session `session_info` tool cycle, then a separate interrupted invocation. It checks normal exit and SIGTERM authority cleanup. It never reads a provider key or invokes an external model. Synthetic executable specs additionally cover killed children, startup failure, timeout, split-secret output, mismatched project/workspace/remote binding, and retryable storage cleanup.

The current implementation revokes on every exit, which also cancels pending messages. This is a safety milestone, **not yet the asynchronous standalone MVP**: accepted outgoing work must survive ordinary successful completion under a separate closed-session lifecycle. Explicit security revocation must continue cancelling it. Do not rely on fire-and-forget delivery from this milestone.

## Trusted launch inputs and workspace restriction

The operator pre-registers a fresh canonical lowercase UUID with harness `copilot-native`, the project label and the **actual canonical working directory**, an already approved per-session credential and finite expiry. The credential is supplied to the launcher by `--token-env VARIABLE`; it is not an argv value, model argument or persistent MCP configuration file. The same UUID must not be run concurrently by another launcher. Only explicit existing BYOK values are inherited, and unsupported provider command/header/transport overrides fail closed. The launcher does not enforce free pricing; operator-approved provider setup and any cost policy remain prerequisites.

For the initial mode, use a dedicated messaging directory with no auto-loaded Copilot/Claude hooks, settings, skills, agents, plugins or MCP configuration in its ancestry. Refusals name the exact path and suggest a clean separately bound workspace. Existing project files are never edited to make a launch succeed. Plain README/source/AGENTS text is not itself a rejection reason, and custom instruction loading is disabled.

A project label such as `Switchboard` is an operator-owned grouping label, **not proof the process runs in that source repository**. If the actual messaging cwd is `/work/messaging/session-a`, register that path, not `/work/source/Switchboard`. A different actual cwd requires a new binding. A clean messaging workspace intentionally does not grant source-repository access. Use separate approved OS isolation if a hostile repository or same-user process must be contained.

No real grants or user-workspace execution are created by these acceptance tests. Interactive/resume/fork/attach/subagent operation remains outside the supported identity guarantee.
