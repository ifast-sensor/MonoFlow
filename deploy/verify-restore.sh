#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd "$(dirname "$0")/.." && pwd)"
: "${ConnectionStrings__MonoFlow:?Set ConnectionStrings__MonoFlow}"
if [[ -x "$project_root/.runtime/dotnet/dotnet" ]]; then
  MONOFLOW_DOTNET="$project_root/.runtime/dotnet/dotnet"
fi
cd "$project_root"
export Backup__Bundle="${1:?Pass a backup bundle directory containing manifest.json}"
exec "${MONOFLOW_DOTNET:-dotnet}" run --project src/MonoFlow.Web --no-build --no-launch-profile -- --verify-restore
