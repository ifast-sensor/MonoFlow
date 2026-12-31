#!/usr/bin/env bash
# Remove the services installed by deploy-linux.sh (dnf or apt line) without touching business data by default.
# Data directories and service accounts are only removed with --with-data, which needs its own confirmation.
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"
monoflow_layout "$(dirname "${BASH_SOURCE[0]}")/.."
NGINX_CONF=/etc/nginx/conf.d/monoflow.conf
MAINTENANCE_DIR=/var/www/monoflow-maintenance
UNIT_DIR=/etc/systemd/system
UNITS=(monoflow-recovery.socket monoflow-recovery.service monoflow-recovery@.service monoflow.service monoflow-postgresql.service monoflow-backup.timer monoflow-backup.service)
MARKER=monoflow_connection_upgrade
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
YES=0
WITH_DATA=0
CONFIRM_DATA=0
CHECK=0
usage() {
  cat <<'EOF'
用法：sudo /任意路径/uninstall-linux.sh [--check] [--yes] [--with-data --confirm-data]
默认只打印将要执行的动作，不做任何修改（可用于任何主机）。
--check        只读：列出安装痕迹、将删除与将保留的内容；未完成的部署也会列出痕迹。
--yes          执行卸载：停止并删除 systemd 单元、nginx 站点条目与维护页目录，再删除程序与专用运行时，然后重载 nginx。
--with-data    连同数据库数据、产品文件、密钥、备份与配置目录一起删除，并删除服务账号与群组；必须与 --yes 同时使用。
--confirm-data 非交互环境下确认删除数据；交互环境改为手动输入 卸载数据。
请从安装目录的 scripts 中运行；路径由脚本位置确定，旧 /opt/monoflow 安装仍可识别。
保留 nginx、PostgreSQL、pgvector 系统包及仓库配置；只删除 MonoFlow 目录内的程序与链接，不删除其他站点的 nginx 配置。
默认保留 data、backups、config 和旧程序现场；旧布局同样保留数据与配置。
删除范围不含安装是否完整：部署中断（无 monoflow.env 与版本软链接）时按已发现的痕迹继续清理。
EOF
}
while [[ $# -gt 0 ]]; do
  case "$1" in
    --yes) YES=1; shift ;;
    --with-data) WITH_DATA=1; shift ;;
    --confirm-data) CONFIRM_DATA=1; shift ;;
    --check) CHECK=1; shift ;;
    --help|-h) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
  esac
done
SCRIPT_SELF="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/$(basename -- "${BASH_SOURCE[0]}")"
log() { printf '\n[MonoFlow] %s\n' "$*"; }
fail() { printf '\n[MonoFlow] 错误：%s\n' "$*" >&2; exit 1; }
[[ "$WITH_DATA" = 0 || "$YES" = 1 ]] || fail '--with-data 需要同时给出 --yes。'
[[ "$CONFIRM_DATA" = 0 || "$WITH_DATA" = 1 ]] || fail '--confirm-data 只用于配合 --with-data --yes。'
[[ "$YES" = 0 || "$CHECK" = 0 ]] || fail '--check 与 --yes 不能同时使用。'
# Everything up to the plan print is read-only, so a non-Linux host can inspect the intent.
if [[ "$YES" = 1 ]]; then
  [[ "$(uname -s)" = Linux ]] || fail '卸载只在已部署 MonoFlow 的 Linux 主机上执行。'
  [[ $EUID -eq 0 ]] || fail '请使用 sudo 或 root 执行卸载。'
  [[ -d /run/systemd/system ]] || fail '主机没有运行 systemd。'
  command -v systemctl >/dev/null || fail '主机缺少 systemctl。'
  [[ "$INSTALL_STATE" != none ]] || fail "未发现 MonoFlow 安装痕迹（已检查 ${CONFIG}、${ROOT}、${DATA}、${NGINX_CONF}、${MAINTENANCE_DIR}、${#UNITS[@]} 个 systemd 单元与服务账号）。"
  [[ "$INSTALL_STATE" = installed ]] || log '本机是未完成的部署（没有 monoflow.env 与版本软链接）；按已发现的痕迹继续清理。'
  monoflow_check_owner
  LOCK_DIR="$CONFIG"; [[ -d "$CONFIG" ]] || LOCK_DIR=/run/lock
  exec 9>"$LOCK_DIR/uninstall.lock"
  flock -n 9 || fail '另一部署或卸载正在运行。'
  if [[ -f "$CONFIG/deploy.lock" ]]; then
    exec 8<>"$CONFIG/deploy.lock"
    flock -x -w 5 8 || fail '部署正在进行，卸载未开始。'
  fi
