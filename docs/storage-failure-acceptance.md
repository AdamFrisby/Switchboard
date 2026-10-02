# Storage-failure acceptance

The Linux x64 fixture passed 31 focused checks; the existing 768 broker and 253 standalone
regressions also passed. All five Release projects built with zero warnings/errors.
[Evidence and exact source/DLL hashes](evidence/storage-failures/manifest.json) distinguish this
source fix from the unchanged 00ad0a8 packaged release.

The Linux x64 fixture uses fresh synthetic databases and child processes. It neither fills the
shared filesystem nor changes a deployed broker. It is reproducible with the existing locked
runtime and packages; no production fault-injection hook or new dependency is required.

```sh
dotnet run --project tests/Switchboard.Specs --configuration Release --no-build -- --storage-failure-check
```

The normal `scripts/check.sh` includes this fixture on Linux x64 and explicitly reports it unrun
on other platforms. Each fault child has a finite deadline; the parent terminates only its own
child. File-size limits are confined to that child and capped at 2 MiB. The SQLite-full write loop
is bounded to 32 messages of 16 KiB. All inputs and fault modes are committed test code.

## Tested boundaries

- A test-child-only SQLite auto-extension applies `max_page_count` to each new fixture connection.
  A real send returns **SQLITE_FULL (13)**. The failed transaction changes no message, outbox,
  audit or capacity counter, and creates no accepted dedupe record. Removing the disposable fault
  permits the same frozen request/deadline to succeed once; old accepted work survives reopening.
- A Linux child file-size ceiling causes actual **EFBIG**, without consuming free space globally.
  Backup and recovery leave the source digest unchanged, publish no final name and clean their
  own failed stage. A fresh attempt after that resource refusal succeeds. Recovered authority
  remains quarantined; this is not an authority rollback.
- Direct copy writes and a final buffered write are both covered. The latter uses a valid
  512-byte-page snapshot with a final copy chunk smaller than 4 KiB. The resource limit permits
  the preceding chunks and refuses the final buffered write at flush/disposal.
- Process termination at SQLite statement-start gates interrupts a backup before its marker,
  quarantine after its first revocation update, and migration after an added column. The final
  namespace remains absent; interrupted transactions roll back; a new attempt completes safely.
- Process termination immediately before or after the atomic publication primitive leaves either
  no final name or the complete immutable bytes. Reconciliation never overwrites the winner.

The first run exposed a .NET 10 behavior that ordinary IOException-only handling misses: Unix
EFBIG can surface as ArgumentOutOfRangeException. Recovery previously allowed this to escape its
storage classification, so the operator reported invalid arguments for valid input. The fix
normalizes this exception **only inside the known-bounds file-capture block**, including buffered
Flush/Dispose, to `recovery_failed` with a destination-file-limit explanation. Public argument
validation and the SQLite/quarantine transaction are outside that catch.

## Operator recovery and limits

A failed operation is not evidence that a revoke, ACK or model action committed. Restore write
capacity and inspect the authoritative database/receipt before deciding what to retry. Logical
reserved audit capacity cannot guarantee successful writes during physical storage failure.

A killed process can leave a private `.partial` stage. Never configure it as a live database or
publish/adopt it by renaming. An interrupted backup before marker creation can contain an unmarked
copy of historical authority; it stays inside the protected operator directory. A later operation
uses a fresh staging name and does not remove or adopt the orphan. Inspect it only after confirming
its writer is gone; follow the operator's approved cleanup/retention procedure. Interrupted recovery
retains the snapshot fence after SQLite rollback. Existing final outputs remain authoritative and
are never overwritten to make a retry work.

These checks prove the specified SQLite, process-loss and file-limit behavior on the cloud Linux
x64 executor. A SQLite page ceiling is not actual filesystem ENOSPC. A process file-size limit is
not a full volume. Killing a child is not power loss. Directory-fsync durability, target-host disk
failure, filesystem allocation, service supervision and public-network behavior remain separate
acceptance gates. No live setup, installed service, real credential or retention change follows
from this fixture.

References: [SQLite auto-extension](https://sqlite.org/c3ref/auto_extension.html),
[page-count ceiling](https://sqlite.org/pragma.html#pragma_max_page_count),
[statement-start trace semantics](https://sqlite.org/c3ref/c_trace.html),
[.NET Unix I/O error mapping](https://github.com/dotnet/runtime/blob/main/src/libraries/Common/src/Interop/Unix/Interop.IOErrors.cs)
and [buffered FileStream strategy](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/Strategies/BufferedFileStreamStrategy.cs).
