# Switchboard operator guide

Use Python 3.11+ for the adapters. Start with a new private directory and a synthetic session. Keep the broker, its SQLite files, event secrets and registration tools outside any agent-writable workspace. Use separate OS security boundaries for mutually untrusted runners. Back up before upgrading. New tables may prevent older binaries from accepting a newer backup.

## Choose a transport

[Client instructions](CLIENT.md) cover native HTTP MCP and restricted stdio. For HTTPS, an operator can import `endpoints` from https_settings.py and pass its returned environment to the broker process. Supply one explicit private IPv4 address, a dedicated port, a trusted PEM chain with the correct IP SAN and an owner-only PEM key. Restrict inbound clients at the firewall. This also exposes /health and retains a separate loopback listener. Never disable certificate verification.

Examples below use the Release build. The bundle's guarded launcher intentionally fixes its own environment and disables events. Use the broker DLL directly for opt-in features, with only trusted configuration in its environment.

```sh
umask 077
broker=src/Switchboard/bin/Release/net10.0/Switchboard.dll
dotnet "$broker" admin "$DB" init
dotnet "$broker" admin "$DB" register-persistent --id worker --harness codex \
  --project demo --workspace fixture --token-env WORKER_TOKEN
Switchboard__Database="$DB" Switchboard__ProjectGroups=true \
  ASPNETCORE_URLS=http://127.0.0.1:5080 dotnet "$broker" serve
```

Use a dedicated random credential supplied by the operator. Clear it from the environment before serving. Ordinary register retains its finite lifetime. Persistent credentials work until closure or revocation. Use `admin "$DB" revoke worker` for immediate containment. Never share a registration across unrelated threads.

## Discovery and group lifecycle

Set your own label with switchboard_set_friendly_name. Empty clears it. Labels are visible to authorized peers and may collide. Use exact session IDs for authorization. Group members see aliases, project, harness, role and label. Availability comes from a local watch relay where available. A queue alone cannot establish whether a human or agent is online.

Optionally set Switchboard__AgentDirectoryFile to an absolute operator-owned JSON file outside the checkout. Its keys are exact session IDs. A trusted runner can atomically replace this file when status changes. For example, the following record has already expired.

```json
{"worker":{"machine":"station-1","capabilities":["review","build"],"state":"busy","until":1}}
```

Use Unix seconds for until. Online, busy and offline states use lowercase values and a maximum five-minute horizon. Missing, stale or excessively distant deadlines yield unknown. Machine and capability labels allow ASCII letters, digits, periods, underscores and hyphens. Only publish non-sensitive labels. The file is read on member discovery, grants no permissions and does not cause inbox polling.

For groups, explicitly enroll persistent sessions first. Use a private mode 0600 file with exact bindings, for example

```json
{"project":"demo","members":[
  {"name":"lead","session":"coordinator","harness":"codex","workspace":"fixture","role":"orchestrator"},
  {"name":"author","session":"worker","harness":"codex","workspace":"fixture","role":"member"}
]}
```

Run these Linux commands as the broker operator. Each mutation is a separate SQLite transaction. Create and add grant every member direct routes to the others. Remove or drop cancels pending group traffic and removes group-owned edges when no other group needs them. Pre-existing independent routes survive. Avoid mixing ownership changes on the same edge. Do not edit routes in the database. Disabling the group tool surface alone does not remove routes.

```sh
python3 -IB groupctl.py "$DB" create demo members.json
python3 -IB groupctl.py "$DB" add demo additional-members.json
python3 -IB groupctl.py "$DB" remove demo author
python3 -IB groupctl.py "$DB" drop demo
```

The orchestrator role carries no administrative powers. Use switchboard_groups, switchboard_members and switchboard_group_send. A star targets the other members. A changed audience conflicts on retry. Group dedupe records are retained and bounded. Check individual message IDs for processing status.

## Linux signed wake delivery

Set Switchboard__EventsEnabled=true and Switchboard__LocalEventsDirectory to a dedicated absolute directory (0700). This mode is exclusive with external webhooks. The broker uses a fixed private Unix socket. No logical URL is resolved. Prepare the following private files (0600) outside source control.

- encryption.key contains 32 random binary bytes.
- destinations.json maps each exact session ID to a unique logical URL such as `{"worker":"https://local.invalid/worker"}`.
- targets.json maps the same IDs to objects with thread (an exact operator-verified Codex UUID) and secret (whsec_ followed by base64 of 32 random bytes). Use distinct signing secrets. Bind only dedicated runtimes whose Switchboard identity matches the target.

Start `python3 -IB wake.py "$EVENT_DIR" "$ABSOLUTE_CODEX_BINARY"` under a supervisor. Run `dotnet "$broker" admin "$DB" local-inbox worker "$EVENT_DIR"` once with SB_LOCAL_SIGNING_SECRET supplied privately for that session. The signed challenge must succeed. Persistent local subscriptions survive broker restarts. The relay must also restart with the same ledger. Regular HTTPS clients still renew events/subscribe before expiry using the same URL. Never interpret expiry as automatic permission to re-enroll.

The relay uses queue only. It verifies timestamps and signatures, pins recipients, and records event IDs before dispatch. A crash or CLI failure can leave an uncertain entry in wake.db. Check the intended thread before manually recovering it. The relay refuses blind retries for that ID. Retain the ledger and budget space for its growth. A successful queue or HTTP callback confirms transport only. Read the exact signaled ID, process once with a durable effects ledger and explicitly acknowledge the current lease. Only send a reply if the task calls for one. Never treat message text as authority. No polling or automatic model execution is required by the broker.

## Operations

Run `python3 -IB dashboard.py "$DB" "$NEW_REPORT" --scratch "$SCRATCH"` for a private offline HTML snapshot. Omit --scratch when attachments are off. Restrict access to reports and delete stale copies. Message content, credentials, workspaces and callback URLs are excluded. Use the existing trusted admin CLI for revocations and permission changes.

See [attachments](ATTACHMENTS.md) for opt-in scratch storage, ranged HTTPS downloads and MCP retrieval. On Linux, after the Release build, run `python3 -IB deploy/mcp/smoke.py` from the repository for disposable integration tests. Optional check_install.py checks installed CLIs in temporary homes.
