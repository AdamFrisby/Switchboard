# Guarded Copilot BYOK one-shot probe

This is a narrowly bounded diagnostic, not a production integration or an end-to-end Copilot conversation proof. It uses the actual official Copilot CLI ACP client and an isolated synthetic Switchboard broker. The optional live stage permits **at most one** OpenRouter inference attempt. A complete conversational turn normally needs a second inference after tool execution; this probe deliberately denies that request.

No live inference was performed while implementing this harness. Its default mode is offline policy validation. Public model catalogue reads and loopback fake-provider tests do not consume a provider credential.

## Fixed boundary

- Model: `qwen/qwen3.8-27b:free`, never a router or list of models
- Inference endpoint: `https://openrouter.ai/api/v1/chat/completions`
- Public catalogue: `https://openrouter.ai/api/v1/models`
- Exactly one exposed tool: `--available-tools=switchboard/switchboard_session_info`
- Read-only synthetic principal: `synthetic-probe`, project `synthetic-project`, no routes or recipients
- Incoming request limit: 256 KiB; buffered upstream response limit: 512 KiB
- Output limit: 128 tokens
- Forced `tool_choice` naming the discovered session-info function; exactly one empty-argument call is enforced by the local response validator
- Fixed provider requirements: `max_price={prompt:0,completion:0,request:0}`, `allow_fallbacks=false`, `require_parameters=true`
- No model lists, router/fallback options, plugins, arbitrary metadata or alternate origin
- Verified TLS, all redirects refused, no automatic retry
- Each external HTTP operation is bounded to at most 30 seconds; the fixture has a 90-second hard process deadline, with normal work ending earlier to leave cleanup time

The HTTPS opener retains the normal environment-managed proxy route. The harness does not inspect or log proxy values, introduce proxy settings, disable TLS checks, or fall back to a direct route.

On 2026-09-30, the public catalogue was checked through that normal HTTPS route and listed the fixed model with `tools`, `tool_choice`, `max_tokens`, and zero prompt/completion prices. That snapshot is not admission: the live guard revalidates the catalogue immediately before creating its durable marker and loading the key. A missing model, changed price, unavailable required parameter or failed catalogue request blocks admission. The zero request-price ceiling is also enforced even when the catalogue omits that pricing field.

## What is transmitted

The harness first discovers the exact one-tool schema using a keyless fake-provider turn against the actual isolated CLI and broker. It validates the next request against that schema, the fixed model, the first-request role structure and the fixed synthetic prompt. Copilot 1.0.89 adds a `current_datetime` element; only that exact, fresh timestamp wrapper is accepted.

The guard then builds a new minimal envelope with fixed synthetic system/user text and a rebuilt canonical empty-object tool schema using only the allowlisted discovered function name. **Copilot's system context, temporary paths, timestamps, session IDs, arbitrary request metadata and tool results are not forwarded to OpenRouter.** Optional schema metadata is validated and never forwarded; the outbound tool description and argument shape are constants. Background/title/refinement prompts, even ones containing the marker, fail before admission or credential loading.

The response is buffered and checked for exactly one complete call to the expected function with `{}` arguments. The guard re-emits only that same safe tool action with its own synthetic call ID. It does not forward raw provider text, reasoning, identifiers or errors into Copilot logs. Wrong tools, extra arguments, multiple calls, malformed/truncated streams or a missing tool call fail closed after the attempt. Their admission remains consumed.

The synthetic session-info result is checked locally against the exact principal, harness, project, workspace, active status and empty recipient list in a subsequent request. That request is denied, never sent upstream. Even successful output reports `fullTurnProven=false`.

## Key and admission requirements

The guard never guesses a credential location. Only an explicitly authorized `--live --credential-file ... --state-dir ...` invocation can read one. Passing a credential or state option without `--live` is rejected before either path is consumed.

The operator must provide:

1. An existing private credential file: regular file, no final symlink, owned by the current Unix user, no group/world permissions (for example mode 0600 or 0400), nonempty and at most 16 KiB. After surrounding whitespace is trimmed, the token must contain only printable, non-whitespace ASCII characters
2. One existing, absolute, symlink-free private state directory, owned by that Unix user with no group/world permissions (normally 0700). Choose and retain it once for this probe. Never substitute a new timestamped directory on rerun
3. The already installed official Copilot executable and the prebuilt Release broker plus its installed .NET runtime

