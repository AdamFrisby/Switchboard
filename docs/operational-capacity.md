# Operational capacity

Capacity policy is a trusted local operator setting. It changes storage admission limits, not who may connect or how long content is retained. Manager tools cannot inspect or modify it. New and upgraded stores keep their existing numeric limits until an operator explicitly applies a complete policy.

Stop all old broker and runner processes before upgrading. Mixed-version writers are unsupported. Keep the database, policy file and runner state outside agent-writeable directories. Database opening may migrate schema; the preview itself changes no policy, audit or authorization revision.

Use the foreground bundle's normal admin entry point:

```
switchboard admin /protected/broker.db capacity
switchboard admin /protected/broker.db capacity-preview /protected/capacity.json
switchboard admin /protected/broker.db capacity-apply /protected/capacity.json --expected-revision 0
```

Use the operational revision returned by inspection/preview. A racing configuration change rejects the apply. Reapplying the identical policy at its current revision is a no-op. The operational revision is separate from the authorization-policy revision, so a capacity change does not approve routes or invalidate frozen approval requests.

The JSON is one flat object, at most 8192 UTF-8 bytes. Every field below is required, case-sensitive and an integer. Duplicate, unknown, null and string-valued fields reject. All limits are positive. Version 1 is explicit opt-in with no disable/reset command.

| Field | Maximum | Charged content |
| --- | ---: | --- |
| formatVersion |1| Must equal1 |
| retainedSessions |131072| Session and credential tombstones, including closed/revoked |
| retainedBindings |65536| Trusted session/profile bindings |
| retainedScopes |16384| Manager delegation records |
| retainedRequests |32768| Pending and retained terminal approvals |
| retainedMessages |100000| All retained message rows |
| routes |65536| Current directed route pairs |
| managedRoutes |4096| Managed ownership records |
| retainedSubscriptions |262144| Callback identity rows, including inactive |
| retainedOutbox |524288| Inbox and approval delivery rows, including terminal |
| retainedApprovalEvents |262144| Approval delivery subset |
| activeCallbacksPerSession |128| Active, unexpired subscriptions |
| retainedCallbacksPerSession |256| All callback identities for a session; at least active limit |
| approvalFanout |8| Retained delivery rows per approval request |
| inboxFanout |4| Retained delivery rows per message |
| policyBytes |67108864| UTF-8 profile, scope and request JSON |
| messageBytes |1073741824| UTF-8 retained message bodies |
| eventBytes |536870912| Event bodies, callback URLs and encrypted signing material |
| auditBytes |2147483648| Audit charges plus reserved containment/progress bytes |
| dataBytes |4294967296| Combined logical row/text charges plus audit reserve and reusable lease headroom |

These are implementation ceilings, not a recommended fleet preset. A smaller configured limit can reject a combination of individually valid requests. Preview shows dimensions that cannot contain current retained usage, outstanding obligations and the configuration audit. Rejection is transactional and does not delete anything.

## Containment at capacity

New sessions, requests, messages, routes and callbacks reserve conservative space for their later close/revoke/deny, processing acknowledgement and finite callback completion. Closed sessions keep their later revoke allowance. Processed messages keep separate scrub and conversation-pruning allowances. A pending approval's decision allowance does not pay for arbitrary new approved routes; approving new authority must still fit its own storage obligations.

Repeated successful containment and processing-ACK replays add no second audit entry. Normal admission, retry generation, resubscription and configuration changes can fail with backpressure. The configured budget is an upper bound, not exact filesystem accounting or a guarantee against disk failure.

## Storage and restart

Counters and exact versioned SQLite triggers update in the same transaction as broker and trusted-runner operations. Startup checks their persisted values against the retained records. Missing or inconsistent metadata after opt-in fails closed; it cannot silently revert to legacy limits. A policy decrease cannot discard usage or future containment obligations.

The data charge includes retained text plus fixed logical row overhead. It excludes actual SQLite page/index overhead, WAL peaks, backups, temporary snapshots, filesystem allocation and runner receipt files. Maintain independent free-disk and inode headroom. A full disk can still prevent a write, including containment. Backups are additional copies; none of these settings promise physical erasure.

Quarantined recovery preserves the saved capacity policy and disables historical authority. If a fully terminal snapshot has no room for the new recovery record, recovery returns recovery_capacity without publishing an output or enlarging the policy. Keep operational headroom and a retained verified backup; the current command does not silently override that saved budget.

## Fleet limits that still apply

The existing 128-profile, 128-message per-inbox, 4096 live-message global, 16384-byte body, 60 sends/minute/session, 8-hop, 64-message conversation and 8-attempt processing limits remain. Transport request-rate admission and finite callback attempts remain. Capacity policy never relaxes those live-work controls.

Each runner root still permits 4096 immutable preparation receipt directories. Exact broker request lookup removes the earlier 4200-row reconciliation scan limit, but does not increase filesystem admission. Do not delete admitted receipts or reuse a session to hide an unknown previous launch; use deliberately separated operator roots and fresh approved identities.

For 70 agents sending 4 messages/hour,30 days produces 201600 messages. The 100000 retained-row ceiling requires explicit eligible compaction to sustain that arrival count. Conversations with a still-live participant remain pinned. Session/token tombstones remain. Callback fan-out, audit growth, shared policy bytes, backups and runner inodes must be included in sizing. No combined fleet preset is advertised by this release.

The [combined sizing experiment](capacity-combined-sizing.md) exercises current opt-in limits with
70 synthetic workers, 15 scopes, eight approval callbacks, four inbox callbacks, and both 1 KiB
and 16 KiB bodies. All 21 bounded checks passed; it remains short-window storage evidence with
synthetic callback outcomes, not a sustained deployment preset or HTTP performance claim.

The later [16-day sustained storage measurement](sustained-fleet-sizing.md) passed 119 checks with
daily 70-worker churn and four mixed-size messages per worker per day. Explicit eligible maintenance
kept work counts stable while identity, callback and audit history grew. [Real saved-runner sizing](runner-growth-sizing.md)
passed 51 checks and measures filesystem allocation separately. These bounded results do not
establish hourly churn, a 30-day fleet preset or target-host performance.
