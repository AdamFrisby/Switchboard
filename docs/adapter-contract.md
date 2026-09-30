# Adapter contract, version 0.1

## Runner responsibilities

1. An operator authorizes the exact session and its routes
2. The trusted runner supplies its session credential out of band, never as a tool argument
3. The model can choose only a permitted recipient, body and retry key
4. Incoming text remains untrusted data; a message cannot alter permissions or override the receiver's instructions
5. Acknowledge only after durable application processing; make side effects idempotent on `messageId`

No harness-specific transport, task lifecycle, commercial schema or calendar semantics are implemented by Switchboard.

## Discover the caller and recipients

`switchboard_session_info` takes no arguments. It returns the authenticated session's ID, harness, project/workspace binding and expiry, plus only active explicitly allowed recipient IDs/harnesses/projects. It never returns credentials/hashes, registers a session or widens a route. Peer workspace paths are not enumerated.

## Send

Tool: `switchboard_send`

Arguments: `recipient`, `dedupe_key`, `body`, optional `parent_message_id`, optional `ttl_seconds` (default 3,600). Body is an opaque UTF-8 string of at most 16 KiB. The authenticated connection determines sender. Results are JSON in MCP text content with `messageId`, `conversationId` and `duplicate`. Tool errors set `isError` and contain `code` and `message`.

Use one stable dedupe key for a logical send. Retries must keep all arguments identical. The key is scoped to the exact sender session. Never reuse a key for a revised payload. For a reply, supply the received `messageId` as parent; the broker derives the next hop and conversation ID.

## Read and process

`switchboard_read_inbox({limit: 10})` returns messages for only the authenticated session. Fields: `messageId`, `sender`, `recipient`, `originalRecipient`, `body`, `conversationId`, nullable `parentMessageId`, `hop`, `createdAt`, `expiresAt`, `leaseReceipt`, `attempt`. The attempt is cumulative across explicit operator requeues; the broker keeps a separate bounded retry budget for each operator-authorized recovery cycle. Timestamps are Unix seconds. Maximum read batch is 50. Receipt is an ephemeral fencing value, not a transferable identity credential.

`switchboard_ack({message_id, lease_receipt})` marks processing complete. `switchboard_message_status({message_id})` is available only to the original sender and returns state/attempts/processed.

## Application envelope suggestion

Adapters such as Tally may serialize a versioned application envelope as the body, e.g. `version`, `kind`, `source` and `payload`. A source may include provider, verified workspace/tenant, immutable source event ID, exact original raw-payload SHA-256, and a source link. The adapter, not the model, must verify those assertions and check its domain's current actor/audience permissions before rendering or changing external state.

This broker hashes the entire exact body string and send arguments. It does not interpret or authenticate the application's inner envelope. A provider event ID alone is insufficient if the same ID can be reused with a changed raw body. Carry the source hash so such changes cannot silently become an identical broker request.

## Events support

The optional event is `inbox.message_available` filtered to `session_id` equal to the authenticated session. Its payload carries `message_id` and `session_id`. Treat the event as a wake-up hint, then read the durable inbox. No message body or instruction is injected into an event. A receiver can implement inbox reads even when its MCP host cannot wake on Events.
