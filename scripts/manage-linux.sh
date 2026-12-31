#!/usr/bin/env bash
# Location-independent management of the units installed by deploy-linux.sh.
set -euo pipefail
usage() {
  cat <<'EOF'
用法：sudo /任意路径/manage-linux.sh start|stop|restart|status|logs|diagnose [--with-db]
      sudo /任意路径/manage-linux.sh logs app|db|nginx
      sudo /任意路径/manage-linux.sh start|stop|restart app|db|nginx|all
更新：sudo /任意路径/manage-linux.sh update --package /新版发布目录
start    启动专用数据库、nginx、应用，并检查应用健康端点
stop     停止应用；加 --with-db 同时停止专用数据库
restart  重启应用；加 --with-db 先停应用再重启专用数据库
status   查看应用、专用数据库、nginx、HTTPS 证书状态（不修改服务）
logs     跟踪应用日志；加 --with-db 或 logs db 同时跟踪数据库日志
diagnose 查看版本、运行时、健康端点、证书有效期、近期日志与原生库依赖（只读）
update   调用部署脚本，执行备份、迁移和版本切换
目标 app|db|nginx|all 只影响该次操作；all 等同 --with-db。
nginx 可能服务其他站点，stop 与 stop app 不停止全局 nginx。
卸载服务但保留数据：sudo /任意路径/uninstall-linux.sh --check（先跑 --check 看安装痕迹）
正式证书由 Certbot 定时续期；status 检查续期任务是否运行，证书不足 14 天时告警。自签与自备证书不自动续期。
部署后入口：安装目录/scripts/manage-linux.sh
EOF
}
ACTION="${1:-status}"
[[ $# -eq 0 ]] || shift
WITH_DB=0
PACKAGE=""
TARGET=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --with-db) WITH_DB=1; shift ;;
    --package) [[ $# -ge 2 ]] || { usage >&2; exit 2; }; PACKAGE="$2"; shift 2 ;;
    app|db|nginx|all) [[ -z "$TARGET" ]] || { usage >&2; exit 2; }; TARGET="$1"; shift ;;
    *) usage >&2; exit 2 ;;
  esac
