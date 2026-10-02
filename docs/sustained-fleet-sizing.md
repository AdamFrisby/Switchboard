# Bounded sustained fleet storage: 2026-10-02

The optional accelerated-time fixture passed **119 checks across 16 simulated days** in 1,355.45
seconds against production source `00ad0a8`. [Exact observations and source/DLL hashes](capacity-sustained-measurement.json)
are retained. All operations used actual SQLite and current trusted broker APIs. Callback outcomes
were synthetic receipts; no callback HTTP endpoint, hosted agent or model/provider was contacted.
The opt-in candidate exists only in the new synthetic database. No deployed/default limits changed.

## Measured operating envelope

- 70 fresh worker sessions daily, distributed across 15 projects, closed after their work
- One new exact manager session per day, with 15 separately bounded scopes and 24-hour expiry
- Two directed peer approvals per worker; eight notification subscriptions per approval scope
- Four messages per worker per day: three 1 KiB ASCII bodies and one 16 KiB ASCII body
- Four inbox notification subscriptions per worker, each completed through the real durable outbox
- One-hour worker/message/approval deadlines, durable processing ACKs, and store reopen each day
- Explicit daily seven-day post-expiry maintenance; no tombstone deletion or automatic cleanup

Totals were **1,120 workers plus 16 managers, 2,240 approvals, 4,480 processed messages and 35,840
settled notifications**. Every day checked exact send replay, callback-versus-processing receipts,
restart accounting, nonmutating preview and expected retained history. The separate
[actual saved-runner measurement](runner-growth-sizing.md) completed 1,120 one-recipient launch
receipts across 15 roots; its real-clock count model is distinct from this accelerated broker run.

The first fixture version attempted a 17-day manager scope and was correctly rejected before any
worker/request/message workload. The [preserved failure](evidence/capacity-policy/sustained-initial-lifetime-rejection.log)
records that mistake. The corrected fixture provisions finite daily identities instead of changing
the production scope ceiling.

## Stable work versus growing history

| Sample after daily maintenance | Messages | Approval requests | Outbox rows | Session tombstones | SQLite bytes |
| --- | ---: | ---: | ---: | ---: | ---: |
| Day 1 | 280 | 140 | 2,240 | 71 | 4,784,128 |
| Day 7 | 1,960 | 980 | 15,680 | 497 | 30,502,912 |
| Day 8 | 1,960 | 980 | 15,680 | 568 | 34,762,752 |
| Day 12 | 1,960 | 980 | 15,680 | 852 | 37,650,432 |
| Day 16 | 1,960 | 980 | 15,680 | 1,136 | 40,284,160 |

Daily eligible cleanup repeatedly maintains seven retained message/request cohorts. Scope detail
stabilizes at 120 rows because its original expiry is later. Direct and managed routes return to
zero after finite work expires. Capacity counters matched actual rows in all 16 daily samples.
Before each cleanup, one additional arriving cohort is retained; the table is the post-cleanup
window, not its instantaneous peak.

History does **not** stabilize: day 16 retains 1,136 sessions, 1,120 session/profile bindings,
6,400 callback identities and 59,361 audit rows. SQLite grows by another 5,521,408 bytes between
days 8 and 16 despite stable work counts. This eight-day observed increment is not an indefinite
linear-growth or filesystem reservation guarantee.

After an additional eight idle simulated days, finite existing maintenance removes all remaining
messages, outbox rows, request detail and unused scope detail. It leaves all session/binding/callback
identity history and 59,364 audit rows. SQLite still occupies 40,284,160 bytes, with 7,252 free pages
available for reuse. There is no physical-erasure or immediate file-shrink claim. Reopening and
rolling the clock back cannot revive an old exact registration, credential or send/dedupe authority.

## Maintenance assumption and limits

The measured cadence uses these existing trusted operator operations on the synthetic database:

```text
switchboard admin DATABASE policy-prune
switchboard admin DATABASE retired-conversations --retain-days 7 --limit 1000
switchboard admin DATABASE retired-conversations --retain-days 7 --limit 1000 --apply
```

The fixture closes all participating workers deliberately. Merely expired credentials do not make
a conversation eligible. Active successors, unclosed participants, larger conversations or delayed
processing can pin work longer; skipping maintenance changes the bound. This run does not install
maintenance or authorize deleting any real deployment's records. Review the normal
[retention contract](retention.md) before an operator applies it.

This establishes a bounded **16-day daily-churn, four-messages-per-worker-per-day storage scenario**.
It does not establish four messages per hour, hourly session churn, 30-day retention, burst admission,
callback HTTP throughput, long-lived conversations, unknown launches, or indefinite operation.
The unchanged 4,096 receipts per runner root and growing broker identity/audit/subscription limits
still require headroom. A fleet preset is not enabled or recommended from this one scenario.

For comparison, 70 workers × 4 messages/hour × 24 × 30 is 201,600 accepted messages. Those are
arithmetic arrivals, not this measured workload. Eligible compaction, callback fan-out, retained
identity history and runner roots must all fit before claiming that envelope. The separate runner
measurement found 1,332,486 logical bytes but 23,244,800 Linux allocated bytes and 5,660 inodes for
its 1,120 receipts. Database/WAL, receipt files, logs, backups and filesystem headroom need separate
operational accounting.

## Reproduce and resource guards

After the documented locked Release build:

```sh
dotnet run --project tests/Switchboard.Specs --configuration Release --no-build -- --sustained-sizing
```

The fresh ignored `artifacts/specs-*` directory retains daily observations and terminal status.
The run has a 40-minute wall-clock guard, a sampled 512 MiB database-plus-WAL stop and a 1 GiB
free-disk reserve, checked between finite operations. A guard or capacity stop writes `partial`
and exits 3; assertion failure records `failed`. The successful run hit neither stop condition.
These are monitoring checks, not filesystem quotas or peak-in-transaction limits.

Sampled peak database bytes were 40,284,160; sampled WAL bytes were zero at the closed-operation
checkpoints. That does not prove zero peak WAL during writes. Shared-executor elapsed times are not
latency promises. Target-host filesystem failure, public DNS/TLS, actual manager wake and trustworthy
host-session attribution remain separate acceptance gates.
