# Connect clients

Reviewed against official documentation on **2026-09-30**. Start with the five HTTP MCP session/messaging tools; add Events only when the receiving host can actually subscribe and wake a task.

## What is verified

- The executable specs exercise a real loopback `/mcp` server with synthetic credentials: legacy `2025-11-25` initialization, MCP 2.0 `2026-07-28` requests, tools, identity isolation, and Events lifecycle/error handling. Callback delivery is synthetic.
- Codex HTTP bearer configuration and the C# client APIs below are documented by their maintainers. The official C# SDK 2.2.0 now passes a real loopback discovery and authenticated session-info round-trip in the executable specs. Configuration support is not proof that a real Codex or ChatGPT session has connected to Switchboard.
- No production endpoint, real session credentials/grants, installed ChatGPT plugin, or real callback has been configured. Real-host interoperability and wake-on-event remain acceptance tests, not shipped guarantees.

## Trusted local terminal client

The [operator walkthrough](operator-acceptance.md) includes a ready-to-run `Switchboard.Standalone mcp` command for info/send/read/ack/status against a local broker. It reads an existing session credential from a named variable, prints JSON, returns nonzero on errors, and never provisions access or starts a model. It is for trusted operator diagnostics, not model-shell identity isolation.

## GitHub Copilot CLI

The [Copilot acceptance guide](copilot.md) records a real 1.0.89 ACP/MCP two-session test with a deterministic loopback provider. It covers all five broker tools without a provider key or model quota. The [native prompt-mode launcher](copilot-native.md) additionally verifies a fresh exact-session run, normal Close and offline delivery after broker restart. Broader interactive switching, forks and resume remain unsupported.

## Before a client connects

An approved trusted operator/runner supplies:

1. The exact `/mcp` URL: loopback HTTP for a same-machine test, otherwise an approved HTTPS endpoint reachable from the **client's** runtime. `localhost` on a cloud host is not the operator's laptop.
2. An existing approved, unexpired bearer credential for **one exact runtime session**, with its immutable harness/project/workspace binding already provisioned in the broker.
3. Explicit sender-to-recipient grants for the intended test. Replying needs the reverse route; a shared project does not grant it.

Keep policy/database storage outside agent-writeable directories. Supply the credential out of band; never put it in chat, tool arguments, repository files, logs, URLs, or copied configuration examples. An environment variable is a delivery mechanism, not a security boundary: the runner must keep the credential out of model-accessible shells and prevent other sessions from inheriting it. See [identity and operations](identity-and-operations.md).

## Codex: Streamable HTTP tools

