# Saved runner growth: 2026-10-02

The optional real-receipt fixture passed 51 checks in 130 seconds against production source
`00ad0a86b53df19bf8242a9238a19fa53bfc4851`. It created 1,120 exact worker preparations,
operator decisions, one-shot launch admissions and terminal outcomes across 15 saved runner roots.
All native invocations used an injected success delegate; no child or provider was contacted.
[Raw measurements and source/DLL hashes](capacity-runner-growth-measurement.json) are included.

Sixteen batches of 70 sessions represent **counts for daily churn over 16 days**. This fixture uses
the runner's real clock and fixed two-hour deadlines. It does not claim that runner execution or
credential validity spanned 16 elapsed days. Each saved launch has one exact recipient; wider
recipient arrays and different pathname lengths can increase serialized receipt sizes. The separate
broker workload uses two peer approval requests per worker and accelerated time
for actual retention-boundary checks.

After each cohort, reopening the first runner preserves its original completed receipt bytes and
refuses another launch. Four immutable JSON records remain for each completed invocation. None
are removed, including old admission evidence. Saved files contain neither synthetic credentials
nor the test prompt. The routine uses public/trusted broker operations and the actual RunnerState
implementation; it does not fabricate receipt files for a filesystem-only projection.

| Measured item | Result |
| --- | ---: |
| Completed receipts | 1,120 |
| Files including config and lock files | 4,510 |
| Directories including runner roots | 1,150 |
| Logical file bytes | 1,332,486 |
| Linux allocated bytes including directories | 23,244,800 |
| Distinct inodes including directories | 5,660 |
| Largest root | 80 of the unchanged 4,096-receipt bound |

Allocation is `st_blocks * 512` on this filesystem. It excludes the broker database, workspace,
logs, backups and filesystem metadata outside those blocks. The allocation is much larger than
the serialized records, so a logical-byte budget is not a disk/inode budget.

The roots retain all receipts. At this distribution, the busiest projects receive five new receipts
per daily cohort. Arithmetic gives 819 complete such cohorts before the next cohort would exceed
a single root's 4,096 limit; that is a projection, not an executed 819-day test. Hourly churn would
consume the same busiest-root count in about 34 days. Broker identity/audit and retained-work limits
can bind earlier. Rotating an approved root is a deliberate operator configuration decision;
copying or clearing receipts is not permission to repeat an admitted or unknown invocation.

## Reproduce

After the documented locked Release build:

```sh
dotnet run --project tests/Switchboard.Standalone.Specs --configuration Release --no-build -- --runner-growth-sizing
python3 scripts/measure-runner-growth.py artifacts/runner-growth-RESULT_ID
```

The optional fixture records partial progress in its fresh ignored artifact directory. Guards are
15 minutes, 512 MiB sampled fixture logical storage and 1 GiB free disk. Time/free space are checked
per receipt; recursive logical storage is sampled at cohort boundaries. Guard stops exit 3 with a
`partial` result, never a success. These checks are not filesystem quotas or physical peak bounds.
The allocation supplement requires the completed 16-cohort result and rejects symlinks. It reads
only result JSON and filesystem metadata, without opening receipt bodies or changing stored state.
