#!/usr/bin/env bash
# One layout shared by deploy, management, backup, restore and configuration repair.
# Never source monoflow.env.
monoflow_layout() {
  ROOT="$(cd -- "$1" && pwd -P)" || return 1
  [[ "$ROOT" =~ ^/[A-Za-z0-9_./-]+$ && "$ROOT" != / && "$ROOT" != /var && "$ROOT" != /var/www && "$ROOT" != /opt && "$ROOT" != /srv && "$ROOT" != /home && "$ROOT" != /tmp ]] || {
    printf '安装目录必须是独立子目录，且不能含空格、中文或 shell/systemd 特殊字符。\n' >&2; return 1;
  }
  [[ "$ROOT" != /root && "$ROOT" != /root/* && "$ROOT" != /home/* && ${#ROOT} -le 70 ]] || {
    printf '安装目录不能位于 /root 或 /home，且长度不能超过 70 字符（服务权限与 PostgreSQL socket 限制）。\n' >&2; return 1;
  }
  case "$ROOT" in /private|/private/tmp|/private/var|/private/var/tmp|/var/tmp|/usr|/usr/local|/etc|/var/lib|/var/log|/System/*)
    printf '请选择专属于 MonoFlow 的子目录，不能使用系统公共目录。\n' >&2; return 1;;
  esac
  LEGACY=0
  if [[ "$ROOT" = /opt/monoflow && ! -d "$ROOT/config" && ( -d /etc/monoflow || -L "$ROOT/current" ) ]]; then LEGACY=1; fi
  if [[ "$LEGACY" = 1 ]]; then
    DATA=/var/lib/monoflow; CONFIG=/etc/monoflow; APP="$ROOT/current/app"
    BACKUPS="$DATA/backups"; ARCHIVE="$DATA/scheduled-backups"; RECOVERY=/var/lib/monoflow-recovery
  else
    DATA="$ROOT/data"; CONFIG="$ROOT/config"; APP="$ROOT/app"
    BACKUPS="$ROOT/backups/manual"; ARCHIVE="$ROOT/backups/scheduled"; RECOVERY="$DATA/recovery"
  fi
}
# A package in a different folder must never take over an existing server implicitly.
monoflow_check_owner() {
  local environment
  environment="$(systemctl show monoflow.service --property=EnvironmentFiles --value 2>/dev/null)" || {
    [[ "$(systemctl show monoflow.service --property=LoadState --value 2>/dev/null)" = not-found ]] && return 0
    printf '无法读取服务归属，未执行变更；请先检查 systemd。\n' >&2; return 1
  }
  [[ -z "$environment" || "$environment" = "$CONFIG/monoflow.env "* || "$environment" = "$CONFIG/monoflow.env" ]] || {
    printf '当前服务使用其他安装目录：%s\n请从已安装目录运行 manage-linux.sh update --package 新包目录；迁移请按 scripts/LAYOUT.md 操作。\n' "$environment" >&2; return 1;
  }
}

# Read only the supported path assignment; never execute monoflow.env as shell code.
monoflow_backup_directory() {
  local directory="$BACKUPS" line
  if [[ -f "$CONFIG/monoflow.env" ]]; then
    while IFS= read -r line || [[ -n "$line" ]]; do
      case "$line" in Backup__Directory=*) directory="${line#*=}" ;; esac
    done < "$CONFIG/monoflow.env"
  fi
  directory="${directory%$'\r'}"
  case "$directory" in \"*\") directory="${directory:1:${#directory}-2}" ;; \'*\') directory="${directory:1:${#directory}-2}" ;; esac
  [[ "$directory" =~ ^/[A-Za-z0-9_./-]+$ && "$directory" != / && "$directory" != */../* && "$directory" != */.. && "$directory" != */./* && "$directory" != */. ]] || {
    printf '[MonoFlow] Backup__Directory 必须是单行绝对路径，且不能包含空格、路径跳转或特殊字符。\n' >&2; return 1;
  }
  printf '%s\n' "${directory%/}"
}

