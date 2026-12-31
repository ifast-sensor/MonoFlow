#!/usr/bin/env bash
# Migrate on the deployment host; never source credentials as executable shell code.
set -euo pipefail
umask 077
mode=--check
prefer=""
keep_env=0
for arg in "$@"; do
  case "$arg" in
    --check|--apply) mode="$arg" ;;
    --from-env) prefer=--from-env ;;
    --keep-env) keep_env=1 ;;
    --help|-h)
      printf '%s\n' '用法（从已安装目录运行）：sudo bash scripts/repair-production-json.sh [--check|--apply] [--from-env] [--keep-env]' \
        '默认只检查。--apply 先备份，再迁移连接到 app/appsettings.Production.json（旧布局 current/app，与 appsettings.json 同目录）；不自动重启。' \
        '连接按顺序查找：现有 app/config 生产配置、monoflow.env、运行中的应用进程、安装目录与相对路径下的旧程序副本、配置迁移/升级/定时备份、恢复现场、Linux 标准部署目录（/etc/monoflow、/var/lib/monoflow、/opt/monoflow）；都没有时按本机 PostgreSQL socket 参数重建并用 monoflow 账号验证。' \
        '--from-env 明确以环境文件中的连接覆盖 JSON 中不同的连接；其他 JSON 设置保留。' \
        '--keep-env 暂时保留环境文件中的连接，便于旧程序升级；部署读取 app 生产配置的新版后再执行一次不带此参数的 --apply 清除。'
      exit 0 ;;
    *) printf '未知参数，请使用 --help。\n' >&2; exit 1 ;;
  esac
done
[[ "$EUID" = 0 && "$(uname -s)" = Linux ]] || { printf '请在 Linux 部署服务器使用 sudo 执行。\n' >&2; exit 1; }
source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"
monoflow_layout "$(dirname "${BASH_SOURCE[0]}")/.."
monoflow_check_owner
[[ -d "$CONFIG" && ! -L "$CONFIG" && -r "$CONFIG/dotnet" && -f "$CONFIG/monoflow.env" && ! -L "$CONFIG/monoflow.env" ]] || { printf '未找到标准部署配置，未修改。\n' >&2; exit 1; }
json="$APP/appsettings.Production.json"
[[ ! -L "$json" && ( ! -e "$json" || -f "$json" ) ]] || { printf 'JSON 必须是普通文件。\n' >&2; exit 1; }
exec 9>"$CONFIG/deploy.lock"
flock -n 9 || { printf '部署、备份或恢复正在运行，请稍后重试。\n' >&2; exit 1; }
[[ ! -e "$RECOVERY/maintenance.json" ]] || { printf '恢复维护尚未结束，未修改配置。\n' >&2; exit 1; }
read -r runtime < "$CONFIG/dotnet"
[[ -x "$runtime" && -f "$APP/MonoFlow.Web.dll" ]] || { printf '应用程序或 dotnet 不可用。\n' >&2; exit 1; }
# Explicit unit overrides would keep winning after the environment file is migrated.
overrides="$(systemctl show monoflow.service --property=Environment --value)"
if [[ "${overrides,,}" = *connectionstrings__monoflow=* ]]; then
  printf '服务单元另有数据库连接覆盖，请先将该设置统一到 monoflow.env。\n' >&2; exit 1
fi
pid="$(systemctl show monoflow.service --property=MainPID --value 2>/dev/null || true)"
[[ "$pid" =~ ^[1-9][0-9]*$ ]] || pid=""
work="$(mktemp -d "$CONFIG/.repair-production-json.XXXXXXXX")"
trap 'rm -rf -- "$work"' EXIT
stage="$work/stage"; mkdir -p -- "$stage"