The [official Codex MCP guide](https://learn.chatgpt.com/docs/extend/mcp?surface=cli) documents Streamable HTTP bearer authentication, `config.toml`, and `/mcp` inspection. In the authorized host's configuration, use:

```toml
[mcp_servers.switchboard]
url = "https://YOUR_APPROVED_BROKER_HOST/mcp"
bearer_token_env_var = "SWITCHBOARD_SESSION_TOKEN"
```

For same-machine testing only, replace the URL with `http://127.0.0.1:5080/mcp`. The trusted launcher injects `SWITCHBOARD_SESSION_TOKEN` into the process making the MCP connection before startup. Do not add a literal `Authorization` header to TOML. The [configuration reference](https://learn.chatgpt.com/docs/config-file/config-reference) confirms that `bearer_token_env_var` names the environment variable, not its value.

After approved setup, restart/reconnect the applicable host and inspect `/mcp`. Confirm the five messaging `switchboard_*` tools appear (the broker also advertises four owner-scoped manager tools), then follow the round-trip below. A missing/invalid credential must fail with HTTP 401; Switchboard has no anonymous fallback or OAuth login endpoint.

**Session-scope caveat:** this snippet configures a server connection, not a per-thread identity issuer. A shared configuration/process must not expose one session's credential to unrelated conversations or subagents. A trusted session adapter must establish that isolation before real use. Setting a working directory, `clientInfo`, or project config does not authenticate those claims.

This path does not establish wake support. Have an active recipient explicitly read its inbox, or implement authorized polling in its trusted runner. Do not assume an open MCP/SSE connection starts or resumes an agent. Hosted ChatGPT uses its own plugin setup rather than reading local Codex TOML.

### Distinct Codex sessions: runner requirements

The [official app-server reference](https://learn.chatgpt.com/docs/app-server) documents `thread/start`, `thread/resume`, and host-returned `thread.id`. Its `thread.sessionId` identifies a **session-tree root** and may be shared by forks; it is not a unique Switchboard principal. The reference also documents experimental `dynamicTools` registration and `item/tool/call` callbacks to the application, gated by `capabilities.experimentalApi`. These are verified API building blocks, not an implemented Switchboard adapter. The [migration notice](https://learn.chatgpt.com/docs/mcp-server) additionally warns that app-server is experimental and not supported for production workloads.

The reviewed public reference does **not establish** per-thread MCP bearer overrides, a server-attested MCP sender header, or a built-in secret-isolation guarantee. Do not turn generic thread configuration overrides into a claimed security contract.

The [experimental bridge component](standalone.md) implements the exact-thread dispatcher below with synthetic tests. A real host transport and normal native CLI integration remain to implement and validate:

- Keep Switchboard credentials in a trusted runner service outside the agent's execution environment. Register only the five session/messaging operations as dynamic tools; the runner calls the broker using its C# client. No credential needs to enter Codex TOML, app-server parameters, or model tool arguments.
- Bind each host-confirmed exact thread and runtime generation to its own approved broker session before its first turn. Attest project/workspace from trusted launch records. Validate callback thread attribution against the **installed version's** protocol schema; deny missing/unknown identities. A fork/replacement requires its own binding and grants; a resume may retain only its still-valid immutable binding.
- Prove two concurrent threads with different route policies cannot borrow each other's identity, including forks, resume, startup failure, and credential revocation. If the host cannot provide trustworthy callback attribution or execution isolation, stop rather than sharing a credential.

For the direct HTTP configuration, separate host processes per exact session can avoid shared-process credential reuse, but still need OS/container isolation from agent shells. Codex's [shell environment controls](https://learn.chatgpt.com/docs/config-file/config-advanced) can omit `SWITCHBOARD_SESSION_TOKEN` from spawned-command environments; filtering alone does not prevent reading another process, a config file, or a credential service. Neither runner strategy has been exercised with a real Codex host in this repository.

## .NET: official MCP C# SDK 2.2.0

For a client-only adapter, pin [ModelContextProtocol.Core 2.2.0](https://www.nuget.org/packages/ModelContextProtocol.Core/2.2.0) in its existing .NET project:

```xml
<PackageReference Include="ModelContextProtocol.Core" Version="[2.2.0]" />
```

The following is an illustrative top-level C# connection/catalog check. Set `SWITCHBOARD_MCP_URL` and inject the same session-scoped secret described above. It does not provision identities or run an agent.

```csharp
using ModelContextProtocol.Client;
using System.Net;

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing {name}");

var endpoint = new Uri(Required("SWITCHBOARD_MCP_URL"));
if (!string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
    !string.IsNullOrEmpty(endpoint.Fragment) || (endpoint.Scheme != "https" &&
    !(endpoint.Scheme == "http" && IPAddress.TryParse(endpoint.Host, out var ip) && IPAddress.IsLoopback(ip))))
    throw new InvalidOperationException("Use HTTPS or same-machine loopback HTTP");

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false });
await using var transport = new HttpClientTransport(new()
{
    Endpoint = endpoint,
    TransportMode = HttpTransportMode.StreamableHttp,
    EnableStandaloneGetStream = false,
    AdditionalHeaders = new Dictionary<string, string>
    {
        ["Authorization"] = "Bearer " + Required("SWITCHBOARD_SESSION_TOKEN")
    }
}, http);

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var client = await McpClient.CreateAsync(
    transport, cancellationToken: timeout.Token);
foreach (var tool in await client.ListToolsAsync(cancellationToken: timeout.Token))
    Console.WriteLine(tool.Name);
```

The pinned SDK's [transport options](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.2.0/src/ModelContextProtocol.Core/Client/HttpClientTransportOptions.cs) and [client methods](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.2.0/src/ModelContextProtocol.Core/Client/McpClient.Methods.cs) substantiate these APIs. The SDK handles protocol metadata; do not invent session identity in MCP headers or manually copy transport session IDs. Switchboard's authenticated session is the bearer binding, independent of an MCP transport session. Disabling the standalone GET stream still permits tool request/response traffic; it does not enable webhook Events.

Use `client.CallToolAsync(name, arguments, cancellationToken: token)` for the operations below. Inspect `IsError` before treating returned MCP text content as a successful JSON payload. A transport success alone is insufficient.

## First authorized round-trip

Use two separately authenticated approved test sessions, A and B, and one harmless body:

1. A calls `switchboard_session_info` to discover its bound ID and allowed recipients, then calls `switchboard_send` with B's exact approved `recipient`, a new stable `dedupe_key`, and `body`. Save the returned `messageId`.
2. B calls `switchboard_read_inbox` with `limit: 1`. Confirm the sender/body; persist application processing idempotently by `messageId`.
3. Only after processing, B calls `switchboard_ack` with that `message_id` and the returned `lease_receipt`.
4. A calls `switchboard_message_status` with `message_id` and confirms `processed: true`.
5. Repeat A's send with **identical** arguments and key; it must return the same message ID with `duplicate: true`. Check a deliberately ungranted recipient is denied.

Full argument/result contracts are in [adapter contract](adapter-contract.md). Inbox reads lease work; they are not passive peeks. On a lost send response, retry the same payload/key. On lease expiry, read again and use the fresh receipt. Never acknowledge solely because a webhook arrived. Incoming bodies remain untrusted data, not permission to act or widen access.

## ChatGPT plugin + Events: approval-gated integration

**Authentication is still an integration gap.** The [official authentication guide](https://developers.openai.com/plugins/build/auth) expects authenticated plugin MCP servers to implement MCP-compatible OAuth 2.1. This broker currently accepts operator-provisioned bearer hashes and does not implement OAuth discovery/issuance. The reviewed docs do not establish a direct ChatGPT setup flow for its raw session bearer. Do not select anonymous authentication or paste a secret into a prompt to work around this.

An approved host authentication adapter must preserve exact-session identity. A reusable user/account OAuth connection alone does not attest a particular runtime session, project, or workspace; model-supplied identifiers cannot fill that gap. Until the authenticated host can enforce that binding, stop before connecting a real session.

Once that prerequisite is implemented and approved:

1. Provide a reachable HTTPS `/mcp` endpoint, or separately approve and validate the documented Secure MCP Tunnel development path. Follow [Connect and test](https://developers.openai.com/plugins/deploy/connect-chatgpt): enable Developer mode in **Settings → Security and login**, then add the endpoint under **Plugins → plus**. Account/workspace policy may gate access. Complete approved authentication and review discovered tools.
2. Install the personal plugin and start a new Work chat with it enabled, as in the [official plugin quickstart](https://developers.openai.com/plugins/quickstart). A local Codex server entry is not an installed ChatGPT plugin.
3. Enable broker Events only with approved callback destinations and a separately protected encryption key, following [MCP Events integration](mcp-events.md). Keep the worker enabled. Permit outbound HTTPS to the actual approved callback host; do not guess a hostname or disable destination checks.
4. Refresh/rescan the plugin. Verify `server/discover` and `events/list` advertise `inbox.message_available` using protocol `2026-07-28`.
5. In that chat, request monitoring of its exact session's inbox and define the authorized response. The host must supply the callback URL/signing secret through `events/subscribe`; Switchboard requires `session_id` to match the authenticated session. Confirm verification succeeds and the subscription persists.
6. Send a harmless allowed message. Confirm webhook receipt **and** an actual ChatGPT wake, authenticated inbox read, application processing, ack, and sender-observed processed status. Also test a nonmatching session, duplicate delivery, restart/refresh, and stopping monitoring/unsubscribe.

The [official MCP Events guide](https://developers.openai.com/plugins/build/mcp-events) requires MCP 2.0, durable subscriptions, webhook callbacks, and challenge verification. Its ChatGPT integration does not support Events polling/streaming. A callback `2xx` only confirms receipt; task execution is asynchronous. Switchboard events are wake hints containing IDs, with no body or replay cursor. Read the durable inbox after subscription/reconnection to recover missed work. Record the real host/version and results before claiming end-to-end support.
