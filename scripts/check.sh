#!/usr/bin/env bash
# Reproducible local verification. All fixtures are synthetic and loopback-only.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_PROCESSOR_COUNT="${DOTNET_PROCESSOR_COUNT:-2}"
export DOTNET_GCHeapHardLimit="${DOTNET_GCHeapHardLimit:-0x40000000}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
case "${1:-}" in ""|--journey) ;; *) echo 'Usage: bash scripts/check.sh [--journey]' >&2; exit 2 ;; esac
cd "$ROOT"
"$DOTNET" restore Switchboard.slnx --locked-mode --disable-parallel -m:1 -p:BuildInParallel=false
"$DOTNET" build Switchboard.slnx --configuration Release --no-restore --disable-build-servers -m:1 -p:BuildInParallel=false -p:UseSharedCompilation=false
"$DOTNET" run --project tests/Switchboard.Specs --configuration Release --no-build
"$DOTNET" run --project tests/Switchboard.Standalone.Specs --configuration Release --no-build
case "$(uname -sm)" in
  "Linux x86_64") "$DOTNET" run --project tests/Switchboard.Specs --configuration Release --no-build -- --storage-failure-check ;;
  *) echo 'Storage-failure child-process fixture not run: Linux x64 is required.' ;;
esac
case "${1:-}" in
  --journey) "$DOTNET" run --project tests/Switchboard.EndToEnd --configuration Release --no-build -- --dotnet "$(command -v "$DOTNET")" ;;
  "") ;;
esac
