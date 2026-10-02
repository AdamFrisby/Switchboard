# Capacity policy proposal: 70 active workers

**Design and measurement only. No default, retention period or live configuration has changed.**
The existing defaults suit a bounded pilot, but not sustained hourly replacement of 70 workers.
Increasing only request rows would move the failure to another limit and can worsen transaction time.

## Reproduce the current default limits

After the normal locked Release build:

```sh
dotnet run --project tests/Switchboard.Specs --configuration Release --no-build -- --sizing
```

This optional mode creates fresh synthetic databases under `artifacts/`, exercises real QueueStore
APIs/SQLite IO with an accelerated clock, and writes `sizing-results.json`. It opens no server or
callback connection and loads no credential/provider. A five-minute guard bounds the run. It is
not a sustained HTTP/client benchmark or production latency guarantee.

The [recorded results](capacity-default-measurement.json), completed in 43.9 seconds, show:

| Scenario | Observed stop | Measured state |
| --- | --- | --- |
|70 hourly workers,15 projects,2 directed approvals and one processed 1 KiB message per worker/hour; manager renewed daily |4,096 requests, partway through hour 30 after 29 full cohorts |10,399,744-byte DB;2,238,149 policy JSON bytes;2,030 processed messages |
| Register/bind/close fresh sessions |10,000 retained bindings; closing did not reclaim them |5,873,664-byte DB, including 30,003 audit rows |
| Repeated owner-issued scopes |256 retained scopes |Further scope rejected with `policy_capacity` |
| One manager subscribes to 15 individual approval scopes |Four subscriptions accepted; fifth refused |`backpressure`; no HTTP verification or external callback attempted |

The hourly cohorts took a median 0.841 seconds and 95th-percentile 1.047 seconds on this development
executor with small synthetic paths. These are sequential local API batches with normal disk writes,
not 70 model processes or a service-level promise. The binding case intentionally separates registration
from binding to isolate that limit; atomic `worker-prepare` is covered by the normal regression suite.

At two requests per worker/hour, seven days of post-expiry retention plus a one-hour request lifetime
needs roughly 23,660 request rows. With one request/hour, the existing 4,096 cap lasts about 58 hours;
with two, about 29 hours. Ten thousand bindings last about 143 full 70-worker cohorts, about six days.
The already measured callback limit also prevents one manager from watching 15 scopes, regardless of
remaining queue space. Wider workspace/harness separation can require more than one scope per project.

The follow-on [isolated prototype](capacity-prototype.md) tests these proposals without changing
the product. It has already invalidated the 256 MiB audit-admission candidate for the combined
maximum-fan-out 30-day projection; no fleet preset is ready to enable.

## Recommended first implementation (now implemented as explicit opt-in)

The [operational capacity mechanism](operational-capacity.md) implements this initial configuration
boundary. The larger fleet values and combined workload projections below remain experimental;
none are selected automatically.

Add an **explicit owner-only operational-capacity configuration** to the existing SQLite store.
Keep authorization policy, current defaults and seven-day request retention unchanged. No model tool
may configure capacities, and selecting a capacity profile creates no session, route or delegation.

- Persist a schema/version, operational revision, exact values and audit record; expose inspect/preview
  and compare-and-swap apply commands. Use a separate operational revision so a capacity edit does not
  invalidate unrelated pending authorization requests
- Load/enforce the same settings inside the admission transaction for server, operator CLI, runner
  and direct store APIs. Environment-only server settings would conflict with today's operator defaults
- Reject a decrease below retained usage atomically. Stop only new allocations at capacity; exact
  receipt reconciliation, successful ACK replay and restrictive cleanup must remain usable
- Report actual usage, byte estimates, remaining headroom and the exact limiting dimension to the
  protected operator. Do not disclose foreign registry detail through ordinary model tools
- Preserve stable fingerprints, original deadlines and at-least-once semantics. Capacity changes do
  not reopen expired/revoked work, reset attempts, replay wakes or extend an approval

## Candidate fleet values to test, not an enabled preset

Start with a stated **30-day evaluation envelope**: 70 concurrent workers, hourly worker replacement,
at most two connection requests per replacement, at most four broker messages per worker/hour on
average, and at most 70 newly issued manager scopes/hour. Measure actual profile/path/fan-out sizes.
The message rate is a sizing assumption, not a newly enforced per-worker rate limit.

This envelope requires verified maintenance, not just larger policy tables: 70×4×24×30 accepts 201,600
messages over 30 days, so 100,000 retained rows fail after about 14.9 days without compaction. With a
maximum 24-hour message lifetime plus the existing seven-day horizon, steady-state retention is at
most 53,760 messages **only when every selected conversation's participants are irreversibly retired**.
An hourly maintenance pass adds up to 280 arrivals of slack (54,040 total). The candidate fixture must
run explicit eligible expiry/retirement and whole-conversation batches at least hourly, verify that
they keep up, and deliberately pin a participant to demonstrate honest backpressure when they cannot.
Nothing in a preset should imply automatic retirement or authorize deletion of real history.

| Dimension | Current | Candidate for testing |
| --- | --- | --- |
| Retained connection requests |4,096 |32,768 |
| Retained session/profile bindings |10,000 |65,536 |
| Retained manager scopes |256 |16,384 |
| Total policy JSON |16 MiB |64 MiB, independently enforced |
| Active / retained callbacks per exact session |4 /64 |128 /256, only with bounded matched-notification fan-out |
| Retained approval notifications |65,536 |262,144; eight wakes × 140 requests/hour × 169 retained hours = 189,280 rows before slack |
| Runner request directories / reconciliation |4,096 /4,200-row scan assumption |65,536 / bounded key lookup or durable pagination, with receipt bytes/inodes budgeted |
| Retained messages |100,000 |Keep 100,000 for this lower-rate envelope |
| Active messages, inbox, body, hops, per-session rates |Existing limits |Unchanged |

