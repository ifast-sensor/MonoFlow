#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd "$(dirname "$0")/../.." && pwd)"
fixture="$(mktemp -d)"
trap 'rm -rf "$fixture"' EXIT
mkdir -p "$fixture/deploy" "$fixture/.runtime/dotnet"
printf 'exit 99\n' > "$fixture/.runtime/dev.env"
cp "$project_root/deploy/run-local.sh" "$fixture/deploy/run-local.sh"
cat > "$fixture/.runtime/dotnet/dotnet" <<'STUB'
#!/usr/bin/env bash
set -eu
printf '%s\n' "$*" >> "$MONOFLOW_STARTUP_TEST_LOG"
[[ "$DOTNET_ENVIRONMENT" == Development && "$ASPNETCORE_ENVIRONMENT" == Development ]]
if [[ "${MONOFLOW_STARTUP_TEST_FAIL:-0}" == 1 ]]; then exit 42; fi
STUB
chmod +x "$fixture/.runtime/dotnet/dotnet"
export MONOFLOW_STARTUP_TEST_LOG="$fixture/calls"
bash "$fixture/deploy/run-local.sh"
[[ "$(wc -l < "$fixture/calls" | tr -d ' ')" == 1 ]]
[[ "$(cat "$fixture/calls")" == 'run --project src/MonoFlow.Web --no-launch-profile' ]]
: > "$fixture/calls"
export MONOFLOW_STARTUP_TEST_FAIL=1
if bash "$fixture/deploy/run-local.sh"; then echo 'Startup should propagate the application failure' >&2; exit 1; else [[ $? == 42 ]]; fi
[[ "$(wc -l < "$fixture/calls" | tr -d ' ')" == 1 ]]
echo 'Passed: use Development configuration; ignore legacy dev.env; start the application once; propagate startup failures; port comes from appsettings.'
