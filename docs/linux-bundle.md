# Linux x64 foreground bundle

This framework-dependent bundle provides `bin/switchboard` and `bin/switchboard-standalone`, both
using the installed .NET runtime. It starts no service, opens no public listener, issues no credential
and grants no access when extracted. MCP Events are disabled in the foreground server wrapper.

## Prerequisites and build

The target requires Linux x64, Python 3 and the official .NET 10 **and ASP.NET Core 10** runtimes.
`dotnet --list-runtimes` must list both `Microsoft.NETCore.App 10.x` and `Microsoft.AspNetCore.App 10.x`.
An installed matching SDK supplies these runtimes too. Set `DOTNET` to an existing absolute executable
when it is not on PATH. Runtime installation is an explicit operator step outside this bundle.
The existing native workflow separately requires an approved official Copilot executable and provider
setup; generic operator/MCP diagnostics need neither a client model nor provider.

From a reviewed clean checkout, first complete the pinned locked restore and normal checks. Then:

```sh
python3 scripts/package-linux.py --dotnet /absolute/path/to/dotnet \
  --output /operator-owned/new-switchboard-linux-x64.tar.gz
```

Packaging publishes both Release applications with existing locked assets and no restore, includes
the Linux x64 SQLite native library and all operator documentation, then writes a new archive. It
refuses existing output, symlink output paths, application configuration and mismatched shared
dependencies. The manifest records source commit, source cleanliness and every packaged file's SHA256.
`--allow-dirty-for-tests` is only for development acceptance and marks the artifact dirty; it is not
release provenance. The hashes detect corruption and mismatches, not the trustworthiness of an issuer.

Extract into a new operator-controlled directory, inspect the manifest, and keep the bundle immutable.
Use an existing runtime; do not add appsettings files to the bundle. Each wrapper checks the manifest
before executing. It strips inherited .NET startup hooks/global application configuration; explicitly
named existing credential variables and the native launcher's validated provider variables remain
available only to commands that need them. No secret is written to the bundle or command arguments.

## Initialize and start in the foreground

```sh
BUNDLE=/operator-owned/switchboard-linux-x64
DB=/operator-owned/switchboard/state.db
"$BUNDLE/bin/switchboard" admin "$DB" init
"$BUNDLE/bin/switchboard" serve --database "$DB" --port 5080
```

The server requires an already initialized
absolute database and an unprivileged port (1024–65535), and binds only `http://127.0.0.1:PORT`.
Stop with Ctrl-C, then repeat the same foreground command to restart against the same database.
There is no systemd unit, installer, automatic startup, public hostname, tunnel or TLS setup here.
Any external/Events deployment needs its own approved and validated host configuration.

Use the saved runner directly from this bundle:

```sh
"$BUNDLE/bin/switchboard-standalone" runner --help
"$BUNDLE/bin/switchboard-standalone" runner configure --state /operator-owned/runners/builders \
  --database "$DB" --broker http://127.0.0.1:5080/mcp \
  --copilot /trusted/copilot/actual-executable --profile builders
```

The existing enabled profile must have the exact actual clean workspace and `copilot-native` harness.
Continue with [prepare → explicit manager approval → status → one-shot launch](runner.md).
For the manager, use its separately approved exact session and the existing `copilot --management-tools true`
path or an authenticated scoped MCP host. Configuring a runner never grants a manager scope or route.

## Verify a fresh extracted bundle without a model

The package includes the committed acceptance script and deterministic fake native client. From any
working directory, run:

```sh
python3 "$BUNDLE/scripts/approval_walkthrough.py" --dotnet /absolute/path/to/dotnet \
  --bundle "$BUNDLE" --runner
python3 "$BUNDLE/scripts/check-linux-bundle.py" --dotnet /absolute/path/to/dotnet --bundle "$BUNDLE"
```

It copies the bundle into a disposable fixture, initializes new synthetic state, uses the actual
packaged wrappers, configures and prepares a worker, refuses launch while pending, lets a separately
scoped fake manager approve over real MCP, launches the fake worker, rejects a duplicate invocation,
restarts the broker and reads/ACKs its retained message. Scope revocation and cleanup finish the run.
It deliberately supplies inherited startup-hook/policy values that the wrappers must strip. All
credentials are temporary synthetic values, no provider is called, and no existing server is touched.
This proves packaging/transport/lifecycle, not live model judgment or hosted Events wake.
The guard checks reject changed/incomplete bundle files, injected app configuration, missing storage,
privileged ports and reserved credential-variable names before activation.

## Upgrade and recovery

Keep runtime storage outside the bundle. Stop every database writer and active launcher before
replacing the binaries; extract each release into a new directory instead of overwriting a running
bundle. Preserve the broker database and each runner's immutable state. Do not restart an admitted
model run to recover an uncertain outcome. Use status, broker inspection and an explicit fresh session.

Follow [stopped-version upgrade](upgrade-recovery.md) and [quarantined snapshot recovery](backup-snapshots.md)
as separate procedures. An old database snapshot cannot be used as an authority rollback. Backups,
runner receipts, callback keys and consumer effects have distinct lifetimes; this bundle neither
backs them up nor deletes them. Power-loss publication durability remains an acceptance gate.

The intended first rollout is bounded: 70 active synthetic workers/15 projects were functionally
tested, while high churn and sustained load are unproven. Under legacy defaults, at 70 new requests/hour the 4,096 retained
request cap fills in about 58 hours before its seven-day pruning horizon. Read [capacity limits](1.0-readiness.md)
before selecting a pilot schedule; package installation does not enlarge them.

Optional [operational capacity](operational-capacity.md) is configured by the trusted local operator
with inspect/preview/CAS apply. Upgrade never opts in automatically. The policy preserves retention
and authority and reports logical charges, not physical disk headroom. No fleet preset is enabled.
