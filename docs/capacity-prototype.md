# Experimental fleet sizing

This is a source-export experiment, not a production capacity preset. Normal broker, operator,
runner, package and database defaults remain unchanged. The export adds experimental accounting
and extra schema objects that are intentionally unsupported by normal backup/recovery validation.
Never point it at an existing operator database or use its binaries for live work.

## Reproduce

Build the normal repository first using the pinned SDK and locked package graph. From its root:

```sh
python 3 scripts/prepare-capacity-prototype.py --output-name capacity-prototype-measurement
cd artifacts/capacity-prototype-measurement
dotnet restore tests/Switchboard.CapacityPrototype --locked-mode --disable-parallel -m:1
dotnet build tests/Switchboard.CapacityPrototype -c Release --no-restore -m:1
dotnet run --project tests/Switchboard.CapacityPrototype -c Release --no-build -- --hours 216
```

The script exports the exact baseline 25918ea into a new ignored directory and refuses overwrite.
It records the source-input hashes and never patches the normal product sources. Use the shared
compiler lock when working in the shared development environment. No listener, callback HTTP,
model, real credential or external provider is used. Fake time accelerates only expiry; SQLite IO,
transactions, public QueueStore operations and receipt reconciliation execute normally.

A run stops before another cohort after 12 minutes or below 2 GiB free. Each experimental broker
connection sets a 2 GiB SQLite page ceiling. These controls bound this experiment; they do not provide
a general filesystem quota or guarantee sufficient WAL, backup, filesystem metadata or audit reserve.
The export requires 8 GiB free initially. Every run retains its evidence under ignored artifacts.

The fixture supports a process-bound continuation without resetting its database, counters or clock:

```sh
dotnet run --project tests/Switchboard.CapacityPrototype -c Release --no-build -- \
  --hours 216 --resume /absolute/path/to/prior/continuation.json
```

The saved descriptor pins the completed hour and exact database SHA 256. A changed database rejects.
A quota/storage failure can stop midway through a cohort, so it produces evidence without a resume
descriptor. Only successful or between-cohort runtime/free-space stops produce one. This is test-fixture
continuation only, not a new broker recovery/admission API. No model launch occurs.

The separate runner regression retains the existing 36 receipt checks, four native-wrapper checks
and adds two exact-lookup cases beyond 4,200 earlier requests:

```sh
dotnet restore tests/Switchboard.Standalone.Specs --locked-mode --disable-parallel -m:1
dotnet build tests/Switchboard.Standalone.Specs -c Release --no-restore -m:1
dotnet run --project tests/Switchboard.Standalone.Specs -c Release --no-build -- --prototype-runner
```

## What is measured

Transactional counters track policy JSON, source bodies, callback/outbox content, audit bytes,
sessions, bindings, scopes, requests, messages, subscriptions and outbox rows. SQLite triggers roll
back the entire enclosing broker operation at a quota, including any partly inserted source or wake.
Startup recomputes the counters and rejects a mismatch. Tiny explicit fixture ceilings exercise
boundaries without allocating gigabytes solely to hit a limit.

Approval fan-out is eight retained notifications/request, including later subscription seeding and
refresh. Inbox fan-out stays four. Raising the shared callback count must not turn every source
message into 128 notifications. Exact replay and successful processing ACK remain available at a
full source-body quota; current route, expiry and revocation checks are preserved.

The sustained scenario replaces 70 workers/hour in 15 projects, asks for two directed approvals each,
and sends/ACKs four 1 KiB messages per worker/hour. Managers/scopes renew daily. All workers close
normally; explicit hourly maintenance retains the full seven-day horizon and only compacts eligible
whole conversations. Managed route expiry clamps these messages to one hour despite their requested
24-hour TTL. This run has no callbacks; the separate fan-out tests and sizing projection do not turn
it into a combined worst-case transport benchmark.