# Only the connection line is copied; values are never printed or evaluated as shell code.
json_has_connection() {
  local file="$1"
  [[ -f "$file" && ! -L "$file" && -r "$file" ]] || return 1
  tr -d '\r\n' < "$file" 2>/dev/null | grep -Eiq '"MonoFlow"[[:space:]]*:[[:space:]]*"[^"]'
}
env_has_connection() {
  local file="$1"
  [[ -f "$file" && ! -L "$file" && -r "$file" ]] || return 1
  grep -Eiq '^[[:space:]]*ConnectionStrings__MonoFlow=.' "$file"
}
# Append without merging into a final line that had no trailing newline.
append_env_line() {
  local file="$1" line="$2"
  [[ ! -s "$file" || -z "$(tail -c 1 -- "$file")" ]] || printf '\n' >> "$file"
  printf '%s\n' "$line" >> "$file"
}
# Private copy of the current environment plus one recovered connection. Export removes the
# connection again, so the deployed environment keeps only its non-connection settings.
stage_connection_env() {
  local file="$1" target="$2" line="$2/connection.line"
  mkdir -p -- "$target" || return 1
  grep -Ei '^[[:space:]]*ConnectionStrings__MonoFlow=.' "$file" | tail -n 1 > "$line" || return 1
  [[ -s "$line" ]] || return 1
  cp -p -- "$CONFIG/monoflow.env" "$target/monoflow.env" || return 1
  append_env_line "$target/monoflow.env" "$(cat -- "$line")" || return 1
  rm -f -- "$line"
  chmod 600 "$target/monoflow.env"
}

# Relative roots (install root, invocation directory, script parent) mixed with the standard
# Linux absolute layouts, so a copied script or an interrupted migration can still find them.
# Only the target below is ever written; these directories are read-only sources.
path_of() {
  local path
  path="$(readlink -m -- "$1" 2>/dev/null || true)"
  [[ -n "$path" && -d "$path" && ! -L "$path" && "$path" != / && "$path" != /root && "$path" != /home ]] || return 0
  printf '%s\n' "$path"
}
dedupe() { awk '!seen[$0]++'; }
mapfile -t roots < <(
  {
    path_of "$ROOT"
    path_of "$PWD"
    path_of "$PWD/.."
    path_of "$(cd -- "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
    path_of /opt/monoflow
  } | dedupe
)
mapfile -t configs < <(
  {
    path_of "$CONFIG"
    path_of /etc/monoflow
    for root in ${roots[@]+"${roots[@]}"}; do path_of "$root/config"; done
  } | dedupe
)
mapfile -t data_roots < <(
  {
    path_of "$DATA"
    path_of /var/lib/monoflow
    for root in ${roots[@]+"${roots[@]}"}; do path_of "$root/data"; done
  } | dedupe
)
mapfile -t archives < <(
  {
    path_of "$ARCHIVE"
    path_of /var/lib/monoflow/scheduled-backups
    for root in ${roots[@]+"${roots[@]}"}; do path_of "$root/backups/scheduled"; done
  } | dedupe
)
mapfile -t recoveries < <(
  {
    path_of "$RECOVERY"
    path_of /var/lib/monoflow-recovery
    for data in ${data_roots[@]+"${data_roots[@]}"}; do path_of "$data/recovery"; done
  } | dedupe
)

source_json="$APP"
if [[ ! -f "$APP/appsettings.Production.json" && -f "$CONFIG/appsettings.Production.json" ]]; then source_json="$CONFIG"; fi
env_dir=""; origin=""; found=0
claim_json_dir() {
  local directory="$1" label="$2" file="$1/appsettings.Production.json"
  [[ "$found" = 0 && -d "$directory" && ! -L "$directory" ]] || return 0
  json_has_connection "$file" || return 0
  source_json="$directory"; env_dir=""; origin="$label：$file"; found=1
}
claim_json_file() {
  local file="$1" label="$2" directory
  [[ "$found" = 0 ]] || return 0
  json_has_connection "$file" || return 0
  directory="$(mktemp -d "$work/json.XXXXXXXX")" || return 0
  cp -p -- "$file" "$directory/appsettings.Production.json" || return 0
  chmod 600 "$directory/appsettings.Production.json"
  source_json="$directory"; env_dir=""; origin="$label：$file"; found=1
}
claim_env_file() {
  local file="$1" label="$2" current staged
  [[ "$found" = 0 && -f "$file" && ! -L "$file" ]] || return 0
  env_has_connection "$file" || return 0
  current="$(readlink -m -- "$CONFIG/monoflow.env" 2>/dev/null || true)"
  if [[ "$(readlink -m -- "$file" 2>/dev/null || true)" = "$current" ]]; then
    env_dir=""
  else
    staged="$(mktemp -d "$work/env.XXXXXXXX")" || return 0
    stage_connection_env "$file" "$staged" || return 0
    env_dir="$staged"
  fi
  origin="$label：$file"; found=1
}
collect_dirs() {
  local parent="$1" pattern="$2"
  [[ -d "$parent" && ! -L "$parent" ]] || return 0
  find "$parent" -mindepth 1 -maxdepth 1 -type d -name "$pattern" -print 2>/dev/null | LC_ALL=C sort -r
}