fi
log '安装痕迹（状态：'"$INSTALL_STATE"'）'
if [[ "${#INSTALL_FOUND[@]}" = 0 ]]; then printf '  无\n'; else for path in "${INSTALL_FOUND[@]}"; do printf '  %s\n' "$path"; done; fi
if [[ -r "$CONFIG/ports" ]]; then read -r PG_PORT APP_PORT < "$CONFIG/ports" || { PG_PORT=""; APP_PORT=""; }; else PG_PORT=""; APP_PORT=""; fi
[[ -n "$PG_PORT$APP_PORT" ]] && printf '\n记录端口：应用 %s，数据库 %s\n' "$APP_PORT" "$PG_PORT"
log '将删除'
for unit in "${UNITS[@]}"; do
  [[ -f "$UNIT_DIR/$unit" ]] && printf '  systemd 单元：%s\n' "$unit"
done
[[ -f "$NGINX_CONF" ]] && printf '  nginx 站点条目：%s\n' "$NGINX_CONF"
[[ -d "$MAINTENANCE_DIR" ]] && printf '  维护页：%s（仅本脚本安装的 maintenance.html 与 enabled 标记）\n' "$MAINTENANCE_DIR"
[[ -d "$ROOT" ]] && printf '  程序与专用运行时：%s（新布局仅 app、dotnet8、downloads；旧布局删除程序根目录）\n' "$ROOT"
log '将保留'
[[ -d "$DATA" ]] && printf '  数据目录：%s（数据库、产品文件、Data Protection 密钥、备份）\n' "$DATA"
[[ -d "$BACKUPS" ]] && printf '  页面备份：%s\n' "$BACKUPS"
[[ -d "$ARCHIVE" ]] && printf '  完整备份：%s\n' "$ARCHIVE"
[[ -d "$CONFIG" ]] && printf '  配置目录：%s（monoflow.env、tls、server-name、ports）\n' "$CONFIG"
[[ "$WITH_DATA" = 1 || ! -f "$APP/appsettings.Production.json" ]] || printf '  服务器生产配置：%s/appsettings.Production.json（执行时移到配置目录保留）\n' "$APP"
printf '  服务账号：monoflow、monoflowpg（默认保留，便于同机重装）\n'
printf '  系统包：nginx 及已安装依赖（不卸载，可能服务其他站点）\n'
if [[ "$WITH_DATA" = 1 ]]; then
  log '本次还要求删除数据'
  printf '  %s\n  %s\n  服务账号 monoflow、monoflowpg\n' "$DATA" "$ROOT"
  [[ -d "$CONFIG" ]] && printf '  %s（含 HTTPS 证书路径配置，重装需重新部署）\n' "$CONFIG"
  if [[ -d "$BACKUPS" || -d "$ARCHIVE" ]]; then
    printf '  备份目录存在；删除后无法恢复。建议先执行：sudo systemctl start monoflow-backup.service\n'
  fi
  if [[ "$CONFIRM_DATA" != 1 ]]; then
    [[ -t 0 ]] || fail '非交互环境删除数据需要显式加上 --confirm-data。'
    read -r -p '确认删除数据库、产品文件、密钥与全部备份？输入 卸载数据 继续：' answer
    [[ "$answer" = 卸载数据 ]] || fail '未确认，已停止；未做任何修改。'
  fi
fi
if [[ "$CHECK" = 1 || "$YES" = 0 ]]; then
  log '以上为计划，未做任何修改。'
  printf '执行：sudo %s --yes\n' "$SCRIPT_SELF"
  printf '连数据一起清：sudo %s --yes --with-data --confirm-data\n' "$SCRIPT_SELF"
  exit 0
fi
# Keep the server-only config with the retained config directory so a reinstall into the
# same root can put it back beside appsettings.json. --with-data removes all of it anyway.
if [[ "$WITH_DATA" = 0 && -e "$APP/appsettings.Production.json" ]]; then
  [[ -f "$APP/appsettings.Production.json" && ! -L "$APP/appsettings.Production.json" ]] || fail '服务器生产配置必须是普通文件，未删除程序目录。'
  [[ -d "$CONFIG" && ! -L "$CONFIG" ]] || fail '配置目录不存在或是软链接，未删除程序目录；请先备份 app/appsettings.Production.json。'
  install -o root -g root -m 600 "$APP/appsettings.Production.json" "$CONFIG/.appsettings.Production.json.$$"
  mv -f -- "$CONFIG/.appsettings.Production.json.$$" "$CONFIG/appsettings.Production.json"
  printf '已保留服务器生产配置：%s\n' "$CONFIG/appsettings.Production.json"
