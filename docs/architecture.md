# Architecture and durability

## Data ownership

The broker persists immutable session bindings, exact directed route grants, inbox messages, event subscriptions/delivery attempts and owner-issued approval policy. Audit records contain identifiers and transitions, not message bodies or tokens. SQLite runs with foreign keys, WAL journaling and FULL synchronization. Each operation opens its own connection and acquires an immediate transaction for related decisions and changes.

A `send` transaction checks current identity and routing, compares a SHA-256 request fingerprint under `(sender session, dedupe key)`, applies bounds, inserts the inbox message, and inserts outbox records for active matching subscriptions. No HTTP calls occur in the transaction. The original recipient is retained independently from the current recipient for audited handover.

Dedupe covers the exact message body string, recipient, parent ID, TTL and optional absolute deadline. Omitted/null absolute deadlines retain the legacy fingerprint format. Effective expiry is the earlier of acceptance plus TTL and the supplied Unix deadline; a late first arrival is rejected, while an identical prior acceptance can recover its receipt without extending expiry. A conflicting request under the same key fails. A retry of the same accepted request returns the same message ID. Authorization is rechecked even for a duplicate. If a route or sender has been revoked, retrying an old acceptance cannot be used to bypass that revocation.

## Processing states

`pending -> leased -> processed`

A lease is a bounded processing claim, not an acknowledgement. Reading returns a new unpredictable receipt. A repeat read cannot claim a live lease. Once the lease expires another read can issue a new receipt and increment the attempt. A stale receipt cannot complete a new lease. Repeating the last successfully committed acknowledgement is idempotent.

Expiry, exhaustion and revocation lead to `expired`, `dead` or `revoked`. These records remain for audit and deduplication. A denied route suspends inbox readability until explicitly granted again. Session security revocation cancels pending inbound and outbound work. Normal closure is different: it disables all session tool authority and callbacks, fences inbound leases, and preserves already accepted outgoing work under current routing/recipient validity and each message's frozen deadline. A sender closed while still authorized retains an immutable `closed_at < expires_at` proof; its later credential expiry is not a new deadline for accepted work. Normal Close rejects already expired active sessions. Explicit handover can recover their inbox only: a late or missing closure timestamp never restores outgoing authority. Direct owner routes have no separate timed grant; managed approval routes carry an immutable authority deadline. Close does not create or renew either kind of route. Explicit revoke remains terminal even if Close races or arrives later.

Explicit same-project/workspace handover closes the predecessor, moves its eligible inbox without inheriting routes, and preserves outgoing sender provenance. A durable successor pointer prevents overlapping handovers from selecting different targets. Existing revoked predecessors cannot be rehabilitated. Closing/handing over does not transfer a sender credential or confer new model authority.

The broker cannot atomically commit an agent's remote side effect alongside an acknowledgement. A crash between those actions can repeat the side effect. Consumers need their own durable processed-message ledger, idempotent target operation or application outbox.

## Event states

`pending -> leased -> received` is transport delivery only. Transient failures return to pending with exponential backoff (maximum 300 seconds); there are at most eight attempts. Permanent failures or exhaustion become `dead`. `410` also disables the subscription only if its revision still matches the claimed delivery; `413` is not retried. The event ID and body remain unchanged across retries, while each HTTP attempt gets a fresh signing timestamp and signature.

A lease survives process loss, and completion is fenced by its receipt. Each successful subscription refresh increments a persisted revision so an older in-flight 410 cannot revoke newer subscription state. Before dispatch, subscriptions, sender and recipient sessions, message TTL and exact routing are rechecked. Revoked/unsubscribed/expired work is cancelled. An HTTP request already in flight cannot be unsent; recipients must still use the authenticated inbox/ack path and apply their own permission checks. Callback events contain IDs only, not message text.

