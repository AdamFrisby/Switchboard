# Payload retention and storage diagnostics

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
new work with backpressure. Tombstone/session compaction, physical cleanup and safe backup restoration
need their own operator policy and verification. Restoring an old snapshot must not silently re-enable
credentials or routes that were revoked after that snapshot.