The first export stopped at its execution bound after 108 hours:30,240 messages,15,120 approvals,
79,351,808 database bytes. Median completed cohort 6.65 seconds,95th percentile 11.32 seconds. Four
experimental indexes raised progress to 146 hours under the same bound:40,880 messages and 20,440
approvals, with median 4.86 seconds and 95th percentile 8.06 seconds. This is a development executor
comparison, not a service-level promise. The [completed continuation](capacity-nine-day-measurement.json) reached 216 hours with no quota
failure:60,480 accepted messages and 30,240 requests. Explicit hourly maintenance removed 13,440
messages and 6,580 requests, leaving 47,040 messages and 23,660 requests;15,129 identity/credential
tombstones remained. Final SQLite size was 135,516,160 bytes; all counters reconciled after restart.
The indexed run took 724.3 seconds through hour 146 and 728.2 seconds for the remaining 70 hours.
The second segment's median cohort was 10.33 seconds,95th percentile 11.41 seconds. WAL was zero at
final observation; this does not establish its transient peak. These results apply to 1 KiB bodies,
one-hour effective deadlines and no callbacks. The conservative 24-hour/maximum-fan-out projection
remains a different, unexecuted envelope. The completed [first](capacity-prototype-before-indexes.json)
and [indexed](capacity-prototype-indexed.json) measurements retain exact counts and timings.
Use `--without-message-indexes` when preparing a separate comparison export; this removes only the
four performance indexes, leaving transactional accounting and authority checks intact.

## Candidate failures already established

- The initial 256 MiB body quota would fill in 58.5 hours at maximum 16 KiB payloads. The experiment
  uses 1 GiB; the conservative eight-day-plus-hour message population needs 885,391,360 body bytes
- At eight approval callbacks and four inbox callbacks, the stated rate projects 405,440 retained
  outbox rows and 205,200 retained subscriptions over 30 days under the stated maintenance/renewal model
- Measured audit shapes project roughly 326 MB for 30 days even with one successful callback attempt.
  That crosses the 256 MiB admission budget around day 24.7. Eight attempts per event add about 1.43 GB
  more audit. This is a short-identifier projection, not a maximum-field-size upper bound
- Repeated restrictive no-ops consume audit. The boundary fixture demonstrates exhaustion of a finite
  reserve. Restrictive no-op idempotency or another bounded representation remains a production gate;
  increasing the reserve alone cannot resolve it. Audit is never silently omitted
- A sample of 256 completed receipt shapes used 5,242,880 allocated bytes here despite 256,402 bytes of
  JSON. One receipt/worker/hour projects about 1.03 GB and 252,000 inodes over 30 days; two receipts
  doubles them. A 65,536-directory single-root cap supports 39.0 days at one/hour,19.5 days at two/hour
- Combining 32 recipients with maximum-length workspaces produces an intent above the existing 64 KiB
  record ceiling. Individual field maxima are not a promise that their Cartesian product is accepted

Run `python 3 scripts/capacity/measure-runner-storage.py` for filesystem-specific samples. They are
explicitly non-adoptable sample records. `project-storage.py --help` describes the read-only arithmetic
projection from the recorded fleet, receipt and actual synthetic event-audit samples.

With one matched approval callback and one inbox callback, the same arithmetic projects about
142 MB of audit instead ([projection](capacity-single-callback-projection.json)). This is a possible
normal workload to validate next, not proof of the full combined callback run. Delivery retries,
longer identifiers, retained subscriptions and filesystem overhead still count against the ceilings.

## A smaller operator workload

When one delegated scope covers both intended peers, the existing runner can prepare one immutable
request containing both exact recipient IDs. That uses one receipt and one approval decision per
worker launch, instead of two separate receipts; it creates no implicit relationship or wider scope.
The launch gate still requires the approved recipient set to match exactly. Separate managers or
later relationship changes can still require separate requests, so the measurements retain the
more demanding two-request scenario. State the chosen layout instead of assuming every connection
needs another launch receipt.

## Before a production configuration change

Choose a measured payload/fan-out/churn envelope; resolve audit reserve behavior; verify full retention
turnover and pinned-live-participant backpressure; measure combined callbacks and concurrent HTTP;
and account for actual filesystem allocation, backups and receipt inodes. Then implement a versioned
owner-only operational policy with transactional CAS, safe migration, lower-limit rejection and common
broker/CLI/runner enforcement. Do not reuse authorization revisions or silently shorten retention.
