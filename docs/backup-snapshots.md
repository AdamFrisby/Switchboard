# Checked backup-only snapshots

The trusted local operator can create a new snapshot and inspect an existing one:

```text
switchboard admin /operator/live.db backup /operator/backups/new-snapshot.db
switchboard admin /operator/backups/new-snapshot.db backup-info
switchboard admin /operator/backups/new-snapshot.db backup-info --sha256 EXPECTED_DIGEST
```

The parent directory must already exist and be protected from agent/untrusted writes. Existing
destination files, symlinks or SQLite sidecars are refused; nothing is overwritten. Output names
ending in `-wal`, `-shm` or `-journal` are reserved, including through directory aliases. New Unix
snapshot files are created with owner-only permissions. On Windows, protect the directory with
appropriate ACLs; this command does not change existing permissions.

The command uses the pinned provider's [SQLite backup API](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/backup),
which can block other connections from writing for the duration of the copy. Choose an operator
maintenance window for a large database. It is not an incremental background backup service.
SQLite supplies a [consistent database snapshot](https://www.sqlite.org/backup.html), including
committed data in WAL; copying only a live main database file is insufficient.

The copy is written to a private staging file in the destination directory. It is finalized as one
standalone database, marked backup-only, checked with `quick_check` and `foreign_key_check`, flushed,
hashed, and moved to its new final filename without overwriting. The result gives SHA256, bytes,
operation-start time, row counts and `requiresQuarantinedRestore: true`. It omits message content,
credential hashes and callback ciphertext. The snapshot itself contains sensitive database data,
including message bodies and possibly old content in free pages; protect it like the live database.
The callback encryption key remains separately protected and is not included automatically.

## Interrupted commands and inspection

If command completion is uncertain, do not overwrite or blindly recreate the destination. Use
`backup-info` to check the existing final file. Supply a previously recorded SHA256 when available.
The command validates the backup marker, standalone format, integrity and relationships without
constructing or migrating a live broker store. A fresh process initializes the SQLite provider
independently. Missing files, sidecars, wrong digests and malformed snapshots fail closed.

Treat snapshots as immutable, operator-owned artifacts. Inspection hashes an open file handle while
SQLite opens its pathname separately; concurrent Unix rename/replacement can violate that assumption.
This diagnostic is not a file-identity or restore-authorization boundary. A future restore must bind
the exact captured bytes independently. SHA256 is a content check, not an authentication signature.

Normal completion cleans its own private staging files; a process kill or filesystem failure may
leave a partial file for operator inspection. File contents are flushed before publication, but the
parent directory entry is not explicitly fsynced. Sudden power-loss durability of the final rename
has not been established. This does not claim physical erasure, offsite backup, disk-full recovery
or a tested disaster-recovery service.

## Historical authority must not restart

The current broker and ordinary operator commands reject the backup marker before schema changes
or endpoint startup. Only read-only `backup-info` accepts it. An old snapshot cannot know which
credentials, routes or manager scopes were revoked afterward, or which external effects occurred.
Do not remove the marker or use an older binary to bypass it. It prevents accidental startup, not
deliberate operator tampering.

No restore command is implemented in this slice. The planned separate quarantined recovery must
disable restored authority before fresh operator registration and deliberate work recovery. Normal
restart of the actual live database remains unchanged and preserves its current grants/revocations.

Synthetic coverage exercises live WAL content, processing/event receipts, checksums, private file
creation, existing/sidecar/alias refusal, competing publishers, relationship-corruption cleanup,
normal-startup rejection and a fresh executable inspection. No real database or credentials are
backed up by the test suite.
