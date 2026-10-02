# Retention and storage diagnostics

The protected local operator CLI can preview and apply bounded terminal-payload maintenance:

```text
switchboard admin DATABASE retention
switchboard admin DATABASE payload-maintenance --retain-days 7 --limit 100
switchboard admin DATABASE payload-maintenance --retain-days 7 --limit 100 --apply
```

Preview is the default and changes no message, payload or route state. The result shows the original
expiry cutoff, eligible/selected counts, logical UTF-8 bytes and current storage counts. `--apply`
performs the maintenance transaction. Choose 1–365 retention days and a batch of 1–1,000 messages.
Nothing schedules it automatically, and no worker or manager MCP tool can invoke it.

Only bodies whose original message deadline is at least the selected number of days old are scrubbed.
Processed, expired and revoked work is terminal; expired dead letters are classified as expired first.
Unexpired pending, leased and recoverable dead-letter payloads remain intact. Explicit body inspection
returns null after scrubbing and includes `payloadScrubbedAt` so operators can distinguish retention
from an originally absent result.

Stable IDs, send fingerprints, original/current recipients, admission approval provenance, parent and
conversation identity, attempt counts, state and successful ACK receipts remain. Exact retries can
still dedupe and successful ACKs remain idempotent when current authority permits them. Maintenance
does not renew deadlines, reset attempts, create events or restore revoked work.

This is logical removal from current broker rows, not a forensic-erasure guarantee. SQLite can retain
old content in free pages or WAL files; backups and recipient-held copies have independent lifecycles.
See SQLite's [secure-delete documentation](https://www.sqlite.org/pragma.html#pragma_secure_delete)
and [WAL behavior](https://www.sqlite.org/wal.html). This command does not change database pragmas,
vacuum the store or delete backup files.

Scrubbing reduces retained source content but keeps metadata rows. The retained-record cap still
applies. `retention` reports remaining record capacity explicitly; reaching zero continues to reject
new work with backpressure. The separate whole-conversation operation below can reclaim eligible
message slots. Neither operation removes session/token tombstones, audit history or backup copies.

## Retire abandoned expired identities

An expired credential alone cannot be treated as an irreversible session closure. To make an
abandoned identity terminal before reclaiming its old conversations, use the separate local command:

```text
switchboard admin DATABASE expired-sessions --expired-for-hours 24 --limit 50
switchboard admin DATABASE expired-sessions --expired-for-hours 24 --limit 50 --apply
```

The default preview writes no audit, authority-clock, message or session state. It reports current
eligible identities and bounded authority-row estimates. Applying **recomputes** that selection in
one write transaction; the earlier preview is evidence for inspection, not an approval token for
an immutable list. Stop competing operator changes when an exact reviewed set is required.

Only still-open, unrevoked sessions whose credential expired at least the chosen 1–8,760 hours ago
qualify. Normally closed sessions are excluded so their accepted outgoing work keeps its original
closure semantics. Pending, leased or dead-letter work protects its sender, current and original
recipient, and its issuing manager even after an independent owner replaces the route. This includes
overdue work that ordinary expiry processing has not yet terminalized. Inspect/recover that work
first; this command does not expire it, move it, change its body or cancel it to force eligibility.

Application irreversibly revokes selected identities and removes their authority through the existing
revocation path. It retains identity/credential tombstones, messages, fingerprints and audit history.
Old credentials cannot become usable after clock rollback or registration replay. An expired inbox
needing successor handover remains protected; perform that explicit recovery before retirement.

Each pass selects at most 1–100 sessions (50 by default), scans at most 1,000 expired candidates, and
limits estimated affected authority rows to 1,000. Estimates conservatively overcount overlapping
roles and do not promise a physical disk-IO bound. A candidate exceeding the remaining budget is
reported and skipped. More than 100,000 unprocessed messages fails closed with `retirement_capacity`.
Use `--after SESSION_ID` with the returned `nextCursor` to inspect later candidates. The cursor skips
blocked and over-budget candidates in that pass; start a new pass after their work or authority changes.

Retirement is explicit maintenance, not a timer or a worker/manager tool. It can unblock the
whole-conversation operation below, but does not remove session/audit tombstones or solve indefinite
storage growth. The 100,000 retained-message cap remains an operating limit requiring maintenance
sizing and a separate archival design for sustained production load.

## Reclaim fully retired conversation records

```text
switchboard admin DATABASE retired-conversations --retain-days 7 --limit 100
switchboard admin DATABASE retired-conversations --retain-days 7 --limit 100 --apply
```

The default preview lists selected conversation IDs, message/event counts, last original expiry and
the resulting storage counts, without mutating message state. Applying permanently removes the
selected conversation's broker message metadata and related inbox notification records. Inspect the
preview before an authorized application. This command is local-operator-only and never runs itself.

Every message in a selected conversation must have passed its original expiry plus the selected
1–365 day horizon. Every sender, current recipient and original recipient must already be **closed
or revoked**. A credential that merely expired does not qualify: a clock rollback could make it
usable again. The command never closes or revokes sessions to make a conversation eligible.

The complete conversation is retained if any participant still has an unclosed, unrevoked session.
This includes active successor recipients after handover. Keeping the whole conversation preserves
authorized dedupe, processed-ACK replay and parent/hop/message-budget checks. No participant in a
removed conversation can authenticate again: immutable session IDs and credential hashes are
retained, and registration cannot renew/rebind them or reuse their tokens. Later clock rollback,
handover or stale event/ACK receipts cannot recreate removed records.

Application rechecks and removes a bounded selection in one SQLite write transaction. No partial
conversation is removed, and event rows are removed before their message foreign keys. `--limit`
bounds messages to 1–1,000 per pass; a second hard limit allows at most 10,000 associated event rows.
Only selected rows are classified as terminal; this command does not run global expiry or route maintenance.
An eligible conversation too large for the remaining batch is skipped, so a preview can show more
eligible conversations than selected ones. A conversation exceeding the maximum batch bounds needs
a separately designed archival operation; the command does not bypass its bounds.

After application, message inspection/status history for those conversations is no longer available.
Session/credential tombstones, approval policy and audit remain. Current work, active conversations
and the retained-record admission limit are unchanged. Capacity is reclaimed only for completed
session lifecycles; long-lived sessions can continue to pin old metadata.

Synthetic checks cover whole-conversation batches, real capacity reuse, preserved live dedupe/ACK
and conversation budgets, expiry-only exclusion, clock rollback, successor identity, stale events,
transaction rollback and concurrent close/reply/maintenance. These tests create their own databases;
they do not authorize removing real user data.

Physical cleanup and session/audit archival remain separate operational work. The explicit
[quarantined backup recovery](backup-snapshots.md) disables historical authority rather than
silently re-enabling credentials or routes revoked since the snapshot. Retention never runs recovery.
