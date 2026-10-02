# Combined capacity sizing: 2026-10-02

The current opt-in capacity implementation passed a bounded combined storage experiment with
70 synthetic workers across 15 projects. This closes the small-payload-only and separate-callback
measurement gaps for the workload below. It does not establish a sustained fleet preset, HTTP
throughput, hosted wake, or a physical disk bound.

The production code is unchanged from `d6d35c9`. The exercised broker DLL is identical to the clean
`e45df9b` foreground bundle. [Recorded results](capacity-combined-measurement.json) include exact
source/DLL hashes, policy values, intermediate and final row counts, logical charges and disk samples.
The test-only Release build passed with zero warnings/errors; all 21 combined checks passed in
257.74 seconds. No model, provider or external callback was contacted.

## Workload and results

Each accelerated hour creates 70 fresh exact workers, approves two directed peer connections per
worker, sends four messages per worker, restarts the store, processes/ACKs all messages, then closes
all workers. A manager owns 15 exact project scopes. Each approval has eight subscribed notifications;
each worker inbox has four. Notifications use the real durable outbox, claim/fence/completion APIs
with synthetic accepted outcomes. No HTTP callback verification or delivery occurs in this experiment.

| Body size | Complete hourly cohorts | Approvals | Processed messages | Settled notification rows | Final SQLite bytes |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 KiB | 2 | 280 | 560 | 4,480 | 6,696,960 |
| 16 KiB | 1 | 140 | 280 | 2,240 | 7,966,720 |

The 1 KiB cohorts took 85.9 and 85.3 seconds; the 16 KiB cohort took 86.4 seconds. These are sequential
trusted API/SQLite batches on a shared development executor with accelerated time. They are not
latency promises or evidence that HTTP rate admission was exercised.

Before the final closure in each scenario, the operator explicitly reduces the audit allowance to
current usage plus already reserved obligations and the configuration record. Fresh registration
then rejects. All 70 closes, manager Close and subsequent security revoke still succeed. Exact send
receipt replay and restart preserve accepted identity; callback receipt never substitutes for the
separate processing ACK.

The capacity policy is selected only inside each new synthetic database. Product defaults and
retention stay unchanged. The experiment retains session/credential tombstones and all accepted
message/outbox history; it does not delete history to produce the result.

## Reproduce and interpret limits

After the documented locked Release build:

```sh
dotnet run --project tests/Switchboard.Specs --configuration Release --no-build -- --combined-sizing
```

The optional mode writes `combined-sizing-results.json` under its fresh ignored `artifacts/specs-*`
directory. It checks a five-minute wall-clock bound, a 512 MiB sampled database-plus-WAL stop threshold,
and at least 1 GiB available disk before continued work. A bound/admission stop writes `partial` and
exits 3; it is not a passing workload. Assertion failures retain a `failed` record. The guard checks
are between finite operations, not a filesystem quota or a power-loss-safe execution limit.

Disk and WAL values are samples after closed operations. WAL was zero at those samples because these
short-lived connections checkpointed; this does not establish zero peak WAL during transactions.
The samples exclude backups, runner directories/inodes, other processes and filesystems' transient
allocation. Final logical data charges were 5,133,227 and 6,911,197 bytes respectively, showing why
logical admission limits must not be described as exact physical storage.

A 30-day envelope still needs representative long-retention/compaction measurements with the current
implementation, pinned participants, burst/backlog handling and separately measured runner roots,
backup/WAL peaks and callback retries. At the tested average rate, 70 × 4 × 24 × 30 is 201,600 accepted
messages; the 100,000 retained-message ceiling depends on explicit eligible compaction to sustain it.
No recommended fleet values are enabled or advertised by this experiment.