# Live copies win; older directories and backups are fallbacks.
claim_json_dir "$APP" "现有生产配置"
claim_json_dir "$CONFIG" "配置目录"
if [[ "$found" = 0 ]] && env_has_connection "$CONFIG/monoflow.env"; then env_dir=""; origin="环境文件：$CONFIG/monoflow.env"; found=1; fi
if [[ "$found" = 0 && -n "$pid" && -r "/proc/$pid/environ" ]]; then
  if tr '\0' '\n' < "/proc/$pid/environ" > "$work/process.env" 2>/dev/null; then
    claim_env_file "$work/process.env" "运行进程（PID $pid）"
  fi
fi
for root in ${roots[@]+"${roots[@]}"}; do
  claim_json_dir "$root/app" "应用目录"
  claim_json_dir "$root/current/app" "旧版应用目录"
  claim_json_dir "$root" "安装根目录"
done
for config in ${configs[@]+"${configs[@]}"}; do claim_json_dir "$config" "配置目录"; done
for root in ${roots[@]+"${roots[@]}"}; do
  if [[ -d "$root/releases" && ! -L "$root/releases" ]]; then
    while IFS= read -r directory; do claim_json_dir "$directory" "旧版发布目录"; done < <(find "$root/releases" -mindepth 2 -maxdepth 2 -type d -name app -print 2>/dev/null | LC_ALL=C sort -r)
  fi
  while IFS= read -r directory; do
    claim_json_dir "$directory" "旧版本程序目录"
    claim_json_dir "$directory/app" "旧版本程序目录"
  done < <(collect_dirs "$root" '.previous-*')
done

before_dirs=(); before_count=0
for config in ${configs[@]+"${configs[@]}"}; do
  while IFS= read -r directory; do before_dirs+=("$directory"); ((before_count+=1)); done < <(collect_dirs "$config" 'before-production-json-*')
done
for directory in ${before_dirs[@]+"${before_dirs[@]}"}; do
  claim_json_dir "$directory" "配置迁移备份"
  claim_env_file "$directory/monoflow.env" "配置迁移备份"
done
backup_count=0
for archive in ${archives[@]+"${archives[@]}"}; do
  while IFS= read -r directory; do
    ((backup_count+=1))
    claim_json_dir "$directory" "升级前配置备份"
    claim_env_file "$directory/monoflow.env" "升级前配置备份"
  done < <(collect_dirs "$archive" 'keys-before-*')
  while IFS= read -r directory; do
    [[ -f "$directory/.complete" && ! -L "$directory/.complete" ]] || continue
    ((backup_count+=1))
    claim_json_dir "$directory" "定时备份"
    claim_env_file "$directory/monoflow.env" "定时备份"
  done < <(collect_dirs "$archive" 'monoflow-*')
done
recovery_count=0
for recovery in ${recoveries[@]+"${recoveries[@]}"}; do
  while IFS= read -r directory; do
    ((recovery_count+=1))
    claim_json_file "$directory/appsettings.Production.json.before" "恢复前配置"
    claim_env_file "$directory/monoflow.env.before" "恢复前配置"
  done < <(collect_dirs "$recovery" '*.work')
done
for config in ${configs[@]+"${configs[@]}"}; do claim_env_file "$config/monoflow.env" "环境文件"; done

