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
This diagnostic is not a file-identity or restore-authorization boundary. The explicit restore below binds
the exact captured bytes independently; it does not use this inspection as an authorization step. SHA256 is a content check, not an authentication signature.

Normal completion cleans its own private staging files; a process kill or filesystem failure may
leave a partial file for operator inspection. File contents are flushed before publication, but the
parent directory entry is not explicitly fsynced. Sudden power-loss durability of the final directory entry
has not been established. This does not claim physical erasure, offsite backup, disk-full recovery
or a tested disaster-recovery service.

## Historical authority must not restart

The current broker and ordinary operator commands reject the backup marker before schema changes
or endpoint startup. `backup-info` inspects it; `restore-quarantined` captures it into a separate private staging file. An old snapshot cannot know which
credentials, routes or manager scopes were revoked afterward, or which external effects occurred.
Do not remove the marker or use an older binary to bypass it. It prevents accidental startup, not
deliberate operator tampering.

Normal restart of the actual live database preserves its current grants/revocations. Disaster recovery
is a separate command and cannot make that same guarantee about history after a backup.

## Explicit quarantined recovery

```text
switchboard admin /operator/backups/new-snapshot.db restore-quarantined /operator/recovered.db --sha256 SAVED_DIGEST
switchboard admin /operator/recovered.db recovery-info
switchboard admin /operator/recovered.db status
switchboard admin /operator/recovered.db sessions
switchboard admin /operator/recovered.db messages --limit 20
```

Use the digest saved with the backup through a trusted channel. The digest checks chosen content;
it is not a signature or proof that an arbitrary supplied database is trustworthy. The input must
be an operator-owned Switchboard snapshot, between 512 bytes and 8 GiB, without sidecars. Supported
format-v1 tables/columns are checked; unknown future tables/columns, triggers, views, virtual tables and generated columns
fail closed. These are compatibility checks, not exact verification of every constraint or index;
arbitrary hostile SQLite files are outside the trusted-input boundary. Existing output files and sidecars are never overwritten. Protect both directories
from concurrent untrusted writes.

Restore captures a finite number of bytes from one open input handle into a private staging file,
hashes those same bytes, and opens only that copy with SQLite. It verifies format, integrity and
relationships before an atomic quarantine transaction. The transaction:

- Irreversibly revokes every old session, retaining known session IDs and token hashes as tombstones
- Removes owner and managed routes and profile ceilings, disables profiles, revokes manager scopes,
  and retires pending/approved connection requests
- Makes pending/leased/dead messages revoked and clears processing leases, while retaining original
  source, provenance, fingerprints, deadlines and already-processed state for local inspection
- Disables every subscription, clears callback ciphertext and cancels outstanding callback attempts
- Records the recovery ID and source digest in audit, and persists a bootstrap fence even for an
  empty registry; an old startup policy file can never automatically seed recovered credentials

Only after these checks does it remove the snapshot startup marker, commit, recheck integrity,
flush and publish the fresh file. The result contains counts, source/output hashes and
`requiresFreshRegistration: true`; it contains no source text, tokens or callback secrets.
Normal process restart, clock rollback, dead-letter requeue and successor handover cannot re-enable
the historical identities or work. Explicit owner configuration and fresh, separately approved
session credentials are required. No credentials are generated by this command.

Inspect the retained work and application receipts before deliberately issuing any new message.
A snapshot may predate an external effect or processing ACK, so automatic replay would risk
repeating it. Consumers still need durable idempotency. Credentials or effects created after the
snapshot are unknowable here; restoring does not revoke them in other systems. The original live
database and snapshot remain untouched. This command does not switch a running service's path.

If completion is uncertain, inspect the proposed output with `recovery-info` and normal operator status;
the durable receipt identifies the source digest, recovery ID and time even after subsequent writes.
do not overwrite it or blindly issue work again. Existing directory trust, Unix/Windows permissions,
private partial-file cleanup and final-publication power-loss limits above apply to recovery as well.
Policy revision saturation remains fail-closed; restoration does not reset a saturated revision or
clock floor to manufacture new management authority. Retained data still consumes the normal row
caps and is subject to the explicit retention commands. No physical erasure is claimed.

Synthetic coverage exercises live WAL content, processing/event receipts, checksums, private file
creation, existing/sidecar/alias refusal, competing publishers, relationship-corruption cleanup,
normal-startup rejection and a fresh executable inspection. No real database or credentials are
backed up by the test suite.

Synthetic recovery tests also cover later revocation absent from the snapshot, empty old-format
bootstrap fencing, second recovery, stale processing leases, callback cancellation, exact source
preservation, transaction-abort cleanup, competing publishers and fresh-process CLI use.

The separate [stopped-version upgrade walkthrough](upgrade-recovery.md) runs actual old/current
executables and verifies that live upgrade preserves authority while historical recovery disables it.

## Concurrent new-target publication

Backup, quarantined recovery and runner receipts use an atomic new-target primitive. On Linux/macOS,
`link(2)` publishes the complete, closed staging inode or refuses an existing destination; no
copy/rename fallback is used. The caller then cleans only its own staging name. A filesystem that
cannot perform this operation fails closed. Windows retains same-directory no-replace move.

The previous Unix implementation used `File.Move(overwrite:false)`. Its
[.NET10.0.12 implementation](https://github.com/dotnet/runtime/blob/v10.0.12/src/libraries/System.Private.CoreLib/src/System/IO/FileSystem.Unix.cs#L193-L214)
can check absence and then rename, leaving a race. A retained diagnostic reproduced two successful
publishers for one target. Earlier passing runs did not establish the claimed no-overwrite guarantee.
The corrected tests race different bytes through threads and independent processes, including actual
backup, recovery and runner commands; they verify one winner, its exact final bytes, refusal of an
existing target, and owned-stage cleanup. Runtime evidence is Linux; macOS/Windows remain unrun here.
This correction does not add directory fsync, hostile-directory protection or power-loss guarantees.