fi
for unit in "${UNITS[@]}"; do
  [[ "$(systemctl show "$unit" --property=LoadState --value 2>/dev/null || true)" = loaded ]] || continue
  # A unit that no longer names MonoFlow was replaced by the operator; leave it alone.
  unit_file="$(systemctl show "$unit" --property=FragmentPath --value 2>/dev/null || true)"
  if [[ -n "$unit_file" && -f "$unit_file" ]] && ! grep -qi monoflow "$unit_file"; then
    fail "单元 $unit 的配置内容不含 MonoFlow，请先人工核对：$unit_file"
  fi
  systemctl stop "$unit" 2>/dev/null || true
  systemctl disable --now "$unit" 2>/dev/null || true
  rm -f -- "$UNIT_DIR/$unit"
  printf '已删除单元：%s\n' "$unit"
done
if [[ -f "$NGINX_CONF" ]]; then
  grep -q "$MARKER" "$NGINX_CONF" || fail "$NGINX_CONF 不含本脚本的标记（${MARKER}），未删除，请人工核对。"
  rm -f -- "$NGINX_CONF"
  printf '已删除 nginx 站点条目。\n'
  if command -v nginx >/dev/null && [[ "$(systemctl show nginx --property=LoadState --value 2>/dev/null || true)" = loaded ]]; then
    nginx -t && systemctl reload nginx && printf 'nginx 已重载。\n' || fail 'nginx 配置校验失败，站点条目已删除但未重载，请立即人工检查。'
  fi
fi
systemctl daemon-reload
systemctl reset-failed >/dev/null 2>&1 || true
# Our certbot deploy hook is MonoFlow's own file; the timer and other sites' certificates stay untouched.
rm -f -- /etc/letsencrypt/renewal-hooks/deploy/monoflow-nginx-reload.sh
# Keep the live lock inode; /run is cleared at boot. Only remove our boot rule.
rm -f -- /etc/tmpfiles.d/monoflow-backup.conf
# 维护页是部署脚本自己建的目录；只清我们写入的两个文件，非空就不递归删除。
if [[ -d "$MAINTENANCE_DIR" ]]; then
  rm -f -- "$MAINTENANCE_DIR/maintenance.html" "$MAINTENANCE_DIR/enabled"
  if rmdir -- "$MAINTENANCE_DIR" 2>/dev/null; then printf '已删除维护页目录。\n'
  else printf '维护页目录非空，未删除，请人工核对：%s\n' "$MAINTENANCE_DIR"; fi
fi
# 程序与专用运行时不属于业务数据，默认随服务一起移除；数据、配置与账号仍需要 --with-data。
# Flat install roots also contain all business data: never remove the root by default.
if [[ "$LEGACY" = 1 ]]; then TARGETS=("$ROOT")
else TARGETS=("$APP" "$ROOT/dotnet8" "$ROOT/downloads"); fi
[[ "$WITH_DATA" = 1 ]] && TARGETS+=("$DATA" "$CONFIG" "$RECOVERY" "$BACKUPS" "$ARCHIVE")
for directory in "${TARGETS[@]}"; do
  [[ -L "$directory" ]] && fail "$directory 是软链接，拒绝递归删除。"
  [[ -d "$directory" ]] && rm -rf -- "$directory" && printf '已删除 %s\n' "$directory"
done
if [[ "$WITH_DATA" = 1 ]]; then
  for account in monoflow monoflowpg; do
    getent passwd "$account" >/dev/null || continue
    userdel "$account" 2>/dev/null || printf '账号 %s 未自动删除，请人工核对。\n' "$account"
  done
  for account in monoflow monoflowpg; do
    getent group "$account" >/dev/null 2>&1 || continue
    groupdel "$account" 2>/dev/null || printf '群组 %s 未自动删除，请人工核对。\n' "$account"
  done
else
  log "已停止并移除服务与程序目录；数据仍在 ${DATA}，配置仍在 ${CONFIG}。"
  printf '重装：sudo bash 新发布包目录/scripts/deploy-linux.sh --package 新发布包目录 --root %s\n' "$ROOT"
fi
log '卸载完成。若不再需要 Let’s Encrypt 证书，请执行：sudo certbot delete --cert-name 证书名'