# Last resort: rebuild the documented local peer-auth connection and prove the application
# account can log in before it is written anywhere.
if [[ "$found" = 0 ]]; then
  port=""; psql=""; socket="$DATA/pg-run"; user=monoflow; databases=""
  if [[ -r "$CONFIG/ports" ]]; then read -r port _ < "$CONFIG/ports" || true; fi
  port="${port:-5432}"
  if [[ "$port" =~ ^[1-9][0-9]{3,4}$ && -S "$socket/.s.PGSQL.$port" ]]; then
    psql="$ROOT/postgresql-18/bin/psql"
    [[ -x "$psql" ]] || psql="$(command -v psql 2>/dev/null || true)"
  fi
  if [[ -n "$psql" ]]; then
    # Never guess between an original and a restored database: only rebuild when the local
    # cluster holds exactly the documented business database.
    databases="$(runuser -u "$user" -- "$psql" -X -Atq -h "$socket" -p "$port" -d postgres -c "SELECT datname FROM pg_database WHERE datistemplate=false AND datname<>'postgres' ORDER BY datname" 2>/dev/null || true)"
  fi
  if [[ "$databases" = monoflow ]] && runuser -u "$user" -- "$psql" -X -q -h "$socket" -p "$port" -d monoflow -c 'SELECT 1' >/dev/null 2>&1; then
    env_dir="$(mktemp -d "$work/env.XXXXXXXX")"
    cp -p -- "$CONFIG/monoflow.env" "$env_dir/monoflow.env"
    printf -v connection 'ConnectionStrings__MonoFlow="Host=%s;Port=%s;Database=monoflow;Username=%s"' "$socket" "$port" "$user"
    append_env_line "$env_dir/monoflow.env" "$connection"
    chmod 600 "$env_dir/monoflow.env"
    origin="本机 PostgreSQL socket 重建（$socket，端口 $port，Database=monoflow，已用 $user 验证）"
    found=1
  fi
fi

if [[ "$found" = 0 ]]; then
  printf '未找到可用数据库连接，未修改配置。已检查：\n' >&2
  printf '  %s/appsettings.Production.json\n  %s/appsettings.Production.json\n  %s/monoflow.env\n' "$APP" "$CONFIG" "$CONFIG" >&2
  [[ -z "$pid" ]] || printf '  运行进程 /proc/%s/environ\n' "$pid" >&2
  printf '  %s/before-production-json-*（%d 个）\n' "$CONFIG" "$before_count" >&2
  printf '  %s/keys-before-*、monoflow-*（%d 个）\n' "$ARCHIVE" "$backup_count" >&2
  printf '  %s/*.work（%d 个）\n' "$RECOVERY" "$recovery_count" >&2
  printf '  相对路径与 Linux 标准目录：%s\n' "${roots[*]}" >&2
  printf '  本机 PostgreSQL socket %s 重建不可用（需唯一 monoflow 数据库并可用 monoflow 登录）\n' "$DATA/pg-run" >&2
  printf '可从云盘或外部备份恢复 monoflow.env 后重试；未修改配置。\n' >&2
  exit 1
fi
printf '连接来源：%s\n' "$origin"
if [[ "$source_json" != "$APP" && -f "$APP/appsettings.Production.json" ]]; then
  printf '当前 app 生产配置没有连接，将使用上述来源作为完整设置。\n'
fi
if ! output="$(monoflow_export_production_json "$runtime" "$APP" "$stage" "$source_json" "$prefer" "$env_dir" 2>&1)"; then
  printf '%s\n' "$output" >&2
  exit 1
fi
if [[ "$keep_env" = 1 ]]; then
  # Keep the same connection in the environment until the program that reads the JSON is deployed.
  if [[ -n "$env_dir" ]]; then cp -p -- "$env_dir/monoflow.env" "$stage/monoflow.env"; else cp -p -- "$CONFIG/monoflow.env" "$stage/monoflow.env"; fi
  if env_has_connection "$stage/monoflow.env"; then
    if [[ "$mode" = --apply ]]; then
      printf '环境文件暂时保留数据库连接（旧程序仍可启动）；部署读取 app 生产配置的新版后，再次执行不带 --keep-env 的 --apply。\n'
    fi
  else
    printf '注意：连接来自 JSON，环境文件没有可保留的连接；当前程序若还不读取该 JSON，请先部署新版再重启，不要直接重启旧程序。\n' >&2
  fi
fi
monoflow_apply_production_json "$stage" "$APP" "$mode"
