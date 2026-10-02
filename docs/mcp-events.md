# MCP Events adapter

Reviewed against the [official OpenAI MCP Events guide](https://developers.openai.com/plugins/build/mcp-events) and its linked [MCP Events draft](https://github.com/modelcontextprotocol/experimental-ext-triggers-events/blob/main/docs/design-sketch-proposal.md) on 2026-10-01.

The current ChatGPT integration uses MCP 2.0 protocol `2026-07-28`, webhook delivery and callback verification. Plain MCP tools, resource subscriptions or SSE do not imply a host will wake an agent. This implementation does not claim that a real Codex or ChatGPT session has been connected or awakened.

## SDK integration

The official [C# SDK 2.2.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.2.0) handles transport, tool invocation, legacy initialization and MCP2 request metadata. The Events draft is isolated behind the SDK's custom request-handler extension point. That SDK extension API is explicitly experimental (`MCPEXP002`); the warning suppression is scoped to the adapter registration, not the rest of the application. The version is exactly pinned. SDK protocol/HTTP routing validation remains in the path for Events as well as tools.

When Events are enabled, `server/discover` advertises `events` and `tools`. `events/list` lists `inbox.message_available`; a currently delegated manager also sees `approval.request_available`. `events/subscribe` and `events/unsubscribe` run on the same authenticated `/mcp` endpoint as tools. The inbox filter is `session_id`, which must equal the authenticated principal. The approval filter is `scope_id`, which must belong to that exact manager session. Subscription identity includes owner, callback URL, event name and filter; existing inbox identities remain unchanged. Unknown arguments are rejected; MCP `_meta` is protocol metadata, never authority.

## Callback security

- Requires HTTPS, port 443, no URL credentials/fragments, and an operator-approved hostname
- Validates DNS at actual socket connection time, rejects local/private/reserved destinations (including mapped IPv6), and connects to the checked address
- Preserves the original hostname for TLS validation; does not follow redirects or use proxy configuration/cookies
- Applies the same destination checks to verification and delivery
- Uses a fresh one-use random verification challenge, a ten-second timeout, a bounded response body, and constant-time echoed challenge comparison
- Requires `whsec_` base64 signing keys of 24–64 bytes
- Caches successful verification for five minutes, bound to principal, URL and key; refreshes with a replacement key are verified separately
- Encrypts persisted callback keys with AES-256-GCM and binds ciphertext to subscription identity; the operator must supply and separately protect the encryption key

An event contains only its stable event ID, occurrence timestamp, fixed event name, identifying IDs and null cursor. Inbox payloads carry message/session IDs; approval payloads carry request/scope/manager-session IDs. No message body, project path, credential or request prose is copied into the callback. One serialized body is HMAC-SHA256 signed and sent unchanged. Headers use Standard Webhooks' `webhook-id`, `webhook-timestamp`, `webhook-signature` and `X-MCP-Subscription-Id`. A rotated key keeps a five-minute dual-signature window, including repeated refreshes during that window.

## Lifetime and recovery

Default subscription lifetime is one hour, maximum one day. Requested shorter positive TTLs are respected to whole seconds; the minimum is one second. An unlimited request is granted a finite lifetime. Subscription state, encrypted keys and outbox attempts survive restart. On expiry, revocation or unsubscribe, delivery stops. Repeated unsubscribe is harmless and scoped to the authenticated owner.

There is no Events replay cursor. The durable inbox remains the recovery mechanism. Matching subscriptions receive an outbox record atomically with new message acceptance. Messages accepted while there is no subscription are still readable but do not later replay as historical wake-ups. Removing a route cancels an associated pending wake-up; restoring a route makes valid inbox work readable again without promising a new event.

## Wake a delegated approval manager

First the operator provisions the manager's exact identity and finite scope through the [connection approval workflow](connection-approvals.md). The chosen host must actually support MCP Events. Native Copilot's manager-tool opt-in alone does not create a webhook receiver or wake a sleeping CLI.

After separately approved callback setup, the host subscribes to `approval.request_available` with `arguments: { "scope_id": "EXACT_OWNER_ISSUED_SCOPE" }`, webhook delivery and a signing secret. Scope authority is checked before callback verification and again when saving the subscription. The requested lifetime is capped by the scope's original expiry; null or absent TTL remains finite. The callback URL and secret are never supplied by an approval request or manager-written request text.

A new trusted connection request and its matching notifications commit together. A new or refreshed subscription also checks current pending requests. That is a bounded current-work snapshot, not historical replay: stable event IDs prevent refresh from resetting already received/dead/cancelled events or their attempt budgets. Managers recover missed or exhausted wakes by inspecting their pending-request tool. No recurring model call or polling scheduler is created by the broker.

Eligibility is evaluated at request admission and subscription/refresh. A request with more remaining lifetime than the manager may grant can become eligible as time passes; elapsed time alone does not enqueue a wake. Inspect pending work or refresh the subscription in that case. Temporary system-clock rollback pauses existing event work without cancelling its recoverable event/lease. Bounded stale-row cleanup batches continue cooperatively while more due work remains, instead of imposing the worker's idle delay on every batch.

On receipt, inspect the exact request through `switchboard_approval_requests`, verify its sender/recipients, fingerprint and current policy revision, and decide through the scoped tools. Notification receipt means only transport receipt; it never approves the connection. Matching excludes foreign profiles and same-principal self-expansion. Pending state, policy/profile revision, exact participant validity, scope, session and original deadlines are checked again when claiming and immediately before dispatch. An already sent callback cannot be withdrawn; tools still enforce current authority.

Normal manager Close stops its callbacks and future management access. Its earlier approved routes keep their original deadlines. Explicit session or scope revocation cancels derived authority. An authenticated former manager can unsubscribe its exact owner/event/scope/URL identity after scope revocation. If callback configuration changes between claim and send, the stale lease is released for another bounded attempt with the current key; no event ID, body or deadline is renewed.

Approval notifications share the existing outbox/worker with inbox notifications. The transactional schema migration preserves old inbox IDs, leases, attempts and receipts. At most 65,536 approval-notification records are retained; a full store rejects request/subscription admission atomically. `policy-prune` removes notifications with their request detail after seven days beyond the original request expiry. This bound is separate from the still-retained message-record cap.

Upgrade all broker processes using the database together. Mixed old/new broker binaries and binary downgrade against the migrated event schema are unsupported; an older worker does not understand approval subjects. Existing MCP inbox clients remain compatible.

The synthetic suite covers authenticated MCP2 catalog/subscription handling and finite TTL, current pending seeds, cross-scope and same-principal exclusion, restart/retry, schema migration, stale leases/rotation, revocation, atomic rollback and capacity. No real manager callback or hosted approval workflow has been connected by those tests.

## Enable only after approved setup

Set `Switchboard__EventsEnabled=true`, an exact semicolon-separated `Switchboard__CallbackHosts` list, and `Switchboard__SecretEncryptionKey` containing a separately provisioned base64 32-byte encryption key. Provisioning real credentials or subscriptions is not part of the synthetic milestone. Store neither key nor session tokens in repository files.

Production validation still needs an approved real callback owner, host/plugin subscription setup, TLS hosting and an end-to-end wake/read/ack check. Synthetic specifications test the endpoint lifecycle and signing/destination rules without external data transmission. In-memory HTTP handlers additionally exercise the actual challenge parser, exact-byte/dual-key signing, timeouts, cancellation, redirect responses, payload limits and HTTP outcome classification. Their injection constructor is internal to the friend test assembly; production construction always uses the hardened socket handler.

The normal broker suite also includes `CallbackTransportCases`: a real loopback HTTPS receiver and
actual MCP manager calls. An ephemeral test CA is trusted only by that fixture client; hostname
validation stays enabled, certificate downloads/proxies/redirects/cookies are disabled, and no OS
trust store or real callback configuration changes. Its 16 checks cover:

- TLS hostname mismatch and redirect refusal before a valid verification response
- Exact-byte signed challenge verification and signed HTTP delivery, including a 503 retry
- A 202 callback receipt deliberately held before broker completion, controlled broker shutdown,
  and restart after the real 30-second outbox lease expires
- Stable duplicate event ID/body with fresh signatures, durable receiver dedupe and stale completion fencing
- The manager's authenticated current-request read and explicit idempotent approval decision
- Scope revocation before pending dispatch and during an awaited callback-verification round trip

Callback receipt leaves the connection request pending until the separate MCP decision. The
fixture contains no model, real provider, hosted subscription or external callback. Its socket
connector maps only fixed synthetic names to its own listener, so production public-DNS resolution,
address-selection/rebinding protection and deployment TLS still need separate acceptance. This is
actual isolated TLS/HTTP and durable workflow evidence, not proof that a hosted agent wakes.