# The command prefix is either runuser (host) or nsenter + runuser (application mount namespace).
monoflow_probe_backup_directory() {
  local directory="$1" scope="$2" error
  shift 2
  if error="$(LC_ALL=C "$@" sh -c '
    set -eu
    probe=$(mktemp "$1/.monoflow-write-check.XXXXXXXX")
    trap '\''rm -f -- "$probe"'\'' EXIT
    printf "MonoFlow backup write check\n" > "$probe"
    rm -- "$probe"
    trap - EXIT
  ' sh "$directory" 2>&1)"; then return 0; fi
  case "$error" in
    *'Read-only file system'*) printf '[MonoFlow] %s备份目录处于只读文件系统：%s\n' "$scope" "$directory" >&2 ;;
    *'Permission denied'*) printf '[MonoFlow] %s备份目录权限不足：%s\n' "$scope" "$directory" >&2 ;;
    *) printf '[MonoFlow] %s备份目录写入检查失败：%s\n' "$scope" "$directory" >&2 ;;
  esac
  printf '%s\n' "$error" >&2
  return 1
}

monoflow_prepare_backup_directory() {
  local directory="${1:-}" resolved
  [[ -n "$directory" ]] || directory="$(monoflow_backup_directory)" || return 1
  command -v nsenter >/dev/null && command -v runuser >/dev/null || {
    printf '[MonoFlow] 缺少 nsenter 或 runuser，请安装 util-linux 后重试。\n' >&2; return 1;
  }
  # Resolve existing ancestors too: never chown a symlink target outside the managed directory.
  resolved="$(readlink -m -- "$directory")" || return 1
  if [[ "$resolved" = "$directory" && ( "$directory" = "$BACKUPS" || "$directory" = "$BACKUPS/"* ) ]]; then
    install -d -o monoflow -g monoflow -m 700 -- "$directory" || {
      printf '[MonoFlow] 无法准备备份目录，请检查宿主机挂载是否只读：%s\n' "$directory" >&2; return 1;
    }
  elif [[ ! -d "$directory" ]]; then
    printf '[MonoFlow] 自定义备份目录不存在，请由管理员创建并授权 monoflow：%s\n' "$directory" >&2; return 1
  fi
  monoflow_probe_backup_directory "$directory" 宿主机 runuser -u monoflow --
}

monoflow_verify_backup_directory() {
  local directory pid current_pid entry runtime_directory=""
  directory="$(monoflow_backup_directory)" || return 1
  pid="$(systemctl show monoflow.service --property=MainPID --value)" || return 1
  [[ "$pid" =~ ^[1-9][0-9]*$ ]] || { printf '[MonoFlow] 应用没有有效运行进程，无法验证备份目录。\n' >&2; return 1; }
  [[ "$(systemctl show monoflow.service --property=User --value)" = monoflow ]] || {
    printf '[MonoFlow] 应用服务账号不是 monoflow，未执行备份写入探测。\n' >&2; return 1;
  }
  # Loaded unit/environment-file settings can differ from a process that was already running.
  while IFS= read -r -d '' entry; do
    case "$entry" in Backup__Directory=*) runtime_directory="${entry#*=}" ;; esac
  done < "/proc/$pid/environ" || return 1
  [[ "${runtime_directory%/}" = "$directory" ]] || {
    printf '[MonoFlow] 应用进程的备份目录配置与当前安装配置不一致，请运行 manage-linux.sh restart app。\n' >&2; return 1;
  }
  if ! monoflow_probe_backup_directory "$directory" 应用进程 nsenter --target "$pid" --mount -- runuser -u monoflow --; then
    printf '[MonoFlow] 请核对服务 ReadWritePaths 与备份目录；配置或目录变更后运行 manage-linux.sh restart app。不会自动关闭 ProtectSystem 或修改挂载。\n' >&2
    return 1
  fi
  current_pid="$(systemctl show monoflow.service --property=MainPID --value)" || return 1
  [[ "$current_pid" = "$pid" ]] || { printf '[MonoFlow] 检查期间应用进程发生变化，请重试检查。\n' >&2; return 1; }
  printf '[MonoFlow] 备份目录可写（已验证应用进程挂载环境与 monoflow 账号）：%s\n' "$directory"
}

