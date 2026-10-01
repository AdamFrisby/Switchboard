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

Physical cleanup, session/audit archival and safe backup restoration remain separate operational
work. Restoring an old snapshot must not silently re-enable credentials or routes that were revoked
after that snapshot. No restore command is supplied by these retention features.