done
case "$ACTION" in --help|-h|help) usage; exit 0 ;; start|stop|restart|status|logs|diagnose|update) ;; *) usage >&2; exit 2 ;; esac
[[ -z "$PACKAGE" || "$ACTION" = update ]] || { usage >&2; exit 2; }
[[ "$WITH_DB" = 0 || "$ACTION" = stop || "$ACTION" = restart || "$ACTION" = logs ]] || { usage >&2; exit 2; }
[[ -z "$TARGET" || "$ACTION" = start || "$ACTION" = stop || "$ACTION" = restart || "$ACTION" = logs ]] || { usage >&2; exit 2; }
[[ "$WITH_DB" = 0 || -z "$TARGET" || "$TARGET" = all || "$ACTION" = logs ]] || { usage >&2; exit 2; }
[[ "$ACTION" != update || -z "$TARGET" ]] || { usage >&2; exit 2; }
[[ "$ACTION" != status && "$ACTION" != diagnose || -z "$TARGET" ]] || { usage >&2; exit 2; }
fail() { printf '[MonoFlow] %s\n' "$*" >&2; exit 1; }
[[ "$(uname -s)" = Linux ]] || fail '请在已部署 MonoFlow 的 Linux 主机上运行。'
command -v systemctl >/dev/null || fail '主机缺少 systemd。'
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
INSTALL_HINT='继续部署请运行 deploy-linux.sh；需要清理残留请运行 uninstall-linux.sh --check 后 --yes。'
[[ "$INSTALL_STATE" = installed ]] || INSTALL_HINT="本机只有一次未完成的部署（${INSTALL_STATE}）。$INSTALL_HINT"
read_ports() {
  [[ -r $CONFIG/ports ]] || return 1
  read -r PG_PORT APP_PORT < $CONFIG/ports || return 1
  [[ "$PG_PORT" =~ ^[1-9][0-9]{3,4}$ && "$APP_PORT" =~ ^[1-9][0-9]{3,4}$ && "$PG_PORT" -ge 1024 && "$PG_PORT" -le 65535 && "$APP_PORT" -ge 1024 && "$APP_PORT" -le 65535 ]]
}
# 与部署脚本同一判定，排除在 systemd 主机上不会执行的 cron。
certbot_cron_installed() { [[ -s /etc/cron.d/certbot ]] && ! grep -q '/run/systemd/system' /etc/cron.d/certbot && { systemctl is-active --quiet cron || systemctl is-active --quiet crond; }; }
certificate() {
  local cert key line mode label path=$CONFIG/tls-paths
  cert=""; key=""; mode=""
  if [[ -r "$path" ]]; then { read -r cert; read -r key; } < "$path" || true; fi
  [[ -n "$cert" ]] || cert=$CONFIG/tls/fullchain.pem
  [[ -r $CONFIG/tls-mode ]] && mode="$(cat $CONFIG/tls-mode)"
  if ! command -v openssl >/dev/null; then printf '[MonoFlow] 主机没有 openssl，跳过证书有效期检查。\n'; return 0; fi
  if [[ ! -r "$cert" ]]; then printf '[MonoFlow] HTTPS 证书不可读取：%s\n' "$cert"; return 0; fi
  line="$(openssl x509 -in "$cert" -noout -enddate 2>/dev/null || true)"
  if [[ -z "$line" ]]; then printf '[MonoFlow] HTTPS 证书无法解析：%s\n' "$cert"; return 0; fi
  case "$mode" in
    acme) label='Let’s Encrypt' ;;
    provided) label='自备证书' ;;
    self-signed|"") label='自签' ;;
    *) label="$mode" ;;
  esac
  printf '[MonoFlow] HTTPS 证书：%s · 到期 %s · 模式 %s\n' "$cert" "${line#notAfter=}" "$label"
  # 续期通道现场判定而不读部署时写的状态：certbot 的 timer 与 cron 都可能被发行版或人工改动。
  local timer channel=""
  if [[ "$mode" = acme ]]; then
    for timer in certbot.timer certbot-renew.timer; do
      if systemctl is-enabled --quiet "$timer" 2>/dev/null && systemctl is-active --quiet "$timer" 2>/dev/null; then channel="$timer"; break; fi
    done
    if [[ -n "$channel" ]]; then printf '[MonoFlow] 续期通道：%s（已启用、运行中）\n' "$channel"
    elif certbot_cron_installed; then printf '[MonoFlow] 续期通道：/etc/cron.d/certbot\n'
    else printf '[MonoFlow] 续期通道：未运行；请重新执行 deploy-linux.sh --tls-only --tls acme --tls-email 联系邮箱。\n'
    fi
  elif [[ "$mode" = provided ]]; then
    printf '[MonoFlow] 续期通道：自备证书不自动续期；替换证书后检查并重载 nginx。\n'
  else
    printf '[MonoFlow] 续期通道：自签证书不自动续期；可用 deploy-linux.sh --tls-only --tls acme --tls-email 联系邮箱切换正式域名证书。\n'
  fi
  if ! openssl x509 -in "$cert" -noout -checkend 0 >/dev/null 2>&1; then
    printf '[MonoFlow] 警告：HTTPS 证书已过期，浏览器会拦截；请更新证书并重载 nginx。\n'
  elif ! openssl x509 -in "$cert" -noout -checkend 1209600 >/dev/null 2>&1; then
    printf '[MonoFlow] 警告：HTTPS 证书 14 天内到期；按上面的续期通道核对是否真的在跑。\n'
  fi
  return 0
}
summary() {
  if [[ -r "$APP/../release.json" ]]; then
    local app_version build_id
    app_version="$(sed -n 's/.*"appVersion":"\([0-9.]*\)".*/\1/p' "$APP/../release.json")"
    build_id="$(sed -n 's/.*"version":"\([0-9]*\)".*/\1/p' "$APP/../release.json")"
    printf '[MonoFlow] 当前版本：%s\n' "${app_version:+$app_version · 构建 }$build_id"
  else printf '[MonoFlow] 当前发布版本尚未安装。\n'; fi
  # 运行时按部署记录显示，专用副本与复用的系统 dotnet 都能对上，不再假设一定在 /opt/monoflow/dotnet8。
  local dotnet_used=""
  [[ -r $CONFIG/dotnet ]] && { read -r dotnet_used <$CONFIG/dotnet || true; }
  [[ -n "$dotnet_used" && -x "$dotnet_used" ]] || dotnet_used="$ROOT/dotnet8/dotnet"
  if [[ -x "$dotnet_used" ]]; then printf '[MonoFlow] .NET 运行时：%s\n' "$dotnet_used"; "$dotnet_used" --list-runtimes
  else printf '[MonoFlow] ASP.NET Core 8 Runtime 未找到：%s\n' "$dotnet_used"; fi
  certificate
  if read_ports; then
    printf '[MonoFlow] 应用端口：%s；专用数据库端口：%s\n' "$APP_PORT" "$PG_PORT"
    if [[ -x "$ROOT/postgresql-18/bin/pg_isready" ]]; then "$ROOT/postgresql-18/bin/pg_isready" -h $DATA/pg-run -p "$PG_PORT" || true; fi
    if ! curl --silent --show-error --fail --max-time 5 -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$APP_PORT/health/ready"; then printf '[MonoFlow] 应用健康端点不可访问。\n'; fi
    printf '\n'
  else printf '[MonoFlow] 未安装或无法读取端口配置；已安装时可使用 sudo 查看。\n'; fi
}
if [[ "$ACTION" = status ]]; then
  summary
  for unit in monoflow monoflow-postgresql nginx monoflow-backup.timer monoflow-backup.service; do systemctl --no-pager --full status "$unit" || true; done
  exit 0
