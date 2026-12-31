#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd "$(dirname "$0")/.." && pwd)"
# Local configuration is loaded by ASP.NET Core, including appsettings.Development.json.
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_ENVIRONMENT=Development
if [[ -x "$project_root/.runtime/dotnet/dotnet" ]]; then
  MONOFLOW_DOTNET="$project_root/.runtime/dotnet/dotnet"
fi
cd "$project_root"
# The application applies pending migrations before serving requests.
exec "${MONOFLOW_DOTNET:-dotnet}" run --project src/MonoFlow.Web --no-launch-profile
