# GitHub Copilot CLI acceptance

Validated 2026-09-30 against official **GitHub Copilot CLI 1.0.89** on Linux x64.

The reusable test runs the real Copilot CLI and its real HTTP MCP client against Switchboard, with a deterministic local streaming provider in place of a model. It needs **no GitHub login, OpenRouter key, paid model, Codex quota or externally hosted service**. It does not install Copilot or change the user's normal configuration.

```sh
# First build Switchboard, then supply your existing official executable.
python3 scripts/copilot_synthetic.py \
  --copilot /absolute/path/to/copilot \
  --dotnet /absolute/path/to/dotnet
```

The broker DLL defaults to `src/Switchboard/bin/Release/net10.0/Switchboard.dll`; use `--server-dll` for another already-built Release location. Python 3 uses only its standard library. The harness copies the server output before starting it, so another build cannot change its binaries mid-run.

## Verified outcome

**14 checks passed; 20 deterministic loopback provider requests; zero external model requests.**

- The installed CLI negotiated ACP v1 and advertised HTTP MCP support
- Two sessions inside the same Copilot process returned different ACP session IDs
- Each session had its own operator-bound project/workspace and synthetic bearer
- Session/MCP setup required no model request
- The actual CLI discovered and called only the five Switchboard tools
- A sent to B on its explicit route; B could not borrow A's authority to reply
- An identical send retry retained its message ID
- B read and acknowledged its lease; A observed processed status
- B replied only after the operator granted B→A explicitly
- Removing A→B immediately blocked another duplicate send over the existing connection

The broker is a real child process, registration/routes use the ordinary operator CLI, and Copilot is a real child process. Only the provider output is scripted; it chooses known harmless tool calls and returns valid streaming OpenAI-style chunks. This proves protocol and routing behavior without relying on model obedience or availability.

## Isolation and limitations

The harness creates a fresh system-temporary root with empty synthetic Git workspaces and a separate `COPILOT_HOME`/`HOME`, clears inherited environment variables, enables Copilot's offline mode, disables custom instructions and built-in MCP servers, and permits only the named Switchboard tool set. ACP filesystem/terminal capabilities are not offered. Fresh Git roots with empty templates prevent ancestor MCP/hook configuration discovery; custom instructions are disabled explicitly. Unexpected permission requests are declined. No user repository is opened. All endpoints are owned loopback listeners; the fixture has no external model URL or credential-file option.

Temporary test artifacts are retained in fresh `switchboard-copilot-synthetic-*` system-temporary directories for diagnostics. They contain only synthetic sessions/messages. Cleanup independently attempts every owned resource, and a final success is emitted only after cleanup completes; a forcibly killed controller may need operator cleanup. This is a functional acceptance test, not an operating-system sandbox or proof that a same-user agent shell cannot read other processes/files.

ACP passes MCP settings per session. That verified boundary is useful for a trusted launcher, but it does not establish behavior for Copilot's normal terminal UI, fork/resume/load, replacement runtimes, or shared global MCP configuration. A real operator adapter must keep those transitions explicit and create/revoke exact bindings; it must not treat one process-wide token as every future conversation's identity. Wake-on-event is not implied. Active recipients read the durable inbox.

## Installation and provenance

Use the [official installation instructions](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/install-copilot-cli). The reviewed package is `@github/copilot@1.0.89`, from the official npm registry, matching [GitHub's release](https://github.com/github/copilot-cli/releases/tag/v1.0.89). The isolated test installation disabled install scripts. Its three installed packages had verified registry signatures, one verified attestation, and no listed npm advisory findings. These facts do not substitute for future release review. Copilot is an optional test tool, not a broker dependency.

## BYOK and a later real-model test

GitHub documents [OpenAI-compatible BYOK](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/use-byok-models), [per-session ACP MCP configuration](https://docs.github.com/en/copilot/reference/copilot-cli-reference/acp-server), and [HTTP/stdio MCP](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers). Installed help confirms those interfaces. BYOK needs streaming and tool calling. Offline mode suppresses GitHub services but a remote provider still receives the prompt.

No real-provider test is included in this script. Before one, approve the exact synthetic scope and secure credential consumption, verify a current exact `:free` model, and enforce [OpenRouter provider limits](https://openrouter.ai/docs/guides/routing/provider-selection) such as zero maximum price and disabled fallbacks. Copilot's documented environment controls do not establish those request-body limits. Background utility prompts also need rejection before admission. A bounded transport guard must retain an ambiguous outcome and refuse automatic replay. Do not paste provider or broker keys into prompts, command arguments, logs or repository configuration.

A separate [one-shot diagnostic guard](copilot-live-probe.md) provides offline policy checks, real CLI keyless shape checks, and an explicitly gated single-inference mode. Its default operation never loads a provider key. The ordinary acceptance fixture above remains independent of external inference.

The separately authorized one-shot OpenRouter attempt returned a redacted upstream transport failure and retained an ambiguous, non-retryable admission. It did not establish real-provider inference compatibility; see the recorded outcome in the guard guide.

The [native CLI guide](copilot-native.md) separately verifies normal `copilot -p` session identity and a real MCP call using anonymous-pipe configuration. This does not rely on ACP and does not replace the native UI. The first supported-launcher target is fresh single-session prompt mode; interactive switching and inherited subagents remain outside its identity guarantee.

On 2026-10-02, the pinned official native Linux x64 binary also passed 14 nine-tool manager checks
with seven deterministic local provider responses. All four scoped management tools were exercised;
normal manager exit preserved an approved route until explicit owner revocation. Current isolated
installation/advisory evidence is in [the test-tool record](copilot-test-install.json). Registry signature
verification reported no invalid/missing signatures, and npm audit listed zero vulnerabilities.
The ordinary npm JavaScript loader is outside the supported extra-descriptor path; select the
[actual native executable](copilot-native.md#select-the-actual-native-executable).