# Let the application translate its systemd environment into a private staging directory.
# The JSON target is the application directory, beside appsettings.json. The optional
# source directory supplies an existing JSON when the app copy is gone (uninstall/interim
# layout). The optional environment directory supplies a private copy of monoflow.env when
# repair recovered the connection from a backup or the running process. Credentials are
# never printed or sourced by shell code; the caller holds deploy.lock.
monoflow_export_production_json() {
  local runtime="${1:-}" app="${2:-}" stage="${3:-}" source="${4:-}" prefer="${5:-}" env_dir="${6:-}"
  [[ -n "$runtime" && -n "$app" && -n "$stage" ]] || {
    printf '[MonoFlow] 导出配置需要运行时、应用目录和暂存目录。\n' >&2; return 1;
  }
  [[ -n "$source" ]] || source="$app"
  [[ -n "$env_dir" ]] || env_dir="$CONFIG"
  [[ "$prefer" = "" || "$prefer" = --from-env ]] || { printf '[MonoFlow] 未知导出选项：%s\n' "$prefer" >&2; return 1; }
  [[ -d "$app" && ! -L "$app" && -d "$source" && ! -L "$source" && -d "$env_dir" && ! -L "$env_dir" && -x "$runtime" && -f "$app/MonoFlow.Web.dll" && -f "$env_dir/monoflow.env" && ! -L "$env_dir/monoflow.env" ]] || {
    printf '[MonoFlow] 应用程序、运行时、现有配置目录或环境文件不可用，未生成配置。\n' >&2; return 1;
  }
  systemd-run --quiet --wait --pipe --collect --unit="monoflow-config-$RANDOM-$$" \
    -p UMask=0077 -p RuntimeMaxSec=30s -p "WorkingDirectory=$app" -p "EnvironmentFile=$env_dir/monoflow.env" \
    "$runtime" "$app/MonoFlow.Web.dll" --export-production-json "$env_dir" "$source" "$stage" ${prefer:+"$prefer"}
  [[ -s "$stage/appsettings.Production.json" && -f "$stage/monoflow.env" ]] || {
    printf '程序未生成候选文件，请先部署新版程序。\n' >&2; return 1;
  }
}

# Install the staged files with a private backup. JSON goes into the application directory
# beside appsettings.json. JSON is renamed before the environment file, so the old
# environment keeps winning until the JSON is readable by the app group.
# The caller holds deploy.lock and decides whether the service needs a restart hint.
monoflow_apply_production_json() {
  local stage="${1:-}" app="${2:-}" mode="${3:-}" hint="${4:-}" owner="${APP_USER:-monoflow}" json="" backup
  [[ -n "$stage" && -n "$app" && ( "$mode" = --check || "$mode" = --apply ) ]] || {
    printf '[MonoFlow] 应用配置需要暂存目录、应用目录和 --check/--apply。\n' >&2; return 1;
  }
  [[ "$hint" = "" || "$hint" = --no-restart-hint ]] || { printf '[MonoFlow] 未知应用选项：%s\n' "$hint" >&2; return 1; }
  [[ -d "$app" && ! -L "$app" ]] || { printf '[MonoFlow] 应用目录不可用：%s\n' "$app" >&2; return 1; }
  json="$app/appsettings.Production.json"
  [[ -s "$stage/appsettings.Production.json" && -f "$stage/monoflow.env" ]] || {
    printf '候选配置不完整，未写入。\n' >&2; return 1;
  }
  [[ ! -L "$json" && ( ! -e "$json" || -f "$json" ) ]] || { printf 'JSON 必须是普通文件。\n' >&2; return 1; }
  [[ ! -L "$CONFIG/monoflow.env" && -f "$CONFIG/monoflow.env" ]] || { printf '环境文件必须是普通文件。\n' >&2; return 1; }
  if [[ "$mode" = --check ]]; then printf '检查通过；执行 --apply 才会写入配置。\n'; return 0; fi
  backup="$(mktemp -d "$CONFIG/before-production-json-$(date -u +%Y%m%dT%H%M%S)-XXXXXXXX")"
  cp -p -- "$CONFIG/monoflow.env" "$backup/monoflow.env"
  if [[ -f "$json" ]]; then cp -p -- "$json" "$backup/appsettings.Production.json"; fi
  chmod -R go-rwx "$backup"
  chown root:"$owner" "$stage/appsettings.Production.json"
  chmod 640 "$stage/appsettings.Production.json"
  chown root:root "$stage/monoflow.env"
  chmod 600 "$stage/monoflow.env"
  mv -f -- "$stage/appsettings.Production.json" "$json"
  runuser -u "$owner" -- test -r "$json"
  # Write JSON first: until this final rename the old connection still wins, with the same value.
  mv -f -- "$stage/monoflow.env" "$CONFIG/monoflow.env"
  printf '已迁移数据库连接：%s\n原配置备份：%s\n' "$json" "$backup"
  [[ "$hint" = --no-restart-hint ]] || printf '请执行 sudo bash scripts/manage-linux.sh restart app 使配置生效。\n'
}