Approval wakes use the same outbox with an explicit approval-request subject instead of a message subject. Their current pending state, policy/profile binding, scope and exact participants are revalidated. A request/notification admission is one transaction; notifications never create messages or routes. Subscription seed/refresh preserves stable received/dead/cancelled event records. The schema migration copies old message leases/receipt state without replay. Retained approval events have a separate 65,536-row bound and are removed with request detail after its seven-day post-expiry retention.

## Bounds

Defaults are 128 active messages per inbox, 4,096 globally, 16 KiB per message body, TTL 1 second to 24 hours, 60 accepted sends per sender per rolling minute, and 100,000 retained message records. A full retained store fails closed with backpressure. Explicit [retention maintenance](retention.md) can scrub terminal payloads or remove complete expired conversations whose every participant is irreversibly closed/revoked. A separate bounded command can terminally retire abandoned expired identities only when no unprocessed direct or manager-authorized work depends on them. It retains immutable session/token tombstones and never removes metadata reachable by an active participant. No automatic cleanup runs; long-lived active sessions can pin old conversations. Session/audit archival remains separate work; [backup recovery](backup-snapshots.md) explicitly quarantines historical authority.

Processing defaults: 60-second leases, eight attempts. Conversation parents must be addressed to the sender. Conversation ID and hop count are server-derived; default maximum is eight hops and 64 messages per conversation. This does not prove a model cannot start a new conversation; sender rate limits, queue bounds and the hard retained-record cap also apply.

HTTP requests are bounded to 64 KiB and 120 requests per authenticated session per minute. Callback verification is limited to four concurrent requests and a bounded five-minute verification cache. At most four active callback subscriptions and 64 retained callback identities are allowed per session. Callback requests time out after 10 seconds.

## Scope limits

- Single-node SQLite, not a multi-region distributed queue
- No external orchestrator or agent lifecycle management
- No consumer business-domain data model
- No broker-mediated exactly-once remote side effects
- No guaranteed Events replay or ordering
- No production load benchmark, backup/restore drill or successful live-model inference proof yet

## Executable abrupt-process check

`scripts/crash_recovery.py` validates six loopback-only cases against the built Release server. It kills only child processes it started: immediately after acknowledged send, after acquiring a processing lease, and after acknowledging processing. Restarts preserve dedupe and message IDs, preserve unexpired leases, redeliver after the real 60-second lease duration with a new receipt, reject the old receipt and retain the final processed state. This is actual process loss, not only reopening a database connection. It does not yet simulate loss during an in-progress SQLite transaction, filesystem failure or backup restore.

## HTTP isolation and callback logic checks

The executable core suite includes concurrent authenticated MCP calls from differently authorized sessions, rejection of browser Origin requests even with valid credentials, and rejection of unapproved Host values. Callback protocol logic is exercised with in-memory HTTP handlers: matching/mismatched/malformed/non-object/oversized challenges; independently recomputed exact-byte signatures and key rotation; fresh retry signatures; HTTP 408/429/500 versus 410/413/400/302; payload limits; connection failures; and caller cancellation. These do not replace testing real DNS rebinding, TLS, sockets or network redirects.

## Operator registry and recovery

The protected local CLI initializes the database, registers immutable sessions, changes exact routes, revokes sessions and performs explicit successor handover. It is not an HTTP or MCP administration endpoint. A legacy JSON bootstrap is atomic and only applies to an empty registry; restarts never replay old grants over current database policy. New Unix database files are created with owner-only access, but this does not substitute for runner/process isolation or an operator-owned directory.

Diagnostics omit message content by default, expose current policy holds, support exact message lookup and cursor pagination, and keep credentials/hashes out of output. Explicit dead-letter requeue checks current identities, routes, expiry and capacity. It preserves the original message ID, body, dedupe fingerprint, deadline and cumulative delivery count, while resetting only the current processing-attempt budget. A fresh wake-up event ID is issued atomically for active matching subscriptions; old in-flight completions cannot mutate the reissued event. Processed, expired or revoked work cannot be requeued.

The read-only session-info tool returns the authenticated session's trusted binding and its currently allowed active recipient IDs. It does not expose unrelated session records or grant authority based on shared projects.
