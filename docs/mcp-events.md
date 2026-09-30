# MCP Events adapter

Reviewed against the [official OpenAI MCP Events guide](https://developers.openai.com/plugins/build/mcp-events) and its linked [MCP Events draft](https://github.com/modelcontextprotocol/experimental-ext-triggers-events/blob/main/docs/design-sketch-proposal.md) on 2026-09-30.

The current ChatGPT integration uses MCP 2.0 protocol `2026-07-28`, webhook delivery and callback verification. Plain MCP tools, resource subscriptions or SSE do not imply a host will wake an agent. This implementation does not claim that a real Codex or ChatGPT session has been connected or awakened.

## SDK integration

The official [C# SDK 2.2.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.2.0) handles transport, tool invocation, legacy initialization and MCP2 request metadata. The Events draft is isolated behind the SDK's custom request-handler extension point. That SDK extension API is explicitly experimental (`MCPEXP002`); the warning suppression is scoped to the adapter registration, not the rest of the application. The version is exactly pinned. SDK protocol/HTTP routing validation remains in the path for Events as well as tools.

When Events are enabled, `server/discover` advertises `events` and `tools`. `events/list` lists `inbox.message_available`; `events/subscribe` and `events/unsubscribe` run on the same authenticated `/mcp` endpoint as tools. The sole filter is `session_id`, which must equal the authenticated principal. Subscription identity is deterministic over principal, callback URL, the fixed event name and its fixed session filter. Unknown arguments are rejected; MCP `_meta` is allowed as protocol metadata.

## Callback security

- Requires HTTPS, port 443, no URL credentials/fragments, and an operator-approved hostname
- Validates DNS at actual socket connection time, rejects local/private/reserved destinations (including mapped IPv6), and connects to the checked address
- Preserves the original hostname for TLS validation; does not follow redirects or use proxy configuration/cookies
- Applies the same destination checks to verification and delivery
- Uses a fresh one-use random verification challenge, a ten-second timeout, a bounded response body, and constant-time echoed challenge comparison
- Requires `whsec_` base64 signing keys of 24–64 bytes
- Caches successful verification for five minutes, bound to principal, URL and key; refreshes with a replacement key are verified separately
- Encrypts persisted callback keys with AES-256-GCM and binds ciphertext to subscription identity; the operator must supply and separately protect the encryption key

An event contains only its stable event ID, occurrence timestamp, fixed event name, message/session IDs and null cursor. One serialized body is HMAC-SHA256 signed and sent unchanged. Headers use Standard Webhooks' `webhook-id`, `webhook-timestamp`, `webhook-signature` and `X-MCP-Subscription-Id`. A rotated key keeps a five-minute dual-signature window, including repeated refreshes during that window.

## Lifetime and recovery

Default subscription lifetime is one hour, maximum one day. Requested shorter positive TTLs are respected to whole seconds; the minimum is one second. An unlimited request is granted a finite lifetime. Subscription state, encrypted keys and outbox attempts survive restart. On expiry, revocation or unsubscribe, delivery stops. Repeated unsubscribe is harmless and scoped to the authenticated owner.

There is no Events replay cursor. The durable inbox remains the recovery mechanism. Matching subscriptions receive an outbox record atomically with new message acceptance. Messages accepted while there is no subscription are still readable but do not later replay as historical wake-ups. Removing a route cancels an associated pending wake-up; restoring a route makes valid inbox work readable again without promising a new event.

## Enable only after approved setup

Set `Switchboard__EventsEnabled=true`, an exact semicolon-separated `Switchboard__CallbackHosts` list, and `Switchboard__SecretEncryptionKey` containing a separately provisioned base64 32-byte encryption key. Provisioning real credentials or subscriptions is not part of the synthetic milestone. Store neither key nor session tokens in repository files.

Production validation still needs an approved real callback owner, host/plugin subscription setup, TLS hosting and an end-to-end wake/read/ack check. Synthetic specifications test the endpoint lifecycle and signing/destination rules without external data transmission. In-memory HTTP handlers additionally exercise the actual challenge parser, exact-byte/dual-key signing, timeouts, cancellation, redirect responses, payload limits and HTTP outcome classification. Their injection constructor is internal to the friend test assembly; production construction always uses the hardened socket handler. Real DNS/TLS/socket and redirect enforcement still need a network-isolated server/harness before rollout.
