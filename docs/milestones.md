# Milestones

## Current 1.0 work: 2026-10-02

The current Release validation passes 624 broker specifications and 243 standalone assertions;
the latest full official-SDK process journey passed 59 assertions plus expected protocol errors.
These are local synthetic results, not hosted CI or a production SLA.

Implemented since the early milestones below:

- Reusable trusted worker profiles and versioned connection requests, with exact-session approval,
  scoped owner-issued manager delegation, same-principal self-expansion denial and audit
- Atomic trusted-profile worker preparation and saved-fingerprint readiness inspection, with
  exact retry reconciliation, no partial registration, current route ownership and one scoped wake
- Optional saved-request native launch admission, rechecked before credential release and capped by
  the original approval deadline; a 16-check fresh operator/manager/worker CLI journey passes
- Saved trusted-runner configuration and immutable preparation/launch receipts. Thirty-six added
  standalone checks cover exact interrupted-preparation reconciliation, profile/credential mismatch,
  pending approval, concurrent/unknown launch refusal and inconsistent receipt rejection. The wrapper
  saves no credential, provider settings or prompt and never grants a route or retries a model
- A Linux x64 framework-dependent foreground bundle with an immutable file manifest, filtered
  startup environment and fixed loopback server wrapper. The extracted development bundle passed
  20 actual CLI/fake-native/MCP runner checks and 12 negative startup/integrity checks; existing-output
  packaging refusal was also verified. No install, daemon, real grant or provider is involved
- Explicit native Copilot manager-tool opt-in, with authenticated remote/local scope comparison;
  generic client catalogs stay messaging-only
- Scoped approval-request MCP Events using the existing signed durable outbox, with transactional
  migration and current authority/recovery checks. Sixteen real loopback HTTPS/MCP checks cover
  signed verification, 503 retry, accepted-before-completion restart and manager read/decision;
  real hosted manager wake remains untested. Operator active-subscription counts now exclude
  revoked or invalidated approval scopes while retaining independent inbox subscriptions
- Preview-first logical payload scrubbing, plus whole retired-conversation compaction that retains
  identity/token tombstones and metadata needed by any active participant
- Preview-first retirement of abandoned expired identities with no unprocessed direct or delegated
  work. Thirty-two synthetic checks cover preserved manager admission provenance after route changes,
  bounded scans/authority writes, non-mutating previews, rollback, handover races and tombstone reuse.
  This can unblock existing conversation compaction; it does not remove session/audit history or
  replace the retained-message operating limit with indefinite capacity
- Checked backup-only SQLite/WAL snapshots and read-only digest/integrity diagnostics; the current
  broker refuses snapshot startup. Explicit digest-pinned recovery to a fresh path disables all
  historical authority, leases and callbacks, with an empty-registry bootstrap fence and durable
  recovery receipt. Fifty-four synthetic checks cover old-format compatibility, current revocation,
  exact source preservation, competing publishers and mutation-failure rollback
- A 24-check real-process stopped-version upgrade from `62ffa5a` preserves live grants, processing
  leases and dedupe, then proves the old checked snapshot can only recover with historical authority
  quarantined. See [the exact versions, artifact hashes and reproduction](upgrade-recovery.md)

The native nine-tool manager path also passes 14 checks with the official Copilot 1.0.89 Linux x64
binary and actual broker. Seven deterministic loopback provider responses exercise all four
management tools, exact approval/replay/revocation and normal Close preserving another bounded grant.
The npm-loader shim is refused early; use the documented actual native binary. A separate actual-client
saved-runner worker journey passes configuration/preparation/explicit approval, send, Close/restart/read/ACK,
SIGTERM revocation, durable outcomes and duplicate-launch refusal with four scripted local provider requests.
Hosted approval wake remains a separate gate. No live model inference, real grants, deployment or
visibility change is implied.