The key is loaded opaquely only inside the guard after request validation, fresh public catalogue verification and durable admission. It is used only for the one fixed HTTPS Authorization header. It is not placed in Copilot's environment, configuration, arguments, temporary files, output or raw exceptions. This is ordinary in-process memory handling, not a secure-memory/zeroization guarantee.

The immutable filename within the operator-selected directory is:

`copilot-openrouter-one-shot.admission.json`

Admission uses exclusive create (`O_EXCL` / CreateNew semantics), fsyncs the marker and directory before any key read, and is safe against concurrent processes using that same directory. Any existing entry, including a truncated file or symlink, blocks. There are no erase/reset flags and no automatic directory creation.

The durable marker deliberately stays `AMBIGUOUS` even when a successful response is reported. It means an attempt may already have occurred, and **must never be retried**. A timeout, interruption, rejected provider response, credential-file failure after admission, or cleanup failure does not release it. File permission/format incompatibility can therefore consume the marker with zero outbound inference: this is intentional fail-closed behavior. Do not inspect a live credential merely to preflight this task without authorization.

Keeping the same state directory is an operator invariant. Deleting it, replacing it, losing its storage or selecting another directory defeats cross-run history; the harness does not authorize any of those actions. A lost or uncertain record is not evidence that an attempt is safe to repeat.

## Commands

Offline validation (no network or credential):

```sh
python3 scripts/copilot_guarded_probe.py
python3 -m unittest discover -s tests -p test_copilot_guard.py -v
```

Public catalogue check only (no credential or inference):

```sh
python3 scripts/copilot_guarded_probe.py --check-catalog
```

Actual CLI/broker shape validation, loopback fake provider only:

```sh
DOTNET_ROOT=/absolute/path/to/installed/dotnet-root \
python3 scripts/copilot_guarded_probe.py --test-shape \
  --copilot /absolute/path/to/official/copilot \
  --dotnet /absolute/path/to/installed/dotnet \
  --server-dll src/Switchboard/bin/Release/net10.0/Switchboard.dll
```

Separately reviewed live command template (do not run merely because the keyless checks pass):

```sh
DOTNET_ROOT=/absolute/path/to/installed/dotnet-root \
python3 scripts/copilot_guarded_probe.py --live \
  --credential-file /operator-specified/existing/private-file \
  --state-dir /operator-selected/existing/fixed-private-state-directory \
  --copilot /absolute/path/to/official/copilot \
  --dotnet /absolute/path/to/installed/dotnet \
  --server-dll src/Switchboard/bin/Release/net10.0/Switchboard.dll
```

There is no credential-path default, model override, endpoint override, proxy override, reset option or automatic live retry. The exact key-consuming command must undergo ordinary action review independently of writing or testing this code.

## Isolation, cleanup and interpretation

The fixture copies the prebuilt broker to a new synthetic temporary directory, uses a new database, a fresh Git root with empty templates and hooks disabled, fresh HOME/COPILOT_HOME, offline Copilot mode, disabled builtin MCPs and disabled custom instructions. Copilot receives no provider credential. Its child environment is allowlisted; it does not inherit the parent environment wholesale. ACP requests for additional permissions are denied. Only the installed official executable is supported; these flags are not an OS/network sandbox for an arbitrary malicious binary.

SIGTERM is routed through normal interruption cleanup; SIGTERM/SIGINT are ignored while cleanup finishes, and the hard-stop watchdog remains active during that window. The broker, CLI and loopback listeners are each cleaned up independently. Normal completion deletes the synthetic fixture directory and emits a positive result only after cleanup succeeds. The separate operator state directory is never cleaned up. A 90-second hard-stop path kills known owned processes, exits without a success report and may leave synthetic diagnostic files; the admission still blocks future attempts.

A positive keyless result is `synthetic_shape_validated`, with zero external inference and no credential loaded. A positive live result is `one_inference_response_received`; inspect `syntheticSessionInfoObserved` separately. It does not assert a complete model turn, inbox workflow, delivery, acknowledgment, provider reliability or general free-model compatibility. A blocked result emits only fixed, redacted reason labels. It never prints raw HTTP/CLI exceptions, response bodies or authentication values.

The synthetic suite covers policy mismatch, oversized/duplicate JSON, strict prompt and timestamp matching, exact tool schema, forced zero-price/provider limits, unsafe routing fields, background/refinement rejection before key reads, catalogue failure, persistent replay, six-process concurrent admission, fsync failure, uncertain transport, denied tool-result inference, redirect refusal, bounded loopback transport timeout, TLS verification, safe fragmented-stream filtering and independent cleanup failure handling.

