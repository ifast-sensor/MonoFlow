#!/bin/bash
# Called by the root-owned systemd unit, which loads monoflow.env without shell evaluation.
set -euo pipefail
prune_backups() (
  local archive="$1" retention="$2" recovery="${3:-}" old name
  # 与页面恢复提交共用控制锁，已排队的恢复也必须保护，不能只检查运行中的进程。
  if [[ -n "$recovery" && -d "$recovery" ]]; then
    exec 7>"$recovery/control.lock"
    flock -n 7 || return 0
    if [[ -f "$recovery/current.json" ]] && ! grep -Eq '"state"[[:space:]]*:[[:space:]]*"(succeeded|failed)"' "$recovery/current.json"; then return 0; fi
  fi
  while IFS= read -r -d '' old; do
    name=$(basename "$old")
    if [[ "$name" =~ ^monoflow-[0-9]{8}T[0-9]{6}-[a-f0-9]{8}$ && -f "$old/.complete" && ! -L "$old/.complete" ]]; then rm -rf -- "$old"; fi
  done < <(find "$archive" -mindepth 1 -maxdepth 1 -type d -name 'monoflow-*' -mtime +"$retention" -print0)
)
# A configured mirror must live on the expected mounted filesystem, separate from business data.
verify_mirror() {
  local mirror="$1" mount="$2" data="$3" resolved root mirror_device data_device mount_device
  [[ "$mirror" = /* && -d "$mirror" && ! -L "$mirror" && "$mount" = /* && -d "$mount" && ! -L "$mount" ]] || { printf '异地备份目录或挂载点未就绪。\n' >&2; return 1; }
  resolved="$(cd -- "$mirror" && pwd -P)"; root="$(cd -- "$mount" && pwd -P)"
  [[ "$root" != / && ( "$resolved" = "$root" || "$resolved" = "$root/"* ) ]] || { printf '备份镜像目录必须位于预期挂载点内。\n' >&2; return 1; }
  mountpoint -q -- "$root" || { printf '备份镜像挂载已丢失，停止镜像与旧备份清理。\n' >&2; return 1; }
  mirror_device="$(findmnt -n -o MAJ:MIN --target "$resolved")" || return 1
  mount_device="$(findmnt -n -o MAJ:MIN --target "$root")" || return 1
  data_device="$(findmnt -n -o MAJ:MIN --target "$data")" || return 1
  [[ -n "$mirror_device" && -n "$data_device" && "$mirror_device" = "$mount_device" && "$mirror_device" != "$data_device" ]] || { printf '备份镜像必须位于预期挂载且与业务数据使用不同文件系统。\n' >&2; return 1; }
}
copy_mirror() (
  local bundle="$1" mirror="$2" mount="$3" data="$4" name
  name="$(basename "$bundle")"
  # Pin the destination directory before validation and copy through relative paths: a lazy unmount
  # cannot redirect the in-progress copy to the underlying local directory.
  cd -- "$mirror"
  verify_mirror "$mirror" "$mount" "$data"
  cp -a -- "$bundle" ".$name.partial"
  (cd ".$name.partial" && sha256sum --check --status keys.sha256)
  verify_mirror "$mirror" "$mount" "$data"
  mv -- ".$name.partial" "$name"
)
[[ "${BASH_SOURCE[0]}" = "$0" ]] || return 0
if [[ "${1:-}" = --help ]]; then
  printf '运行：sudo systemctl start monoflow-backup.service\n状态：systemctl status monoflow-backup.timer monoflow-backup.service\n配置：Backup__RetentionDays（默认 14）；Backup__MirrorDirectory（可选）；Backup__MirrorMount（预期挂载点，默认与镜像目录相同）\n'
  exit 0
fi
[[ "$EUID" -eq 0 && "$(uname -s)" = Linux ]] || { printf '此脚本由 Linux 备份服务以 root 运行。\n' >&2; exit 1; }
umask 077
source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"
monoflow_layout "$(dirname "${BASH_SOURCE[0]}")/.."
NGINX_CONF=/etc/nginx/conf.d/monoflow.conf
MAINTENANCE_DIR=/var/www/monoflow-maintenance
UNIT_DIR=/etc/systemd/system
UNITS=(monoflow-recovery.socket monoflow-recovery.service monoflow-recovery@.service monoflow.service monoflow-postgresql.service monoflow-backup.timer monoflow-backup.service)
# BEGIN install-state：半截部署（未写 monoflow.env、未切 current）也要认出来。三个脚本共用这段，改动由 test_scripts 的一致性用例核对。
INSTALL_STATE=none
INSTALL_FOUND=()
install_fingerprint() {
  local path unit account
  [[ -r "$CONFIG/monoflow.env" ]] && INSTALL_FOUND+=("$CONFIG/monoflow.env")
  [[ -e "$ROOT/current" ]] && INSTALL_FOUND+=("$ROOT/current")
  for path in "$ROOT/releases" "$ROOT/dotnet8" "$ROOT/postgresql-18" "$ROOT/scripts" "$DATA" "$CONFIG" "$NGINX_CONF" "$MAINTENANCE_DIR"; do
    [[ -e "$path" ]] && INSTALL_FOUND+=("$path")
  done
  for unit in "${UNITS[@]}"; do [[ -e "$UNIT_DIR/$unit" ]] && INSTALL_FOUND+=("$UNIT_DIR/$unit"); done
  for account in monoflow monoflowpg; do
    command -v getent >/dev/null && getent passwd "$account" >/dev/null 2>&1 && INSTALL_FOUND+=("账号 $account")
  done
  if [[ "${#INSTALL_FOUND[@]}" = 0 ]]; then INSTALL_STATE=none
  elif [[ -r "$CONFIG/monoflow.env" || -e "$ROOT/current" ]]; then INSTALL_STATE=installed
  else INSTALL_STATE=partial; fi
}
install_fingerprint
# END install-state
# 部署时记录实际使用的运行时；没有记录就退回专用副本，保证老安装照旧可跑。
dotnet_bin() { local path=""; [[ -r "$CONFIG/dotnet" ]] && { read -r path <"$CONFIG/dotnet" || true; }; [[ -n "$path" && -x "$path" ]] && printf '%s\n' "$path" || printf '%s\n' "$ROOT/dotnet8/dotnet"; }
RETENTION="${Backup__RetentionDays:-14}"
MIRROR="${Backup__MirrorDirectory:-}"
MIRROR_MOUNT="${Backup__MirrorMount:-$MIRROR}"
[[ "$RETENTION" =~ ^[1-9][0-9]{0,3}$ ]] || { printf '备份保留天数无效。\n' >&2; exit 1; }
[[ -z "$MIRROR" || ( "$MIRROR" = /* && -d "$MIRROR" && ! -L "$MIRROR" ) ]] || { printf '异地备份目录未就绪。\n' >&2; exit 1; }
# A mirror is optional by design, but single-copy backups on the same disk are the failure an operator
# only discovers during a restore, so say it out loud in the journal on every run that has no second copy.
if [[ -n "$MIRROR" ]]; then verify_mirror "$MIRROR" "$MIRROR_MOUNT" "$DATA"; fi
if [[ -z "$MIRROR" ]]; then logger -p daemon.warning -t monoflow-backup "单副本备份：Backup__MirrorDirectory 未配置，备份集与数据库同盘。挂载第二存储后设置该变量即可自动镜像。"; fi
exec 9>/run/lock/monoflow-backup.lock
flock -n 9 || { printf '定时备份已在运行。\n' >&2; exit 1; }
exec 8<"$CONFIG/deploy.lock"
flock -s -w 60 8 || { printf '部署仍在运行，备份未开始。\n' >&2; exit 1; }
trap 'code=$?; if [[ $code -ne 0 ]]; then logger -p daemon.err -t monoflow-backup "Backup failed; retained existing backups. Inspect journalctl -u monoflow-backup."; fi' EXIT
[[ "$INSTALL_STATE" = installed ]] || { printf '备份中止：部署未完成（安装状态 %s，缺 monoflow.env 与版本软链接）。
' "$INSTALL_STATE" >&2; exit 1; }
cd "$APP"
export Backup__Directory="$BACKUPS"
output=$(systemd-run --quiet --wait --pipe --collect --unit="monoflow-backup-snapshot-$RANDOM-$$" -p User=monoflow -p "WorkingDirectory=$APP" -p "EnvironmentFile=$CONFIG/monoflow.env" /usr/bin/env "Backup__Directory=$BACKUPS" "$(dotnet_bin)" "$APP/MonoFlow.Web.dll" --backup)
bundle=$(printf '%s\n' "$output" | tail -n 1)
[[ "$bundle" = "$BACKUPS/monoflow-"* && -f "$bundle/manifest.json" && ! -L "$bundle" ]] || { printf '未取得完整备份。\n' >&2; exit 1; }
name=$(basename "$bundle")
[[ "$name" =~ ^monoflow-[0-9]{8}T[0-9]{6}-[a-f0-9]{8}$ ]] || exit 1
# Keep secrets and scheduled bundles outside the application's writable backup directory.
archive="$ARCHIVE"
install -d -o root -g root -m 700 "$archive"
mv -- "$bundle" "$archive/$name"
bundle="$archive/$name"
cp -a "$DATA/keys" "$bundle/keys"
cp "$CONFIG/monoflow.env" "$bundle/monoflow.env"
# New installs keep it beside appsettings.json; config/ may hold a parked copy after uninstall.
for candidate in "$APP/appsettings.Production.json" "$CONFIG/appsettings.Production.json"; do
  [[ -e "$candidate" ]] || continue
  [[ -f "$candidate" && ! -L "$candidate" ]] || { printf '生产配置必须是普通文件：%s\n' "$candidate" >&2; exit 1; }
  cp "$candidate" "$bundle/appsettings.Production.json"; break
done
chown -R root:root "$bundle"
chmod -R go-rwx "$bundle"
(cd "$bundle" && find keys -type f -print0 | sort -z | xargs -0 -r sha256sum > keys.sha256 && sha256sum monoflow.env >> keys.sha256)
if [[ -f "$bundle/appsettings.Production.json" ]]; then (cd "$bundle" && sha256sum appsettings.Production.json >> keys.sha256); fi
touch "$bundle/.complete"
if [[ -n "$MIRROR" ]]; then
  copy_mirror "$bundle" "$MIRROR" "$MIRROR_MOUNT" "$DATA"
fi
# Only prune completed bundles owned by this job, after this run and its optional mirror succeeded.
prune_backups "$archive" "$RETENTION" "$RECOVERY"
logger -t monoflow-backup "Backup completed: $name"
printf '备份完成：%s\n' "$bundle"