The current suite also exercises 70 synthetic workers across 15 trusted projects and three harness
labels, plus a separately scoped manager. It makes 372 actual MCP tool calls, with eight concurrent
worker requests: review/approve all intended one-way relationships, reject same-harness cross-project
access, send/read/ACK without source mixing, restart with dedupe preserved, then revoke one project's
scope without affecting another. This fixture completed in 2.6 seconds on the development machine.
It is functional scale acceptance using synthetic identities, not 70 running model processes, a
sustained-throughput benchmark or a production service-level guarantee. All inputs are committed in
`tests/Switchboard.Specs/FleetAcceptanceCases.cs` and run with the normal broker suite.

The CLI-first trusted preparation/approval/launch workflow is now reproducible with synthetic
clients. Remaining 1.0 gates include hosted Events acceptance, production callback DNS/address-selection and deployment TLS tests, failure/upgrade/recovery
operations, and operating limits demonstrated at the intended team workload. Active long-lived
sessions can still pin old conversations; session/audit archival is separate. A normal snapshot
restore must not re-enable credentials or routes revoked since the backup.

## Durable messaging foundation

Exact authenticated session routing, SQLite inbox/outbox, durable send/read/ack/status tools, explicit handover/revocation, bounded retries/rates/storage, and optional MCP Events are implemented. The published initial foundation passed 109 executable specifications plus six abrupt-process recovery checks, including a real 60-second lease expiry.

Independent review found and closed two recovery defects: exhausted handovers could leave unreadable pending messages, and stale 410 responses could deactivate refreshed subscriptions. Regression coverage includes legacy-schema migration and event-lease recovery.

## Operator and standalone client slice

The earlier operator/lifecycle Release milestone passed **249 core specifications and 149 standalone assertions**, with zero warnings/errors. The operator CLI supports database initialization, exact-session registration, route management, normal closure, security revocation, successor handover, queue diagnostics and explicit dead-letter recovery. No hand-edited policy JSON is required. Registry bootstrap is atomic and one-time; a restart preserves current grants and denials.

Recovery preserves message IDs, dedupe, expiry and cumulative attempts. Operators can inspect retained messages by exact ID or page beyond the latest 100 entries. A read-only MCP tool exposes the caller's trusted binding and permitted recipients. The official C# MCP SDK 2.2.0 client passes a real authenticated discovery/session-info round-trip.

The experimental Codex component passes fake-host and actual loopback MCP tests for exact thread/generation isolation, required host workspace evidence, callback replay refusal, startup failure and retryable revocation. It does not launch Codex or supply a native CLI integration. Read-only installed-version/schema checks matched `codex-cli 0.159.0-alpha.7`; no Codex runtime or model turn was run. See [standalone scope](standalone.md).

An independent Tally adapter has passed 90 actual wire/recovery checks against frozen Switchboard `58d3adf` plus the legacy `8fabbb4` compatibility fixture. Commercial processing, business policy and its durable ledger remain in that adapter, not in the generic queue.

The [full process journey](end-to-end.md) now passes 55 assertions plus 18 expected MCP errors in 68 seconds, twice including the literal one-command wrapper. It verifies receiver commit-before-ack recovery with no duplicate effect and real lease timing; cancellation cleanup was also exercised.

The [actual GitHub Copilot CLI 1.0.89 proof](copilot.md) passes 14 checks with a deterministic loopback provider: two same-process ACP sessions have separate broker identities/routes and perform send/read/ack/status/dedupe/reply/revocation. Twenty fake-provider requests, zero external model requests or provider credentials. This is an ACP integration proof, not a native terminal or resume/fork lifecycle guarantee.

Hosted CI has not run; a nonexecuting template is included at `docs/ci-template.yml`. The pinned dependency graph has no additional packages in this slice. Repository remains private and MIT licensed. External integration, deployment and real persistent credentials are not configured.

## Absolute producer deadlines

An optional Unix-seconds `expires_at` clamps message lifetime independently of delayed first delivery. New acceptance after that deadline fails; an identical prior acceptance still recovers its original receipt without reopening delivery. Omitted/null values retain pre-upgrade dedupe fingerprints. Thirteen added core/wire checks and a legacy-catalog downgrade regression pass. Adapters must require the advertised field before relying on this guarantee.

## Next bounded validation

