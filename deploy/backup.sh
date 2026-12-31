#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd "$(dirname "$0")/.." && pwd)"
export DOTNET_ENVIRONMENT="${DOTNET_ENVIRONMENT:-${ASPNETCORE_ENVIRONMENT:-Development}}"
if [[ -x "$project_root/.runtime/dotnet/dotnet" ]]; then
  MONOFLOW_DOTNET="$project_root/.runtime/dotnet/dotnet"
fi
cd "$project_root"
export Backup__Directory="${1:-$project_root/artifacts/backups}"
exec "${MONOFLOW_DOTNET:-dotnet}" run --project src/MonoFlow.Web --no-build --no-launch-profile -- --backup
