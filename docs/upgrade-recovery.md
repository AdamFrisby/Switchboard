# Stopped-version upgrade acceptance

Upgrade the live database separately from recovering a historical snapshot. A normal upgrade keeps
current identities, grants, processing receipts and dedupe. Historical recovery disables restored
authority because the snapshot cannot know which revocations or external effects happened later.

The committed `scripts/upgrade_walkthrough.py` verifies that distinction with real broker processes,
the operator CLI and authenticated MCP. It uses only temporary synthetic data, strips inherited
application/provider configuration, and fully stops the old broker before starting the current one.
No live installation, service, credential or callback is used.

## Reproduce

Build the current repository in Release. In a separate local directory, export and build a trusted
older commit using the SDK pinned by that commit's `global.json`:

```sh
mkdir /your/isolated-old-source
git archive 62ffa5a2fdcee4463df6e4441fc09d2d82bd05f7 | tar -x -C /your/isolated-old-source
cd /your/isolated-old-source
dotnet restore src/Switchboard/Switchboard.csproj --locked-mode
dotnet build src/Switchboard/Switchboard.csproj -c Release --no-restore
```

Record the older `Switchboard.dll` SHA256 from that controlled build, then run from the current
checkout. The digest pins the artifact used by this run; it is not an origin signature. The complete
artifact directory must be operator-owned and stable while copied. Installed `appsettings*.json`
configuration is refused.

```sh
python3 scripts/upgrade_walkthrough.py --dotnet dotnet \
  --from-broker /your/isolated-old-source/src/Switchboard/bin/Release/net10.0/Switchboard.dll \
  --from-sha256 RECORDED_OLDER_DLL_SHA256
```

The script copies both versions into isolated fixture storage, verifies the old digest again and
requires distinct old/current binaries. It initializes the database with the old executable, creates
trusted profiles and an exact manager approval, sends pending work, obtains a real processing lease,
closes one sender normally and creates an old-version checked snapshot. It then:

1. Stops the old broker and starts the current binary on the same live database
2. Compares exact identities, routes, scopes, message states, provenance, attempts and deadlines
3. Uses the original pre-upgrade receipt to ACK, retries that ACK and send, and verifies stable dedupe
4. Delivers pending work from both active and normally closed senders
5. Revokes the manager scope while preserving an independent owner route
6. Recovers the old snapshot into a fresh quarantined database and starts a server against it
7. Verifies all historical credentials are rejected, pending snapshot work cannot replay, and the
   recovery result is available through its durable receipt
8. Stops owned processes and removes fixture data

## Recorded result: 2026-10-02

All **24 checks passed** upgrading `62ffa5a` to runtime source `60be520`, using SDK `10.0.401`.
Both broker builds were warning-free. The actual artifacts used were:

- Older broker DLL SHA256: `da94f33ae50ec1dce575df5a129b4e0e9c2837e54e8ea5947fbb1f84c5011266`
- Current broker DLL SHA256: `337708e523a50e45564dbb13e87616e95ac06df8c76d3aa04c065a248e6bf822`

The same 24 checks passed again after the expired-session retirement/index additions, with current
broker DLL SHA256 `33dd5ce0db04e6d235c7b16d20ceb06e6129f71d9962fea7db260830dc925cc8`.
The older artifact and its digest were unchanged.

This tests the named upgrade and backup-format compatibility, not arbitrary version combinations,
online mixed-version writes, binary downgrade, power loss, disk exhaustion or automatic rollback.
The original lease is deliberately not edited or renewed; the assertion must complete within its
real lifetime. Runtime/binary hashes can differ across build paths or SDKs, so record your own
controlled artifact digest for another run.

For a real maintenance window, stop every process that writes the broker database, including local
launchers/operator jobs, before switching versions. Preserve a checked backup and its digest under
the existing access policy. Do not start an older binary against a migrated database or serve a
backup as a live broker. Follow [quarantined recovery](backup-snapshots.md#explicit-quarantined-recovery)
when recovery is needed, reconcile application-side effects and obtain fresh session authority.