## Official references

- [GitHub: using BYOK models in Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/use-byok-models)
- [GitHub: ACP server and server-level tool filters](https://docs.github.com/en/copilot/reference/copilot-cli-reference/acp-server)
- [OpenRouter: provider routing and maximum prices](https://openrouter.ai/docs/guides/routing/provider-selection)

## Recorded bounded live attempt: 2026-09-30

The reviewed guard was invoked once after the public-catalogue and keyless checks. It returned `blocked / upstream_transport_failed`; no verifiable inference result or real-model tool action was established. The durable admission exists with `AMBIGUOUS` and retry forbidden. It was retained unchanged, and no retry, alternate model or replacement state directory was used. Raw provider responses and exceptions are deliberately unavailable in the output, so this evidence does not identify whether the upstream processed the request or the precise underlying failure.

The actual Copilot/fake-provider proof and all 29 guard safety checks remain successful. Real OpenRouter inference compatibility remains unverified; a new run must not be inferred safe from this failure. The known usable path is the quota-independent loopback acceptance test, not a claimed completed hosted-model conversation.

## Safe diagnostics for future runs

Transport failures now retain a small structured record: operation (`public_catalog` or `inference`), observed phase (`open_or_response_headers` or `read_body`), an allowlisted exception-type chain, bounded numeric errno/HTTP status, and no provider-controlled identifiers. The record never contains exception messages, URLs from errors, response text, arbitrary headers, credentials or prompt bodies. All request IDs are omitted, even if they look like valid opaque IDs: a provider could echo a credential suffix in that shape. Unknown exception class names are replaced.

Categories distinguish an observed HTTP rejection, TLS validation/failure, DNS/connection refusal, network unreachability, timeout or interrupted/uncertain transport. An HTTP rejection proves that a response with that status was seen; it does **not** establish provider processing/billing, and no category permits retry. The open phase includes several underlying network operations, so a precise socket/TLS subphase is only inferred when its typed exception supports it.

After a **new claim owned by this process**, an inference transport failure may create the separate private `copilot-openrouter-one-shot.transport.json` evidence file. Exclusive creation and fsync prevent replacement; diagnostic write failure is reported safely and does not release admission or enable a second request. Reopening an existing admission cannot add diagnostics to that old run. The original 2026-09-30 ambiguous admission and its missing detail remain unchanged; no inference was repeated to validate these diagnostics.

The diagnostic additions have synthetic coverage for HTTP status, exclusion of all request IDs and realistic credential-suffix echoes, nested TLS/DNS/socket failures, read-phase timeout, private-text canaries, immutable admission/evidence, failed diagnostic storage and refusal to write evidence for an old run.

## Separately authorized diagnostic outcome: 2026-09-30

After reviewing the structured-diagnostic changes, one separately recorded read-only diagnostic attempt was admitted. It received an **HTTP 404** on the fixed inference endpoint, in `open_or_response_headers`, classified as `http_rejection` with exception type `HTTPError`. Safe evidence persisted without headers, request IDs, response body or credentials. This establishes an HTTP response, not successful inference or confirmed provider processing.

The original and diagnostic admissions both remain `AMBIGUOUS` and forbid automatic retry. Neither record was reset, replaced or reused. No additional completion was made after this diagnostic result. A credential-free endpoint metadata lookup listed one zero-price ModelRun endpoint with status `-2`; its parameter list included tools/tool_choice but omitted parallel_tool_calls. Those are possible eligibility constraints, not a confirmed explanation of the 404; the status value's meaning was not established from authoritative documentation.

Real-provider inference remains unverified. Native Copilot lifecycle and normal-terminal support are separate from both this provider diagnostic and the passing ACP/MCP loopback tests.

## Future request eligibility

The minimal envelope no longer sends optional `parallel_tool_calls` or usage-stream options. The public parameter list did not advertise the former, and it is unnecessary because the response validator already refuses anything other than one call to the permitted function with empty arguments. `require_parameters=true`, the exact model, zero price caps and disabled fallback remain unchanged. Public-metadata regressions require every emitted model-control parameter (`tools`, `tool_choice`, `max_tokens`) before admission. This is a compatibility correction for future authorized tests, not proof that it caused the observed 404; neither admitted run was repeated.
