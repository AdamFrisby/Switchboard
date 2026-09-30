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

A practical launcher still needs to validate its approved broker binding, keep the credential out of model-controlled files, refuse unsupported lifecycle flags, revoke after normal/abnormal child exit and expose unconfirmed cleanup. A forced launcher kill cannot execute its finalizer; finite session expiry and explicit operator revocation remain necessary. Real grants and execution isolation require an approved operator setup. The tests above do not create that setup for a user workspace.
