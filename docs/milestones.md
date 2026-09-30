# Milestones

## 0.1: synthetic durable session messaging

Implemented exact authenticated session routing, SQLite inbox/outbox, durable send/read/ack and status tools, explicit handover/revocation, bounded retries/rates/storage, and an optional MCP Events adapter. The latest validated build passes 109 executable specifications, including a 70-session / 15-project binding smoke scenario, parallel dedupe/lease claims, restart and poison-message cases, loopback MCP tools and Events metadata/error handling.

An additional loopback harness passes six actual abrupt-process restart checks, including a real 60-second lease expiry.

Local build: zero warnings/errors. Hosted CI has not run: existing GitHub access lacks workflow scope; a nonexecuting template is included at docs/ci-template.yml. Full transitive NuGet vulnerability/deprecation scans: no listed findings as of 2026-09-30. Repository remains private and MIT licensed. External integration, deployment and real persistent credentials are not configured.

Independent review of the first frozen slice found two P2 recovery defects: exhausted handovers could leave unreadable pending messages, and stale 410 responses could deactivate refreshed subscriptions. Both now have targeted fixes and regression coverage, including legacy-schema migration and event-lease recovery.

## Next bounded validation slice

1. Network-isolated DNS/TLS/socket and redirect enforcement tests, beyond the verified in-memory challenge/signature/HTTP-failure paths
2. SQLite backup/restore, disk-full and mid-transaction fault exercises beyond the verified send/lease/ack process-kill cases
3. An adapter that consumes the exact session/message contract without duplicating an existing orchestrator
4. Operator-visible dead-letter, audit and retention controls with preserved dedupe tombstones

## Approval-gated rollout

A real runner or ChatGPT Events integration requires an approved session issuer, scoped credentials, approved callback host and TLS hosting. Choose and verify one synthetic-to-real session pair first. A successful synthetic test must not be presented as evidence that ordinary MCP hosts can wake agents or that a production host has processed a message.
