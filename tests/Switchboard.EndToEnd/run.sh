#!/usr/bin/env bash
# Synthetic only. No Codex/app-server, hosted models, real credentials or callbacks.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
DOTNET="$(command -v "$DOTNET")"
export DOTNET_PROCESSOR_COUNT=2 DOTNET_GCHeapHardLimit=0x40000000
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 MSBUILDDISABLENODEREUSE=1
cd "$ROOT"
PROJECT=tests/Switchboard.EndToEnd/Switchboard.EndToEnd.csproj
"$DOTNET" restore "$PROJECT" --locked-mode --disable-parallel --maxcpucount:1 -p:BuildInParallel=false
"$DOTNET" build "$PROJECT" --no-restore --configuration Release --maxcpucount:1 -p:UseSharedCompilation=false -nodeReuse:false
exec "$DOTNET" tests/Switchboard.EndToEnd/bin/Release/net10.0/Switchboard.EndToEnd.dll --dotnet "$DOTNET" "$@"