fi
if [[ "$ACTION" = diagnose ]]; then
  summary
  systemctl --no-pager --full status monoflow monoflow-postgresql nginx || true
  journalctl -u monoflow -u monoflow-postgresql -n 80 --no-pager || true
  for library in "$APP"/*.so; do
    [[ ! -f "$library" ]] || { printf '\n[MonoFlow] 原生库：%s\n' "$library"; ldd "$library" || true; }
  done
  if command -v fc-list >/dev/null; then printf '[MonoFlow] 系统中文字体数量：%s\n' "$(fc-list :lang=zh | wc -l)"; fi
  exit 0
fi
if [[ "$ACTION" = logs ]]; then
  units=(monoflow)
  case "$TARGET" in
    nginx) units=(nginx) ;;
    db) units=(monoflow monoflow-postgresql) ;;
    all) units=(monoflow monoflow-postgresql nginx) ;;
    *) [[ "$WITH_DB" = 0 ]] || units=(monoflow monoflow-postgresql) ;;
  esac
  arguments=()
  for unit in "${units[@]}"; do arguments+=(-u "$unit"); done
  exec journalctl "${arguments[@]}" -f
fi
[[ $EUID -eq 0 ]] || fail '服务变更与版本更新需要 sudo / root。'
monoflow_check_owner
if [[ "$ACTION" = update ]]; then
  [[ -n "$PACKAGE" ]] || fail '更新须使用 --package 指定完整的新发布包目录。'
  [[ -d "$PACKAGE" ]] || fail '新版发布目录不存在。'
  PACKAGE="$(cd "$PACKAGE" && pwd)"
  [[ -f "$PACKAGE/scripts/deploy-linux.sh" ]] || fail '新版包缺少 scripts/deploy-linux.sh。'
  exec bash "$PACKAGE/scripts/deploy-linux.sh" --package "$PACKAGE" --root "$ROOT"
fi
for unit in monoflow monoflow-postgresql; do
  [[ "$(systemctl show "$unit" --property=LoadState --value)" = loaded ]] || fail "缺少 $unit 服务（安装状态：${INSTALL_STATE}）。$INSTALL_HINT"
done
health() {
  read_ports || fail "端口配置不可读取或无效，请核对 $CONFIG/ports（安装状态：${INSTALL_STATE}）。$INSTALL_HINT"
  for attempt in {1..45}; do
    if systemctl is-active --quiet monoflow && curl --silent --fail --max-time 3 -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$APP_PORT/health/ready" >/dev/null; then
      monoflow_verify_backup_directory || return 1
      printf '[MonoFlow] 应用运行正常。\n'; return 0
    fi
    sleep 1
  done
  fail '应用未通过健康检查，请运行 manage-linux.sh logs 查看日志。'
}
# 未显式给目标时，--with-db 保持原来的含义。
[[ -n "$TARGET" || "$WITH_DB" = 0 || "$ACTION" = logs ]] || TARGET=all
label() { case "$1" in ''|app) printf 应用 ;; db) printf 专用数据库 ;; nginx) printf nginx ;; all) printf 应用与专用数据库 ;; esac; }
# Prepare before starting/restarting the app; database-only start and nginx operations stay unchanged.
if [[ ( "$ACTION" = start && "$TARGET" != db && "$TARGET" != nginx ) || ( "$ACTION" = restart && "$TARGET" != nginx ) ]]; then
  monoflow_prepare_backup_directory
  systemctl daemon-reload
fi
case "$ACTION" in
  start)
    case "$TARGET" in
      app) systemctl start monoflow ;;
      db) systemctl start monoflow-postgresql ;;
      nginx) systemctl start nginx ;;
      *) systemctl start monoflow-postgresql nginx monoflow ;;
    esac
    [[ "$TARGET" = nginx || "$TARGET" = db ]] || health ;;
  stop)
    case "$TARGET" in
      db) systemctl stop monoflow-postgresql ;;
      nginx) systemctl stop nginx ;;
      all) systemctl stop monoflow; systemctl stop monoflow-postgresql ;;
      *) systemctl stop monoflow ;;
    esac
    printf '[MonoFlow] 已停止%s。\n' "$(label "$TARGET")" ;;
  restart)
    case "$TARGET" in
      nginx) systemctl restart nginx ;;
      db|all)
        systemctl stop monoflow
        systemctl restart monoflow-postgresql
        systemctl start nginx
        systemctl restart monoflow
        health ;;
      *)
        systemctl start nginx
        systemctl restart monoflow
        health ;;
    esac ;;
esac