1. Review a separately authorized future provider compatibility probe if needed: the two prior OpenRouter attempts remain unverified/HTTP404 and their admissions are retained without automatic replay
2. Broader interactive/fork/resume/reconnect support only when trustworthy lifecycle attribution is established; narrow fresh native prompt mode is now implemented
3. Production DNS/address-selection and rebinding checks beyond the verified isolated HTTPS
   callback workflow and in-memory destination-rule cases
4. Backup/recovery power-loss publication durability, disk-full and process-kill fault injection beyond
   the verified atomic quarantine, failure cleanup and send/lease/ack process-loss cases
5. Session/audit archival and maintenance sizing beyond the implemented payload/retired-conversation controls

## Real-host acceptance gates

A real runner requires an approved session issuer, isolated short-lived credentials and trustworthy runtime attribution. ChatGPT additionally needs a host authentication adapter preserving exact session identity, approved reachable TLS endpoint and supported Events subscription/wake behavior. A successful generic MCP handshake does not prove normal native CLI workflow, fork/reconnect semantics or agent wake-on-event. Keep these outcomes explicit rather than calling the whole MVP complete on synthetic evidence alone.


## Native standalone asynchronous acceptance

The Linux C# launcher uses the real official Copilot CLI 1.0.89 native prompt mode, trusted exact UUID/project/actual-cwd binding, isolated state, five allowlisted MCP tools and anonymous-pipe configuration. Independent safety review found and fixed copied-store false cleanup confirmation and minimally JSON-escaped credential disclosure; regressions cover both.

Normal success now irreversibly closes the session and preserves accepted outgoing messages. Security cancellation/failure still revokes them. The real CLI/launcher/MCP journey sends a synthetic message, exits, restarts the broker, then has the recipient read and ACK it. Four deterministic loopback provider requests, zero external model calls or provider credentials. This verifies actual transport and native client behavior without claiming live-model inference. SIGTERM separately proves conservative revocation. The operator walkthrough includes exact workspace/config restrictions and recovery paths.

Seventy additional core assertions cover old-session-schema migration, close after credential expiry without deadline extension, current route denial, terminal security revocation, retained/fenced inboxes, single-successor handover, restart and concurrent send/close/ack/revoke/handover outcomes. These changes do not add model-facing tools or timed route grants.

The lifecycle review also caught late closure of an already expired active sender restoring outgoing eligibility. The fix records an immutable pre-expiry closure timestamp, rejects late normal Close, keeps expired-predecessor handover inbox-only, and leaves unknown historical closure timestamps fail-closed. Ten regressions cover exact expiry, migration, repeat Close, outgoing route denial and Events eligibility.

## Fresh-operator acceptance

A documented local MCP terminal command now covers info/send/read/ack/status without
writing a client or hand-editing JSON. It accepts only literal-loopback `/mcp`,
reads an existing session credential by environment-variable name, bounds input
files, emits JSON/nonzero errors and does not retry uncertain calls. It provisions
no access and is not a model-shell identity boundary. Twenty-two focused command
assertions bring the standalone suite to 149 checks.

The committed `scripts/operator_walkthrough.py` passes 28 real CLI/transport checks:
fresh init, two exact bindings, intended-direction-only routing, send/dedupe,
normal Close, abrupt restart and offline delivery, non-leasing diagnostics, route
repair, successor recovery/fencing, explicit processing ACK, security revocation
and owned-fixture cleanup. No model/provider or real credentials are required.
The guide also makes registration retries use a frozen absolute expiry and
distinguishes closed-sender delivery routes from authority to send new messages.

The operator slice was rebuilt and rerun from a clean `git archive` of `4ccad39`,
without workspace-only source or prior build outputs. Locked restore and Release
build were clean; 249 core, 149 standalone, 28 operator, 39 guard and the complete
55-assertion SDK journey passed. The actual Copilot launcher journey also passed
from the export using the explicit optional official executable, with four fake
provider requests and no external inference. See the [recorded acceptance](operator-acceptance.md#recorded-acceptance-2026-09-30).
