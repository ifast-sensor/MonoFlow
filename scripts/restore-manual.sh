#!/usr/bin/env bash
# Linux/manual hosting recovery. Standard systemd installations can also use restore-linux.sh --cutover.
set -euo pipefail
umask 077
usage() {
  printf '%s\n' 'Usage: restore-manual.sh APP_DIRECTORY BUNDLE [OUTPUT_DIRECTORY --execute]' \
    'Without --execute: verify backup checksums only; no database connection or writes.' \
    'Execute requires process environment Recovery__AdminConnection and ConnectionStrings__MonoFlow (runtime account).' \
    'Creates a NEW database/file root. Stop, configuration switch, permissions, keys and startup remain manual.'
}
[[ "${1:-}" != --help && "${1:-}" != -h ]] || { usage; exit 0; }
[[ $# = 2 || ( $# = 4 && "$4" = --execute ) ]] || { usage >&2; exit 2; }
app="$(cd "$1" && pwd -P)"
bundle="$(cd "$2" && pwd -P)"
[[ -f "$app/MonoFlow.Web.dll" ]] || { printf 'MonoFlow.Web.dll not found.\n' >&2; exit 1; }
export Recovery__Bundle="$bundle"
dotnet_command="${MONOFLOW_DOTNET:-dotnet}"
if [[ $# = 2 ]]; then
  cd "$app"
  exec "$dotnet_command" "$app/MonoFlow.Web.dll" --check-recovery-bundle
fi
: "${Recovery__AdminConnection:?Set process-only Recovery__AdminConnection}"
: "${ConnectionStrings__MonoFlow:?Set runtime connection ConnectionStrings__MonoFlow}"
command -v pg_restore >/dev/null
[[ "$3" = /* ]] || { printf 'OUTPUT_DIRECTORY must be absolute.\n' >&2; exit 2; }
export Recovery__Directory="$3"
cd "$app"
"$dotnet_command" "$app/MonoFlow.Web.dll" --restore-recovery
printf '%s\n' 'Prepared for manual switch: read restore-result.json; arrange a maintenance window (see scripts/RECOVERY.md); stop ALL application instances; update database name and Storage__Root together; grant runtime file access and preserve matching keys/configuration; start and check /health/ready and attachments before reopening public access.' \
  'Old database/files and application configuration were not replaced. Clear Recovery__AdminConnection from your terminal after recovery.'