Those row values are **not sufficient by themselves to make disk bounded**. The implementation must
also account for all sessions (including unbound/tombstone rows), audit, subscriptions, message/outbox
bodies, indexes and runner files. Proposed admission ceilings to measure are 131,072 total sessions,
1 GiB retained message body bytes, 512 MiB outbox/subscription content and 256 MiB audit admission bytes.
The earlier 256 MiB body candidate holds only 16,384 maximum-size 16 KiB bodies, about 58.5 hours at
280 messages/hour. It cannot support the full-payload retention envelope. These revised candidates
still need measured index/metadata/WAL overhead and separate inbox notification accounting.
These logical budgets intentionally reject unusually large inputs earlier than row limits. Audit
needs a separately computed emergency reserve for ACK/close/revoke of already admitted work; a full
audit quota must never strand a security revocation. Repeated no-op revoke, unsubscribe, route-deny
and prune currently append audit rows, so a finite reserve alone is insufficient: make restrictive
no-ops idempotent or establish another bounded audit representation before enforcing a hard audit cap.
Do not silently omit audit to keep admitting work.

Use a dedicated, operator-approved storage budget with free-space reserve before declaring a preset
disk-safe. For planning, test with 8 GiB available and a 2 GiB admission reserve, including one checked
backup and runner files. This is an unvalidated test target, not a measured upper bound: SQLite free
pages/WAL, filesystem allocation/inodes, logs and retained backup copies differ from logical JSON bytes.
The benchmark above has no external callbacks and small bodies; it does not validate these wider values.

The 128-callback candidate addresses up to 70 separately bound sender profiles plus an inbox callback.
Before enabling it, cap **matched approval notifications per request** (proposed eight) and fail the
whole new admission when fan-out exceeds it; never silently drop a promised wake. Apply the same
bound to subscription seeding and refresh, or later subscribers can bypass the request-time check.
Bound inbox-event fan-out separately (candidate four); raising the shared per-session subscription
limit must not permit 128 notifications for each message. Test overlapping scopes, refresh and multiple managers. A future aggregated manager subscription could reduce fan-out,
but it would change the Events contract and is not required for this first configuration slice.

## Coupled work that must accompany higher capacities

Current request listing/approval seeding scans retained requests and repeatedly resolves scope/profile
state. Add coarse indexed scope/profile/state selection and bounded pagination before multiplying
those tables. Keep final current-authority checks and same-principal exclusions. Runner reconciliation
must stop assuming 4,200 total requests; do not replace it with an unbounded scan. Maintenance's 100,000
unprocessed-work guard, message/event batch sizes, subscription retention and 16 MiB policy accounting
also need explicit consistency checks. Higher configured message capacity is a separate tested change.

Runner receipt layout is part of the envelope: one receipt per worker/hour uses 50,400 directories
in 30 days; two receipts per worker/hour uses 100,800. A 65,536-directory cap holds the former but
only about 19.5 days of the latter in one root. Fifteen immutable project configurations normally
use distinct roots, but skew must be measured; no receipt may be deleted to make an unknown prior
launch retryable. The prototype must report runner file bytes and inodes separately from SQLite.

Global authorization-revision changes can conservatively stale unrelated pending requests today.
Frequent manager renewal must be scheduled/reconciled explicitly in the workload test; a capacity
increase does not fix that coordination behavior or renew saved preparation intents.

## Retention choices and guarantees

The first candidate keeps the existing seven-day detail horizon and explicit preview/apply maintenance.
Never prune live/recoverable work to free capacity. Whole-conversation removal still requires every
participant irreversibly closed/revoked and original expiry plus the chosen horizon. Session/token
tombstones remain so old credentials cannot reappear after clock rollback or registration replay.
One-shot runner admissions with unknown outcomes remain non-retryable.

A later optional shorter detail horizon could reduce disk and review history. For example, one day
after a one-hour request expiry needs about 3,500 rows at 140 requests/hour, but it does not solve binding,
callback or audit limits. That change needs explicit operator policy, visible cutoff preview, migration
and compact request/decision/provenance tombstones before any new stronger replay guarantee. It must
not silently weaken the current retention promise or let an old request ID become a new grant.

For indefinite operation, separately design compact terminal binding/runner metadata after no message,
route, scope or callback can depend on it. Retain identity/credential and launch-admission fences or
prove current irreversible session retirement before removal. These are future archival semantics,
not automatic deletion bundled with a row-limit increase.

## Startup, migration and acceptance criteria

Existing stores retain default settings on upgrade. Missing/unsupported/malformed capacity records
fail clearly; they never fall back to larger values. All database writers must upgrade together;
mixed older binaries remain unsupported. Backups carry the operational settings and recovery exposes
them for operator inspection while historical authority remains quarantined. A lower target capacity
blocks new admission without deleting recovered history.

Before labeling the candidate usable, run the exact hourly scenario beyond eight simulated retention
days with no loss of dedupe, ACK or admission provenance, plus a 30-day disk/receipt projection. Test
70 concurrent HTTP clients at growing retained sizes, long paths, max-size bodies, skewed projects,
manager replacement, callback fan-out, explicit retention batches, live limit changes and restart.
Measure transaction latency, SQLite/WAL bytes, audit/receipt growth and backpressure. Include disk-full,
quota-reserve and corrupt-counter failures. Only then select tested values; no preset is implemented
or automatically applied by this document.
