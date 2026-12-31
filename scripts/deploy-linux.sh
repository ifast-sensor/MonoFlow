#!/usr/bin/env bash
# Alibaba Cloud Linux 3 / Rocky Linux 9 / Ubuntu 24.04 x64. Binary PostgreSQL packages, private data and service.
set -euo pipefail
umask 077
PACKAGE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[[ ! -f "$PACKAGE/../release.json" ]] || PACKAGE="$(cd "$PACKAGE/.." && pwd)"
INSTALL_ROOT=""
CHECK=0
VERIFY=0
TLS_ONLY=0
SKIP_HASH=0
DRIFT_ALLOWED=()
TLS_MODE="${MONOFLOW_TLS_MODE:-}"
TLS_EMAIL="${MONOFLOW_TLS_EMAIL:-}"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --package) [[ $# -ge 2 ]] || exit 2; PACKAGE="$(cd "$2" && pwd)"; shift 2 ;;
    --root) [[ $# -ge 2 ]] || exit 2; INSTALL_ROOT="$2"; shift 2 ;;
    --check) CHECK=1; shift ;;
    --verify-package) VERIFY=1; shift ;;
    --tls-only) TLS_ONLY=1; shift ;;
    --allow-package-drift) [[ $# -ge 2 ]] || exit 2; DRIFT_ALLOWED+=("$2"); shift 2 ;;
    --skip-package-verification) SKIP_HASH=1; shift ;;
    --tls) [[ $# -ge 2 ]] || exit 2; TLS_MODE="$2"; shift 2 ;;
    --tls-email) [[ $# -ge 2 ]] || exit 2; TLS_EMAIL="$2"; shift 2 ;;
    --help|-h) cat <<'EOF'
用法：sudo ./scripts/deploy-linux.sh [--package 发布目录] [--root 已有安装目录] [--check | --verify-package] [--tls self-signed|acme] [--allow-package-drift 包内相对路径]...
      sudo bash ./deploy-linux.sh --tls-only --tls acme --tls-email 联系邮箱
--check：只检查系统和当前安装状态，不安装、不改数据库；不受支持的系统也只在 --check 下告警。
--verify-package：只核对发布包，不要求 Linux 或 root。
--allow-package-drift <包内相对路径>：点名放行该文件的哈希不一致，可重复给多个。默认拒绝任何不一致；
  包内文件缺失一律拒绝，点名不在清单里的路径也拒绝。放行的脚本会以 root 执行，只建议在自己的演练机上用。
--skip-package-verification：不做逐个文件的哈希比对（改包内脚本后不想每次点名时用）。仍然检查包是否残缺、
  是否 net8.0/linux-x64 框架依赖、有没有软链接；文件缺失照样拒绝。会往 journald 记 verification skipped。
--tls acme：用 certbot + nginx 插件申请 Let's Encrypt 证书并启用自动续期（须已解析域名的 80/443 公网可达）。
--tls-only --tls acme --tls-email 邮箱：仅为已有站点配置证书及自动续期，不部署程序、不操作数据库。
--tls self-signed：本实例自签，浏览器需手动信任（默认，保持既有行为）。
首次安装就在发布包目录运行，配置、数据、备份都保存在该目录。
首次安装把数据库连接写入 app/appsettings.Production.json（旧布局 current/app，与 appsettings.json 同目录）；已有安装升级会保留该文件，未迁移的安装可运行 scripts/repair-production-json.sh 迁移连接。
更新：从已安装目录执行 scripts/manage-linux.sh update --package 新包目录，不能覆盖正在运行的 app。
旧 /opt/monoflow 安装继续兼容；迁移与旧目录清理见 scripts/LAYOUT.md。
首次运行输入域名/公网 IP 和初始管理员；更新保留数据库、配置和密钥。
可设 MONOFLOW_SERVER_NAME、MONOFLOW_ADMIN_LOGIN、MONOFLOW_ADMIN_PASSWORD、MONOFLOW_TLS_MODE、MONOFLOW_TLS_EMAIL、MONOFLOW_PG_PORT。
PostgreSQL 18 与 pgvector 使用 PGDG 签名软件包，不需要编译；已有完整安装继续复用，不自动升级数据库程序。
新安装的监听端口读取 app/appsettings.json 的 Urls（默认 http://127.0.0.1:5199）；已有站点升级保持原端口和 nginx 配置。
支持 Alibaba Cloud Linux 3、Rocky Linux 9、Ubuntu 24.04，均为 x86_64；新安装使用仓库提供的 PostgreSQL 18 稳定版与 pgvector。
独立数据库目录与服务，ASP.NET Core 8 Runtime，nginx HTTPS。
EOF
      exit 0 ;;
    *) printf '未知参数：%s\n' "$1" >&2; exit 2 ;;
  esac
done
[[ "$TLS_MODE" = "" || "$TLS_MODE" = self-signed || "$TLS_MODE" = acme ]] || { printf '未知 --tls 值：%s（self-signed 或 acme）\n' "$TLS_MODE" >&2; exit 2; }
[[ "$TLS_ONLY" = 0 || ( "$TLS_MODE" = acme && "$CHECK" = 0 && "$VERIFY" = 0 ) ]] || { printf '%s\n' '--tls-only 必须搭配 --tls acme，不能搭配 --check 或 --verify-package。' >&2; exit 2; }
log() { printf '\n[MonoFlow] %s\n' "$*"; }
fail() { printf '\n[MonoFlow] 错误：%s\n' "$*" >&2; exit 1; }
# 哈希清单是"包内容可信"的唯一依据。这里只把两种偏差分开：内容被改（可按文件点名放行）与文件缺失（不放行）。
check_package_hashes() {
  local entry other="" allowed=0 line path output="" status=0 failed="" absent="" unexpected=""
  for entry in ${DRIFT_ALLOWED+"${DRIFT_ALLOWED[@]}"}; do
    [[ "$entry" != /* && "$entry" != *..* ]] || fail "--allow-package-drift 只接受包内相对路径且不能含 ..：$entry"
    sed -n 's/^[0-9a-fA-F]\{64\}  //p' "$PACKAGE/files.sha256" | grep -qxF "$entry" || fail "--allow-package-drift 指定的文件不在哈希清单里：$entry"
  done
  # 先单独判缺失：各实现打印的措辞不同，按清单逐个查存在性比解析报错文本可靠，且缺失永远不在放行范围内。
  while IFS= read -r line; do
    path="${line#*  }"
    [[ -z "$path" || "$path" == "$line" ]] || [[ -f "$PACKAGE/$path" ]] || absent="${absent}${path}"$'\n'
  done < "$PACKAGE/files.sha256"
  if [[ -n "$absent" ]]; then
    printf '%s\n' "$absent" | sed '/^$/d; s/^/[MonoFlow] 缺失文件：/' >&2
    fail '发布包缺少哈希清单里记录的文件。文件缺失不能用 --allow-package-drift 放行：请重新发布，或把原文件放回去。'
  fi
  if [[ $SKIP_HASH -eq 1 ]]; then
    printf '[MonoFlow] 警告：已按 --skip-package-verification 跳过文件内容哈希比对；包残缺与 net8.0/linux-x64 元数据检查仍然执行。\n' >&2
    logger -p daemon.warn -t monoflow-deploy "package verification skipped: ${PACKAGE##*/}" || true
    return 0
  fi
  if command -v sha256sum >/dev/null 2>&1; then
    output="$(cd "$PACKAGE" && LC_ALL=C sha256sum --check --strict files.sha256 2>&1)" || status=$?
  else
    output="$(cd "$PACKAGE" && LC_ALL=C shasum -a 256 --check files.sha256 2>&1)" || status=$?
  fi
  [[ $status -eq 0 ]] && return 0
  failed="$(printf '%s\n' "$output" | sed -n 's/^\(.*\): FAILED$/\1/p')"
  [[ -n "$failed" ]] || fail "发布包哈希核对失败：$(printf '%s\n' "$output" | tail -n 3 | tr '\n' ' ')"
  while IFS= read -r entry; do
    [[ -n "$entry" ]] || continue
    allowed=0
    for other in ${DRIFT_ALLOWED+"${DRIFT_ALLOWED[@]}"}; do [[ "$other" == "$entry" ]] && allowed=1; done
    [[ $allowed -eq 1 ]] || unexpected="${unexpected}${entry}"$'\n'
  done <<< "$failed"
  if [[ -n "$unexpected" ]]; then
    printf '%s\n' "$unexpected" | sed '/^$/d; s/^/[MonoFlow] 未放行的不一致文件：/' >&2
    fail '发布包内容与哈希清单不一致。最常见原因是手工替换过包内脚本，或在服务器上改过 app/appsettings.json：应用端口等配置应改在仓库里再发布，别在包内动。正路是重新生成一份发布包；确认只放行上面这几个文件时，可对每个文件重复给 --allow-package-drift <包内相对路径>（放行的脚本以 root 执行，等于允许任意改动，只建议在自己的演练机用）。'
  fi
  while IFS= read -r entry; do
    [[ -n "$entry" ]] || continue
    printf '[MonoFlow] 警告：已按点名放行包内改动：%s\n' "$entry" >&2
  done <<< "$failed"
  logger -p daemon.warn -t monoflow-deploy "package drift accepted: $(tr '\n' ' ' <<<"$failed")" || true
  return 0
}
verify_package() {
  [[ -f "$PACKAGE/scripts/maintenance.html" ]] || fail '发布包缺少服务提示页，请重新发布。'
  [[ -f "$PACKAGE/files.sha256" && -f "$PACKAGE/release.json" && -f "$PACKAGE/app/MonoFlow.Web.dll" && -f "$PACKAGE/scripts/deploy-linux.sh" && -f "$PACKAGE/scripts/manage-linux.sh" && -f "$PACKAGE/scripts/README.md" ]] || fail '请选择 publish.sh 或 .command 生成的完整 linux-x64 发布目录。'
  local roots=("$PACKAGE/app") metadata=4
  [[ ! -d "$PACKAGE/models" ]] || roots+=("$PACKAGE/models")
  if grep -Eq '"schema":(5|6)' "$PACKAGE/release.json"; then
    [[ -f "$PACKAGE/scripts/model-files.sh" && -f "$PACKAGE/scripts/backup-linux.sh" && -f "$PACKAGE/scripts/uninstall-linux.sh" && -f "$PACKAGE/scripts/restore-linux.sh" ]] || fail '发布包缺少模型、备份、卸载或恢复脚本。'
    metadata=8
  elif grep -q '"schema":4' "$PACKAGE/release.json"; then
    [[ -f "$PACKAGE/scripts/model-files.sh" && -f "$PACKAGE/scripts/backup-linux.sh" && -f "$PACKAGE/scripts/uninstall-linux.sh" ]] || fail '发布包缺少模型、备份或卸载脚本。'
    metadata=7
  elif grep -q '"schema":3' "$PACKAGE/release.json"; then
    [[ -f "$PACKAGE/scripts/model-files.sh" && -f "$PACKAGE/scripts/backup-linux.sh" ]] || fail '发布包缺少模型或备份脚本。'
    metadata=6
  elif grep -q '"schema":2' "$PACKAGE/release.json"; then
    [[ -f "$PACKAGE/scripts/model-files.sh" ]] || fail '发布包缺少模型部署脚本。'
    metadata=5
  fi
  if grep -q '"schema":6' "$PACKAGE/release.json"; then
    [[ -f "$PACKAGE/scripts/install-layout.sh" && -f "$PACKAGE/scripts/LAYOUT.md" && -f "$PACKAGE/scripts/repair-production-json.sh" ]] || fail '发布包缺少目录管理或生产配置修复文件。'
  fi
  [[ ! -e "$PACKAGE/app/appsettings.Production.json" ]] || fail '发布包 app 目录不能包含 appsettings.Production.json；生产配置只保存在服务器。'
  # Auxiliary recovery assets are hashed too; count them when validating the complete package.
  metadata=$((metadata + 1)) # maintenance.html for new installations; Web owns recovery maintenance
  local extra
  for extra in restore-manual.sh restore-windows.ps1 RECOVERY.md install-layout.sh LAYOUT.md repair-production-json.sh; do
    [[ ! -f "$PACKAGE/scripts/$extra" ]] || metadata=$((metadata + 1))
  done
  if grep -q '"models":1' "$PACKAGE/release.json"; then
    [[ -d "$PACKAGE/app/models" || -d "$PACKAGE/models" ]] || fail '发布包缺少声明的模型目录。'
  fi
  [[ -z "$(find "${roots[@]}" -type l -print -quit)" ]] || fail '发布包的程序与模型目录不能包含软链接。'
  check_package_hashes
  local actual expected
  actual="$(find "${roots[@]}" -type f | wc -l)"
  expected="$(wc -l < "$PACKAGE/files.sha256")"
  [[ $((actual + metadata)) -eq "$expected" ]] || fail '程序或模型目录含有未列入哈希清单的文件。'
  grep -q '"targetFramework":"net8.0"' "$PACKAGE/release.json" || fail '发布包不是 net8.0。'
  grep -q '"runtime":"linux-x64"' "$PACKAGE/release.json" || fail '发布包不是 linux-x64。'
  grep -q '"selfContained":false' "$PACKAGE/release.json" || fail '发布包不是框架依赖模式。'
  grep -q 'net8.0' "$PACKAGE/app/MonoFlow.Web.runtimeconfig.json" || fail '程序 runtimeconfig 与包声明不一致。'
  log '发布包 SHA-256 与 net8.0 / linux-x64 元数据核对通过。'
}
verify_running_deployment() {
  monoflow_verify_backup_directory || fail '备份目录检查失败。'
  systemctl is-active --quiet monoflow || fail '应用服务未保持运行，查看 journalctl -u monoflow。'
  curl --silent --show-error --fail --max-time 10 -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$APP_PORT/health/ready" || fail '应用健康检查失败，查看 journalctl -u monoflow。'
  curl --silent --show-error --fail --max-time 10 --resolve "$SERVER_NAME:443:127.0.0.1" --cacert "$CERT" "https://$SERVER_NAME/health/ready" || fail 'HTTPS 反向代理核对失败。'
}
failed_deploy() {
  local code=$?
  trap - EXIT
  [[ -z "${BOOTSTRAP_ENV:-}" ]] || rm -f -- "$BOOTSTRAP_ENV" || printf '初始化临时配置清理失败，请人工检查。\n' >&2
  [[ -z "${JSON_STAGE:-}" ]] || rm -rf -- "$JSON_STAGE" || printf '配置暂存目录清理失败，请人工检查。\n' >&2
  if [[ "$code" -ne 0 ]]; then
    printf '\n部署失败，未删除数据库、旧发布或备份。\n' >&2
    if [[ "${MIGRATED:-0}" = 1 || "${ACTIVATED:-0}" = 1 ]]; then
      if systemctl stop monoflow; then
        printf '当前版本未通过部署验收，应用已停止；不自动启用旧程序。请核对日志和备份后处理。\n' >&2
      else
        printf '部署失败且无法停止应用，请立即人工停服并核对日志和备份。\n' >&2
      fi
    elif [[ "${STOPPED:-0}" = 1 && -n "${PREVIOUS:-}" ]]; then
      systemctl start monoflow || printf '旧版本启动失败，请检查服务日志。\n' >&2
    fi
  fi
  exit "$code"
}
verify_current_release() {
  cmp -s "$PACKAGE/release.json" "$RELEASE/release.json" || fail '已有相同编号的发布元数据不一致。'
  ACTIVATED=1
  trap failed_deploy EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  verify_running_deployment
  trap - EXIT INT TERM
  log '当前版本的服务、就绪探针和 HTTPS 核对通过。'
}
if [[ "$VERIFY" = 1 ]]; then verify_package; exit 0; fi
[[ "$(uname -s)" = Linux && "$(uname -m)" = x86_64 ]] || fail '仅支持 Linux x86_64 / linux-x64。'
[[ -r /etc/os-release ]] || fail '缺少 /etc/os-release。'
# OS-owned file, never load an uploaded shell configuration.
source /etc/os-release
PKG=""
case "${ID:-}:${VERSION_ID:-}" in
  alinux:3|alinux:3.*) PKG=dnf; PG_EL=8 ;;
  rocky:9|rocky:9.*) PKG=dnf; PG_EL=9 ;;
  ubuntu:24.04) PKG=apt ;;
esac
[[ "$CHECK" = 1 || -n "$PKG" ]] || fail "当前系统 ${ID:-unknown} ${VERSION_ID:-unknown} 未纳入脚本。支持 Alibaba Cloud Linux 3、Rocky Linux 9、Ubuntu 24.04。"
source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"
monoflow_layout "${INSTALL_ROOT:-$PACKAGE}"
# TLS-only uses the installed script location even without release.json.
if [[ "$TLS_ONLY" = 1 && -z "$INSTALL_ROOT" ]]; then monoflow_layout "$(dirname "${BASH_SOURCE[0]}")/.."; fi
RUNTIME="$ROOT/dotnet8/dotnet"
# .NET 运行时按"已满足要求的就不要再下一份"来选：专用副本 → MONOFLOW_DOTNET 显式指定 → 系统 dotnet → 才下载。
# 专用副本优先，是为了让已有安装升级时不会因为机器上多了一个系统 dotnet 就换执行体。
# 用哪一个只记一份到 /etc/monoflow/dotnet：systemd 单元、备份、恢复、状态页都读它，不各自猜。
has_aspnetcore8() { [[ -x "${1:-}" ]] && "$1" --list-runtimes 2>/dev/null | grep -q '^Microsoft\.AspNetCore\.App 8\.'; }
system_dotnet() { command -v dotnet 2>/dev/null || printf '/nonexistent'; }
# Ubuntu's cron file may deliberately skip systemd hosts; file presence alone proves nothing.
certbot_cron_installed() { [[ -s /etc/cron.d/certbot ]] && ! grep -q '/run/systemd/system' /etc/cron.d/certbot && { systemctl is-active --quiet cron || systemctl is-active --quiet crond; }; }
# BEGIN acme helpers
install_certbot() {
  if command -v certbot >/dev/null && certbot plugins --authenticators --text 2>/dev/null | grep -q '^\* nginx'; then return; fi
  log '安装 certbot 与 nginx 插件…'
  if [[ "$PKG" = apt ]]; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends certbot python3-certbot-nginx
  else
    if ! dnf install -y certbot python3-certbot-nginx; then
      if [[ "$ID" = alinux ]]; then dnf install -y epel-aliyuncs-release; else dnf install -y epel-release; fi
      dnf install -y certbot python3-certbot-nginx
    fi
  fi
  command -v certbot >/dev/null && certbot plugins --authenticators --text | grep -q '^\* nginx' || fail 'certbot 或 nginx 插件不可用，请检查软件仓库。'
}
validate_acme_request() {
  [[ "$SERVER_NAME" =~ ^[A-Za-z0-9][A-Za-z0-9.-]*[A-Za-z0-9]$ && "$SERVER_NAME" != *..* && ! "$SERVER_NAME" =~ ^[0-9.]+$ ]] || fail '当前 ACME 流程只支持域名，请使用已解析到本机的域名。'
  [[ "$TLS_EMAIL" = *@*.* && "$TLS_EMAIL" != *[[:space:]]* ]] || fail '请通过 --tls-email 提供证书联系邮箱。'
  [[ -z "${MONOFLOW_TLS_CERT:-}${MONOFLOW_TLS_KEY:-}" ]] || fail '--tls acme 与自备证书路径不能同时使用。'
}
request_acme_certificate() {
  install_certbot
  certbot certonly --nginx --non-interactive --agree-tos --email "$TLS_EMAIL" \
    --cert-name "$SERVER_NAME" --keep-until-expiring -d "$SERVER_NAME" || fail '证书申请失败，请检查域名解析及公网 80/443 访问。'
}
enable_acme_renewal() {
  local timer
  RENEW_CHANNEL=""
  for timer in certbot.timer certbot-renew.timer; do
    if systemctl list-unit-files --no-legend "$timer" | grep -F "$timer " >/dev/null; then
      systemctl enable --now "$timer" || fail "无法启用自动续期：$timer"
      systemctl is-enabled --quiet "$timer" && systemctl is-active --quiet "$timer" || fail "自动续期任务未运行：$timer"
      RENEW_CHANNEL="$timer"
      break
    fi
  done
  if [[ -z "$RENEW_CHANNEL" ]] && certbot_cron_installed; then RENEW_CHANNEL=cron; fi
  [[ -n "$RENEW_CHANNEL" ]] || fail '没有可运行的 Certbot 续期任务，请修复 certbot 软件包的 systemd timer 后重试。'
  install -d -m 700 -o root -g root /etc/letsencrypt/renewal-hooks/deploy
  cat > /etc/letsencrypt/renewal-hooks/deploy/monoflow-nginx-reload.sh <<'HOOK'
#!/bin/sh
nginx -t && systemctl reload nginx
HOOK
  chmod 700 /etc/letsencrypt/renewal-hooks/deploy/monoflow-nginx-reload.sh
  log "自动续期已启用：$RENEW_CHANNEL"
}
# nginx reload signals the master; new workers may not be accepting connections yet.
# Probe the local SNI endpoint directly, independently of curlrc and proxy environment settings.
verify_acme_https() {
  local attempt result=""
  for attempt in {1..10}; do
    if result="$(curl --disable --noproxy '*' --silent --show-error --connect-timeout 2 --max-time 3 --output /dev/null \
      --resolve "$SERVER_NAME:443:127.0.0.1" "https://$SERVER_NAME/" 2>&1)"; then return 0; fi
    [[ "$attempt" != 1 ]] || log '等待 nginx 新证书生效，正在重试本机 HTTPS 校验…'
    [[ "$attempt" = 10 ]] || sleep 1
  done
  printf '%s\n[MonoFlow] 本机 HTTPS 校验连续失败：%s:443 → 127.0.0.1；已排除 curl 配置和代理。请核对 nginx 实际加载的证书及错误日志。\n' "$result" "$SERVER_NAME" >&2
  return 1
}
# Subshell keeps rollback state alive until EXIT, including on interrupted commands.
configure_existing_acme() (
  [[ -r "$CONFIG/server-name" && -r "$CONFIG/tls-paths" ]] || fail '缺少已有站点的域名或证书路径记录，请先完成首次部署。'
  SERVER_NAME="$(cat "$CONFIG/server-name")"
  [[ -z "${MONOFLOW_SERVER_NAME:-}" || "$MONOFLOW_SERVER_NAME" = "$SERVER_NAME" ]] || fail '已有站点不能通过证书命令更换域名。'
  validate_acme_request
  [[ ! -e "$RECOVERY/maintenance.json" && ! -e /var/www/monoflow-maintenance/enabled ]] || fail '请等待恢复维护结束后再配置证书。'
  systemctl is-active --quiet nginx || fail '请先启动 nginx。'
  nginx -t
  CERT=""; KEY=""
  { read -r CERT; read -r KEY; } < "$CONFIG/tls-paths"
  ACME_CERT="/etc/letsencrypt/live/$SERVER_NAME/fullchain.pem"
  ACME_KEY="/etc/letsencrypt/live/$SERVER_NAME/privkey.pem"
  # Only replace this project's original pair; externally managed paths stay with their owner.
  [[ ( "$CERT" = "$CONFIG/tls/fullchain.pem" && "$KEY" = "$CONFIG/tls/private.key" ) || ( "$CERT" = "$ACME_CERT" && "$KEY" = "$ACME_KEY" ) ]] || fail '当前使用外部证书路径，请由该证书的维护方切换；脚本不覆盖共享证书。'
  [[ -f "$CERT" && -f "$KEY" ]] || fail '当前证书文件不完整，请先修复 nginx 的证书路径。'
  nginx -T 2>/dev/null | awk -v cert="$CERT;" -v key="$KEY;" '
    $1 == "ssl_certificate" && $2 == cert { c = 1 }
    $1 == "ssl_certificate_key" && $2 == key { k = 1 }
    END { exit !(c && k) }' || fail 'nginx 实际使用的证书路径与部署记录不符，请先核对配置。'
  request_acme_certificate
  openssl x509 -in "$ACME_CERT" -noout -checkend 0 >/dev/null && openssl x509 -in "$ACME_CERT" -noout -checkhost "$SERVER_NAME" >/dev/null || fail '签发证书无效或域名不匹配。'
  CERT_PUBLIC="$(openssl x509 -in "$ACME_CERT" -pubkey -noout | openssl pkey -pubin -outform DER | sha256sum)"
  KEY_PUBLIC="$(openssl pkey -in "$ACME_KEY" -pubout -outform DER -passin pass: | sha256sum)"
  [[ "$CERT_PUBLIC" = "$KEY_PUBLIC" ]] || fail '签发证书与私钥不匹配。'
  enable_acme_renewal
  certbot renew --cert-name "$SERVER_NAME" --dry-run --non-interactive || fail '续期演练失败，尚未切换原证书。'
  backup="$(mktemp -d "$CONFIG/tls-switch.XXXXXX")"
  switched=0
  cleanup_tls() {
    local code=$?
    trap - EXIT
    if [[ "$code" != 0 && "$switched" = 1 ]]; then
      if cp -a --remove-destination "$backup/cert" "$CERT" && cp -a --remove-destination "$backup/key" "$KEY" && nginx -t && systemctl reload nginx; then
        printf '[MonoFlow] 证书切换失败，已恢复原证书。\n' >&2
      else
        printf '[MonoFlow] 原证书恢复失败，请使用备份人工恢复：%s\n' "$backup" >&2
        exit 1
      fi
    fi
    rm -rf -- "$backup"
    exit "$code"
  }
  trap cleanup_tls EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  if [[ "$CERT" != "$ACME_CERT" ]]; then
    cp -a "$CERT" "$backup/cert"
    cp -a "$KEY" "$backup/key"
    ln -s "$ACME_CERT" "$backup/new-cert"
    ln -s "$ACME_KEY" "$backup/new-key"
    switched=1
    mv -Tf "$backup/new-cert" "$CERT"
    mv -Tf "$backup/new-key" "$KEY"
  fi
  nginx -t && systemctl reload nginx || fail 'nginx 无法加载新证书。'
  verify_acme_https || fail '新证书的 HTTPS 信任验证失败。'
  printf 'acme\n' > "$CONFIG/tls-mode"
  log "HTTPS 证书及自动续期已配置：https://$SERVER_NAME/"
)
# END acme helpers
if [[ "$TLS_ONLY" = 1 ]]; then
  [[ $EUID -eq 0 ]] || fail '配置证书需要 sudo 或 root。'
  [[ -d /run/systemd/system && -d "$CONFIG" ]] || fail '请在已部署 MonoFlow 的 systemd 主机上运行。'
  exec 9>"$CONFIG/deploy.lock"
  flock -n 9 || fail '另一部署或证书配置正在运行。'
  configure_existing_acme
  exit 0
fi
PG_PORT="${MONOFLOW_PG_PORT:-5432}"
# Read the package listener; an existing installation must keep its recorded port.
APP_PORT=""
if [[ -r "$PACKAGE/app/appsettings.json" ]]; then
  APP_URL="$(sed -n 's/.*"Urls"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$PACKAGE/app/appsettings.json" | head -1)"
  APP_PORT="${APP_URL##*:}"
  APP_PORT="${APP_PORT%%/*}"
fi
if [[ -r "$CONFIG/ports" ]]; then
  read -r SAVED_PG_PORT _ < "$CONFIG/ports"
  PG_PORT="${MONOFLOW_PG_PORT:-$SAVED_PG_PORT}"
fi
[[ "$PG_PORT" =~ ^[1-9][0-9]{3,4}$ && "$PG_PORT" -ge 1024 && "$PG_PORT" -le 65535 ]] || fail '数据库端口无效。'
[[ -n "$APP_PORT" ]] || fail "发布包 appsettings.json 未提供可用 Urls；应用端口只从该键读取（例：\"Urls\": \"http://127.0.0.1:5199\"）。"
[[ "$APP_PORT" =~ ^[1-9][0-9]{3,4}$ && "$APP_PORT" -ge 1024 && "$APP_PORT" -le 65535 && "$APP_PORT" != "$PG_PORT" ]] || fail "appsettings.json 的 Urls 端口无效：${APP_PORT}。"
PG_PREFIX="$ROOT/postgresql-18"
PG_PACKAGE_PREFIX=/usr/pgsql-18
PG_PACKAGE_SHARE=/usr/pgsql-18/share
if [[ "$PKG" = apt ]]; then PG_PACKAGE_PREFIX=/usr/lib/postgresql/18; PG_PACKAGE_SHARE=/usr/share/postgresql/18; fi
PG_RUN="$DATA/pg-run"
PG_DATA="$DATA/postgresql-18"
APP_USER=monoflow
PG_USER=monoflowpg
if [[ "$CHECK" = 1 ]]; then
  log "系统：${PRETTY_NAME:-$ID} / $(uname -m) / 包管理器：${PKG:-未识别（--check 不安装依赖）}"
  printf '应用端口：%s（取自发布包 appsettings.json 的 Urls）；专用 PostgreSQL 端口：%s\n' "$APP_PORT" "$PG_PORT"
  printf 'TLS 模式：%s\n' "${TLS_MODE:-self-signed（默认）}"
  for cmd in systemctl curl openssl nginx flock ss; do printf '%s: ' "$cmd"; command -v "$cmd" || printf '缺失\n'; done
  if [[ -n "$PKG" ]]; then printf '%s: ' "$PKG"; command -v "$PKG" || printf '缺失\n'; fi
  printf 'certbot: '; command -v certbot || printf '未安装（--tls acme 需要）\n'
  if has_aspnetcore8 "$RUNTIME"; then log ".NET 运行时：复用已安装的专用副本 $RUNTIME"
  elif [[ -n "${MONOFLOW_DOTNET:-}" ]]; then log ".NET 运行时：按 MONOFLOW_DOTNET 使用 ${MONOFLOW_DOTNET}（须含 ASP.NET Core 8，否则部署会停止）"
  elif has_aspnetcore8 "$(system_dotnet)"; then log ".NET 运行时：复用系统 dotnet $(system_dotnet)，不再下载专用副本"
  else log ".NET 运行时：未找到 ASP.NET Core 8，部署时会下载专用副本到 $ROOT/dotnet8"; fi
  [[ -r "$CONFIG/dotnet" ]] && printf '部署记录使用的运行时：%s\n' "$(cat "$CONFIG/dotnet")"
  if [[ -x "$PG_PREFIX/bin/psql" ]]; then "$PG_PREFIX/bin/psql" --version; else printf '尚未配置 MonoFlow PostgreSQL 18；部署将安装签名软件包，无需编译。\n'; fi
  if command -v psql >/dev/null && [[ "$(command -v psql)" != "$PG_PREFIX/bin/psql" ]]; then log '已有 PostgreSQL 客户端（只检测，不接管）'; psql --version || true; fi
  for unit in monoflow-postgresql monoflow nginx caddy; do printf '%s: ' "$unit"; systemctl is-active "$unit" || true; done
  if command -v ss >/dev/null; then
    for port in "$PG_PORT" "$APP_PORT" 80 443; do ss -H -ltn "sport = :$port"; done
  fi
  [[ ! -f "$PACKAGE/release.json" ]] || verify_package
  exit 0
fi
[[ $EUID -eq 0 ]] || fail '请使用 sudo 或 root 执行部署；--check 不会修改系统。'
[[ -d /run/systemd/system ]] || fail '需要运行 systemd 的 ECS 主机。'
command -v "$PKG" >/dev/null || fail "缺少 ${PKG}，不能安装本机环境依赖。"
command -v flock >/dev/null || fail '缺少 flock，请先安装 util-linux。'
verify_package
# Old packages can still be inspected, but their recovery binary does not understand Deployment__Root.
grep -q '"schema":6' "$PACKAGE/release.json" || fail '安装或更新请使用新版完整发布包（schema 6），不能把新版脚本与旧版程序混用。'
VERSION="$(sed -n 's/.*"version":"\([0-9]*\)".*/\1/p' "$PACKAGE/release.json")"
[[ "$VERSION" =~ ^[0-9]{14}$ ]] || fail '发布版本标识无效。'
monoflow_check_owner
[[ "$ROOT" = /opt/monoflow || ! -d /etc/monoflow ]] || fail '检测到旧部署配置 /etc/monoflow。请先按 scripts/LAYOUT.md 迁移，不能直接建立第二套数据库。'
for directory in "$DATA" "$CONFIG" "$ROOT/backups" "$ROOT/scripts" "$ROOT/app"; do
  [[ ! -L "$directory" ]] || fail "安装目录不能使用软链接：$directory"
done
[[ "$LEGACY" = 1 || ! -f "$CONFIG/installed-release.json" || ! -f "$APP/MonoFlow.Web.dll" || "$PACKAGE" != "$ROOT" ]] || fail '不能覆盖运行目录升级；请使用 manage-linux.sh update --package 新包目录。'
mkdir -p "$ROOT/downloads" "$DATA" "$CONFIG"
if [[ "$LEGACY" = 1 ]]; then mkdir -p "$ROOT/releases"; chmod 755 "$ROOT" "$ROOT/releases"; fi
chown root:root "$CONFIG"
chmod 700 "$CONFIG"
# The interim layout kept the production JSON under config; keep it readable until the
# old app is replaced. New installs store it beside appsettings.json.
if [[ -f "$CONFIG/appsettings.Production.json" ]]; then
  chown root:monoflow "$CONFIG"
  chmod 750 "$CONFIG"
fi
chmod 711 "$DATA"
exec 9>"$CONFIG/deploy.lock"
flock -n 9 || fail '另一部署正在运行。'
KEEP_NGINX=0
[[ ! -f "$CONFIG/monoflow.env" && ! -f /etc/nginx/conf.d/monoflow.conf ]] || KEEP_NGINX=1
[[ ! -e "$RECOVERY/maintenance.json" && ! -e /var/www/monoflow-maintenance/enabled ]] || fail '服务器仍在恢复维护中，请先处理恢复任务，再升级程序。'
SERVER_NAME="${MONOFLOW_SERVER_NAME:-}"
if [[ -z "$SERVER_NAME" && -r "$CONFIG/server-name" ]]; then SERVER_NAME="$(cat "$CONFIG/server-name")"; fi
if [[ -z "$SERVER_NAME" && -t 0 ]]; then read -r -p '访问域名或公网 IPv4（不含 https:// 和端口）：' SERVER_NAME; fi
[[ "$SERVER_NAME" =~ ^[A-Za-z0-9][A-Za-z0-9.-]*[A-Za-z0-9]$ && "$SERVER_NAME" != *..* ]] || fail '请提供有效域名或公网 IPv4：MONOFLOW_SERVER_NAME=example.com。'
if [[ -r "$CONFIG/server-name" && "$SERVER_NAME" != "$(cat "$CONFIG/server-name")" ]]; then fail '域名与现有安装不同；请先核对 AllowedHosts、证书及 nginx 配置后再变更。'; fi
# Existing installation chooses the database port once; upgrades cannot silently change a running database.
if [[ -f "$CONFIG/ports" ]]; then
  read -r SAVED_PG_PORT SAVED_APP_PORT < "$CONFIG/ports"
  [[ "$PG_PORT" = "$SAVED_PG_PORT" ]] || fail "数据库端口与已有安装不一致，请按 $CONFIG/ports 设置 MONOFLOW_PG_PORT。"
  [[ "$APP_PORT" = "$SAVED_APP_PORT" ]] || fail "已有站点保持端口 $SAVED_APP_PORT；请使用相同 Urls 重新发布，本次不修改 nginx。"
fi
log "安装系统依赖（${PKG}，仅新增依赖，不执行系统全量升级）…"
NGINX_PACKAGE=""
[[ "$KEEP_NGINX" = 1 ]] || NGINX_PACKAGE=nginx
if [[ "$PKG" = apt ]]; then
  export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l
  apt-get update -qq
  apt-get install -y -qq --no-install-recommends curl ca-certificates tar gzip openssl libicu74 zlib1g libgomp1 libatomic1 fontconfig libfreetype6 ${NGINX_PACKAGE:+nginx} util-linux iproute2
else
  dnf install -y curl ca-certificates tar gzip openssl libicu krb5-libs zlib libstdc++ libgomp libatomic fontconfig freetype ${NGINX_PACKAGE:+nginx} util-linux iproute
fi
if ss -H -ltn "sport = :$APP_PORT" | grep . >/dev/null; then
  APP_PID="$(systemctl show monoflow --property=MainPID --value)"
  [[ "$APP_PID" =~ ^[1-9][0-9]*$ ]] && ss -H -ltnp "sport = :$APP_PORT" | grep "pid=$APP_PID," >/dev/null || fail "应用端口 $APP_PORT 被其他进程使用；请修改发布包 appsettings.json 的 Urls 后重新发布。"
fi
for port in 80 443; do
  if ss -H -ltn "sport = :$port" | grep . >/dev/null; then
    systemctl is-active --quiet nginx || fail "端口 $port 已被其他 Web 服务使用，请先安排 nginx 访问入口。"
  fi
done
getent passwd "$APP_USER" >/dev/null || useradd --system --user-group --home-dir "$DATA" --shell /sbin/nologin "$APP_USER"
getent passwd "$PG_USER" >/dev/null || useradd --system --user-group --home-dir "$PG_DATA" --shell /sbin/nologin "$PG_USER"
for account in "$APP_USER" "$PG_USER"; do
  getent group "$account" >/dev/null || fail "已有账号 $account 缺少同名服务组，请先核对账号配置。"
  ACCOUNT_SHELL="$(getent passwd "$account" | cut -d: -f7)"
  [[ "$ACCOUNT_SHELL" = */nologin || "$ACCOUNT_SHELL" = /bin/false ]] || fail "已有账号 $account 可交互登录，请为本项目使用专用服务账号。"
done
if [[ "$LEGACY" = 0 ]]; then
  chown root:"$APP_USER" "$ROOT"; chmod 750 "$ROOT"
  usermod -a -G "$APP_USER" "$PG_USER"
  install -d -m 711 -o root -g root "$ROOT/backups"
fi
mkdir -p "$DATA/files" "$DATA/keys/cookies" "$DATA/keys/models" "$DATA/models" "$PG_RUN"
chown "$APP_USER:$APP_USER" "$DATA/files" "$DATA/models"
if [[ "$LEGACY" = 0 ]]; then chown root:root "$DATA"; else chown "$APP_USER:$APP_USER" "$DATA"; fi
chown -R "$APP_USER:$APP_USER" "$DATA/keys"
chmod 700 "$DATA/keys" "$DATA/keys/cookies" "$DATA/keys/models"
monoflow_prepare_backup_directory "$BACKUPS"
chown "$PG_USER:$PG_USER" "$PG_RUN"; chmod 755 "$PG_RUN"
download() { curl --http1.1 --fail --location --retry 3 --connect-timeout 20 --max-time 900 "$1" --output "$2"; }

if has_aspnetcore8 "$RUNTIME"; then
  log "复用已安装的专用 ASP.NET Core 8 Runtime：$RUNTIME"
elif [[ -n "${MONOFLOW_DOTNET:-}" ]]; then
  [[ -x "${MONOFLOW_DOTNET:-}" ]] || fail "MONOFLOW_DOTNET 不可执行：$MONOFLOW_DOTNET"
  RUNTIME="$MONOFLOW_DOTNET"
  has_aspnetcore8 "$RUNTIME" || fail "$RUNTIME 里没有 Microsoft.AspNetCore.App 8.x；请取消 MONOFLOW_DOTNET 以自动安装专用副本。"
  log "按 MONOFLOW_DOTNET 使用 $RUNTIME"
elif has_aspnetcore8 "$(system_dotnet)"; then
  RUNTIME="$(system_dotnet)"
  log "复用系统 dotnet：${RUNTIME}，不下载专用副本（发行版升级可能替换它，status 会显示实际使用的运行时）"
else
  log '安装专用 ASP.NET Core 8 Runtime（不安装 SDK，不替换其他 dotnet）…'
  download "https://dot.net/v1/dotnet-install.sh" "$ROOT/downloads/dotnet-install.sh"
  bash "$ROOT/downloads/dotnet-install.sh" --channel 8.0 --runtime aspnetcore --architecture x64 --os linux --install-dir "$ROOT/dotnet8" --no-path
fi
[[ -d "$ROOT/dotnet8" ]] && chmod -R a+rX "$ROOT/dotnet8"
has_aspnetcore8 "$RUNTIME" || fail 'ASP.NET Core 8 Runtime 检查失败。'
DOTNET_HOME="$(dirname "$(readlink -f "$RUNTIME")")"
# 备份、恢复、状态页和 systemd 单元都读这一份记录，不再各自硬编码 $ROOT/dotnet8。
printf '%s\n' "$RUNTIME" > "$CONFIG/dotnet"
write_nginx_conf() {
  local maintenance_html
  [[ -f "$PACKAGE/scripts/maintenance.html" ]] || fail '发布包缺少 maintenance.html，无法配置停服提示。'
  maintenance_html="$(tr -d '\r\n' < "$PACKAGE/scripts/maintenance.html")"
  [[ "$maintenance_html" != *"'"* && "$maintenance_html" != *'\'* && "$maintenance_html" != *'$'* ]] || fail '维护页不能包含 nginx 字符串转义字符或变量。'
  install -d -o root -g root -m 755 /var/www/monoflow-maintenance
  install -m 644 "$PACKAGE/scripts/maintenance.html" /var/www/monoflow-maintenance/maintenance.html
  cat > /etc/nginx/conf.d/monoflow.conf <<EOF
map \$http_upgrade \$monoflow_connection_upgrade { default upgrade; '' close; }
# 登录接口的粗粒度防洪：阈值刻意高于应用内的每 IP 20 次/分钟，所以人工输错密码仍先由应用给出友好提示，
# nginx 只拦下绕过应用的脚本洪水；\$server_name 那条是全实例共享额度，用于抵挡分散在多 IP 的撞库。
limit_req_zone \$binary_remote_addr zone=monoflow_login_ip:1m rate=30r/m;
limit_req_zone \$server_name zone=monoflow_login_all:1m rate=5r/s;
server { listen 80; server_name $SERVER_NAME; return 301 https://\$host\$request_uri; }
server {
  listen 443 ssl;
  server_name $SERVER_NAME;
  ssl_certificate $CERT;
  ssl_certificate_key $KEY;
  ssl_protocols TLSv1.2 TLSv1.3;
  client_max_body_size 50m;
  limit_req_status 429;
  server_tokens off;
  open_file_cache off;
  proxy_intercept_errors on;
  error_page 502 503 504 =503 @monoflow_unavailable;
  location @monoflow_unavailable {
    default_type text/html;
    charset utf-8;
    add_header Retry-After 60 always;
    add_header Cache-Control "no-store, max-age=0" always;
    add_header X-Content-Type-Options nosniff always;
    add_header X-MonoFlow-Status unavailable always;
    return 503 '$maintenance_html';
  }
  location = /auth/login {
    limit_req zone=monoflow_login_ip burst=20 nodelay;
    limit_req zone=monoflow_login_all burst=15 nodelay;
    proxy_pass http://127.0.0.1:$APP_PORT;
    proxy_set_header Host \$host;
    proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto \$scheme;
  }
  location ~ ^/health/(live|ready)\$ {
    allow 127.0.0.1;
    deny all;
    proxy_pass http://127.0.0.1:$APP_PORT;
    proxy_set_header Host \$host;
    proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto \$scheme;
  }
  location / {
    proxy_pass http://127.0.0.1:$APP_PORT;
    proxy_http_version 1.1;
    proxy_set_header Host \$host;
    proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto \$scheme;
    proxy_set_header Upgrade \$http_upgrade;
    proxy_set_header Connection \$monoflow_connection_upgrade;
    proxy_read_timeout 3600s;
    proxy_buffering off;
  }
}
EOF
}
if [[ "$KEEP_NGINX" = 1 ]]; then
  if [[ "$TLS_MODE" = acme ]]; then configure_existing_acme; fi
  MODE="$(cat "$CONFIG/tls-mode" 2>/dev/null || printf provided)"
  CERT=""; KEY=""
  if [[ -r "$CONFIG/tls-paths" ]]; then { read -r CERT; read -r KEY; } < "$CONFIG/tls-paths"; fi
  [[ "$TLS_MODE" = acme ]] || log '保留现有 nginx 配置、证书和监听端口，不执行重载。'
else
TLS_DIR="$CONFIG/tls"
mkdir -p "$TLS_DIR"
SAVED_CERT="$TLS_DIR/fullchain.pem"
SAVED_KEY="$TLS_DIR/private.key"
if [[ -r "$CONFIG/tls-paths" ]]; then
  { read -r SAVED_CERT; read -r SAVED_KEY; } < "$CONFIG/tls-paths"
fi
[[ -z "${MONOFLOW_TLS_CERT:-}" && -z "${MONOFLOW_TLS_KEY:-}" ]] || [[ -n "${MONOFLOW_TLS_CERT:-}" && -n "${MONOFLOW_TLS_KEY:-}" ]] || fail '正式证书和私钥路径须同时提供。'
CERT="${MONOFLOW_TLS_CERT:-$SAVED_CERT}"
KEY="${MONOFLOW_TLS_KEY:-$SAVED_KEY}"
[[ "$CERT" =~ ^/[A-Za-z0-9_./-]+$ && "$KEY" =~ ^/[A-Za-z0-9_./-]+$ ]] || fail '证书路径须为绝对路径，不含空格或控制字符。'
# acme survives upgrades: the certificate paths are decided by the mode, so a recorded Let's Encrypt install keeps using it.
ACME_CERT="/etc/letsencrypt/live/${SERVER_NAME}/fullchain.pem"
ACME_KEY="/etc/letsencrypt/live/${SERVER_NAME}/privkey.pem"
MODE="$TLS_MODE"
[[ -n "$MODE" ]] || MODE="$(cat "$CONFIG/tls-mode" 2>/dev/null || true)"
[[ -n "$MODE" ]] || MODE=self-signed
if [[ "$MODE" = acme ]]; then
  validate_acme_request
  CERT="$ACME_CERT"; KEY="$ACME_KEY"
fi
# 用 MONOFLOW_TLS_CERT 挂自备证书时模式仍是 self-signed，只是不生成；把它标成 provided，status 才能说清是谁的证书。
[[ "$MODE" = self-signed && -n "${MONOFLOW_TLS_CERT:-}" ]] && MODE=provided
if [[ "$MODE" = acme && ( ! -f "$CERT" || ! -f "$KEY" ) ]]; then
  # The nginx plugin answers the challenge through this server block, so a working listener must exist first.
  log '准备 HTTPS 接入：先用临时自签证书起 nginx，再申请 Let’s Encrypt 证书…'
  PROVISIONAL_CERT="$TLS_DIR/provisional-fullchain.pem"; PROVISIONAL_KEY="$TLS_DIR/provisional-key.pem"
  [[ -f "$PROVISIONAL_CERT" && -f "$PROVISIONAL_KEY" ]] && openssl x509 -in "$PROVISIONAL_CERT" -noout -checkend 86400 >/dev/null 2>&1 || openssl req -x509 -newkey rsa:3072 -sha256 -nodes -days 30 -keyout "$PROVISIONAL_KEY" -out "$PROVISIONAL_CERT" -subj "/CN=$SERVER_NAME" -addext "subjectAltName=DNS:$SERVER_NAME" >/dev/null 2>&1
  chmod 600 "$PROVISIONAL_KEY"
  CERT="$PROVISIONAL_CERT"; KEY="$PROVISIONAL_KEY"
  write_nginx_conf; nginx -t
  systemctl enable --now nginx; systemctl reload nginx
  request_acme_certificate
  CERT="$ACME_CERT"; KEY="$ACME_KEY"
  [[ -f "$CERT" && -f "$KEY" ]] || fail 'certbot 报告成功但未生成证书文件，请查看 /var/log/letsencrypt/。'
fi
if [[ ! -f "$CERT" || ! -f "$KEY" ]]; then
  [[ -z "${MONOFLOW_TLS_CERT:-}${MONOFLOW_TLS_KEY:-}" && ! -f "$CONFIG/tls-paths" ]] || fail '已配置的 HTTPS 证书或私钥不存在。'
  SAN="DNS:$SERVER_NAME"; [[ "$SERVER_NAME" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] && SAN="IP:$SERVER_NAME"
  log '未提供正式证书，创建本实例自签 HTTPS 证书（后续可换正式证书）…'
  CERT="$TLS_DIR/fullchain.pem"; KEY="$TLS_DIR/private.key"
  openssl req -x509 -newkey rsa:3072 -sha256 -nodes -days 365 -keyout "$KEY" -out "$CERT" -subj "/CN=$SERVER_NAME" -addext "subjectAltName=$SAN" >/dev/null 2>&1
  chmod 600 "$KEY"
fi
openssl x509 -in "$CERT" -noout -checkend 0 >/dev/null || fail 'HTTPS 证书不可读取或已过期。'
if [[ "$SERVER_NAME" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  openssl x509 -in "$CERT" -noout -checkip "$SERVER_NAME" >/dev/null || fail '证书不匹配公网 IP。'
else
  openssl x509 -in "$CERT" -noout -checkhost "$SERVER_NAME" >/dev/null || fail '证书不匹配访问域名。'
fi
CERT_PUBLIC="$(openssl x509 -in "$CERT" -pubkey -noout | openssl pkey -pubin -outform DER | sha256sum)"
KEY_PUBLIC="$(openssl pkey -in "$KEY" -pubout -outform DER -passin pass: | sha256sum)"
[[ "$CERT_PUBLIC" = "$KEY_PUBLIC" ]] || fail 'HTTPS 证书与私钥不匹配。'
if [[ "$MODE" = acme ]]; then
  install_certbot
  enable_acme_renewal
  certbot renew --cert-name "$SERVER_NAME" --dry-run --non-interactive || fail '续期演练失败，请修复后重试。'
fi
fi # KEEP_NGINX
install_postgres_rpms() {
  local key=/etc/pki/rpm-gpg/MONOFLOW-PGDG-RHEL repo=/etc/yum.repos.d/monoflow-pgdg.repo
  local mirror=https://download.postgresql.org/pub/repos/yum section package
  local missing=()
  # Reuse complete RPM installations; deploying the application never upgrades PostgreSQL.
  for package in postgresql18 postgresql18-server pgvector_18; do
    rpm -q "$package" >/dev/null 2>&1 || missing+=("$package")
  done
  [[ ${#missing[@]} -gt 0 ]] || return 0
  [[ "$ID" != alinux ]] || mirror=https://mirrors.aliyun.com/postgresql/repos/yum
  install -d -m 755 /etc/pki/rpm-gpg /etc/yum.repos.d
  download https://download.postgresql.org/pub/repos/yum/keys/PGDG-RPM-GPG-KEY-RHEL "$key.new" || fail '无法获取 PostgreSQL 仓库签名密钥，请检查网络。'
  chmod 644 "$key.new"; mv -f "$key.new" "$key"
  rpm --import "$key"
  : > "$repo"
  # Fixed EL versions avoid Alibaba's $releasever=3; module_hotfixes avoids changing other PG modules.
  for section in 18 common; do
    cat >> "$repo" <<EOF
[monoflow-pgdg-$section]
name=MonoFlow PostgreSQL $section (EL$PG_EL)
baseurl=$mirror/$section/redhat/rhel-$PG_EL-x86_64/
        https://download.postgresql.org/pub/repos/yum/$section/redhat/rhel-$PG_EL-x86_64/
enabled=0
gpgcheck=1
repo_gpgcheck=1
gpgkey=file://$key
module_hotfixes=1
skip_if_unavailable=0

EOF
  done
  chmod 644 "$repo"
  log "安装 PostgreSQL 18 与 pgvector 二进制包（EL${PG_EL}）…"
  dnf install -y --disablerepo='pgdg*' --enablerepo=monoflow-pgdg-18,monoflow-pgdg-common --setopt=install_weak_deps=False "${missing[@]}"
}
install_postgres_debs() (
  # The subshell restores the host's package policy and cluster defaults on success or failure.
  # Keep these in the subshell: function-local variables can disappear before an EXIT trap runs.
  policy=/usr/sbin/policy-rc.d; create=/etc/postgresql-common/createcluster.conf
  key=/usr/share/keyrings/monoflow-pgdg.asc; repo=/etc/apt/sources.list.d/monoflow-pgdg.sources
  missing=(); had_policy=0; saved_create=0
  for package in postgresql-18 postgresql-client-18 postgresql-18-pgvector; do
    [[ "$(dpkg-query -W -f='${Status}' "$package" 2>/dev/null || true)" = 'install ok installed' ]] || missing+=("$package")
  done
  [[ ${#missing[@]} -gt 0 ]] || return 0
  # Reuse configured sources to avoid duplicate PGDG entries with conflicting Signed-By paths.
  pg_source_ready=1
  for package in postgresql-18 postgresql-client-18 postgresql-18-pgvector; do
    apt-cache show "$package" >/dev/null 2>&1 || pg_source_ready=0
  done
  if [[ "$pg_source_ready" = 0 ]]; then
    install -d -m 755 /usr/share/keyrings /etc/apt/sources.list.d
    download https://www.postgresql.org/media/keys/ACCC4CF8.asc "$key.new" || fail '无法获取 PostgreSQL 仓库签名密钥，请检查网络。'
    chmod 644 "$key.new"; mv -f "$key.new" "$key"
    cat > "$repo" <<EOF
Types: deb
URIs: https://apt.postgresql.org/pub/repos/apt
Suites: noble-pgdg
Architectures: amd64
Components: main
Signed-By: $key
EOF
    chmod 644 "$repo"
  fi
  apt-get update -qq
  temporary="$(mktemp -d "$CONFIG/.postgres-packages.XXXXXX")"
  if [[ -e "$policy" || -L "$policy" ]]; then cp -a "$policy" "$temporary/policy.before"; had_policy=1; fi
  restore_package_policy() {
    local code=$? cleanup_failed=0
    trap - EXIT
    if [[ "$saved_create" = 1 ]]; then mv -f "$temporary/create.before" "$create" || cleanup_failed=1; fi
    if [[ "$had_policy" = 1 ]]; then mv -f "$temporary/policy.before" "$policy" || cleanup_failed=1; else rm -f "$policy" || cleanup_failed=1; fi
    rm -f "$temporary/policy.new" "$temporary/create.new" || cleanup_failed=1
    rmdir "$temporary" || cleanup_failed=1
    if [[ "$cleanup_failed" = 1 ]]; then
      printf '软件包临时配置未能完全恢复，请检查 %s 中的原文件。\n' "$temporary" >&2
      [[ "$code" != 0 ]] || code=1
    fi
    exit "$code"
  }
  trap restore_package_policy EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  printf '#!/bin/sh\nexit 101\n' > "$temporary/policy.new"
  chmod 755 "$temporary/policy.new"; mv -f "$temporary/policy.new" "$policy"
  export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l
  apt-get install -y --no-install-recommends postgresql-common
  [[ -f "$create" ]] || fail '缺少 PostgreSQL 集群配置，未安装数据库服务程序。'
  cp -a "$create" "$temporary/create.before"; saved_create=1
  cat "$create" > "$temporary/create.new"
  printf '\ncreate_main_cluster = false\n' >> "$temporary/create.new"
  chmod 644 "$temporary/create.new"; mv -f "$temporary/create.new" "$create"
  log '安装 PostgreSQL 18 与 pgvector 二进制包（Ubuntu 24.04）…'
  apt-get install -y --no-upgrade --no-install-recommends "${missing[@]}"
)
configure_postgres_program() {
  [[ ! -f "$PG_DATA/PG_VERSION" || "$(cat "$PG_DATA/PG_VERSION")" = 18 ]] || fail '已有数据库不是 PostgreSQL 18，不自动切换主版本。'
  if [[ -L "$PG_PREFIX" ]]; then
    [[ "$(readlink "$PG_PREFIX")" = "$PG_PACKAGE_PREFIX" ]] || fail 'PostgreSQL 程序链接指向未知位置，请先核对。'
  elif [[ -e "$PG_PREFIX" ]]; then
    # Existing source installations stay on their own binaries; never overlay RPM extensions onto them.
    [[ -x "$PG_PREFIX/bin/postgres" && -r "$PG_PREFIX/share/extension/vector.control" && -x "$PG_PREFIX/bin/pg_config" ]] || fail '原 PostgreSQL 安装不完整，请先修复或用备份迁移到新安装；不会覆盖原目录。'
    PG_LIBRARY_DIR="$("$PG_PREFIX/bin/pg_config" --pkglibdir)"
    PG_SHARE="$PG_PREFIX/share"
    log '复用已有 PostgreSQL 与 pgvector，不下载、不编译、不替换。'
    return 0
  fi
  if [[ "$PKG" = apt ]]; then install_postgres_debs; else install_postgres_rpms; fi
  [[ -x "$PG_PACKAGE_PREFIX/bin/postgres" && -r "$PG_PACKAGE_SHARE/extension/vector.control" && -r "$PG_PACKAGE_PREFIX/lib/vector.so" ]] || fail 'PostgreSQL 或 pgvector 二进制包不完整，请检查软件包安装。'
  # Preserve the path already used by systemd, backups, recovery and stored environment files.
  [[ -L "$PG_PREFIX" ]] || ln -s "$PG_PACKAGE_PREFIX" "$PG_PREFIX"
  PG_LIBRARY_DIR="$PG_PACKAGE_PREFIX/lib"; PG_SHARE="$PG_PACKAGE_SHARE"
}
configure_postgres_selinux() {
  [[ "$PKG" = dnf ]] && command -v getenforce >/dev/null && [[ "$(getenforce)" != Disabled ]] || return 0
  command -v semanage >/dev/null || dnf install -y policycoreutils-python-utils
  # Packaged PostgreSQL uses the system policy; label only this instance's data and socket.
  semanage fcontext -a -t postgresql_db_t "$PG_DATA(/.*)?" 2>/dev/null || semanage fcontext -m -t postgresql_db_t "$PG_DATA(/.*)?"
  semanage fcontext -a -t postgresql_var_run_t "$PG_RUN(/.*)?" 2>/dev/null || semanage fcontext -m -t postgresql_var_run_t "$PG_RUN(/.*)?"
  restorecon -R "$PG_DATA" "$PG_RUN"
  local ports
  ports="$(semanage port -l)"
  if ! awk -v port="$PG_PORT" '
    $1 == "postgresql_port_t" && $2 == "tcp" {
      for (i=3; i<=NF; i++) {
        gsub(/,/, "", $i); n=split($i, range, "-")
        if ((n==1 && port==$i) || (n==2 && port>=range[1] && port<=range[2])) found=1
      }
    }
    END { exit !found }
  ' <<< "$ports"; then
    semanage port -a -t postgresql_port_t -p tcp "$PG_PORT" || fail "SELinux 未允许数据库端口 ${PG_PORT}，请核对已有端口标签；不会覆盖其他服务的端口标签。"
  fi
}
configure_postgres_program
"$PG_PREFIX/bin/postgres" --version | grep 'PostgreSQL) 18\.' >/dev/null || fail '专用 PostgreSQL 主版本不是 18，不执行自动跨主版本升级。'
export PATH="$PG_PREFIX/bin:/usr/sbin:/usr/bin:/bin"
[[ -r "$PG_SHARE/extension/vector.control" && -f "$PG_LIBRARY_DIR/vector.so" ]] || fail 'pgvector 控制文件或动态库安装不完整。'
log '核对程序及 PostgreSQL 扩展的原生库依赖…'
for library in "$RUNTIME" "$PG_PREFIX/bin/postgres" "$PG_LIBRARY_DIR/vector.so" "$PACKAGE"/app/*.so; do
  [[ -f "$library" ]] || continue
  DEPENDENCIES="$(ldd "$library" 2>&1)" || fail "原生库依赖检查失败：$library"
  [[ "$DEPENDENCIES" != *'not found'* ]] || { printf '%s\n' "$DEPENDENCIES" >&2; fail "缺少原生库依赖：$library"; }
done
if [[ ! -f "$PG_DATA/PG_VERSION" ]]; then
  if ss -H -ltn "sport = :$PG_PORT" | grep . >/dev/null; then fail "端口 $PG_PORT 已被其他服务使用；可改 MONOFLOW_PG_PORT=5433。"; fi
  [[ ! -d "$PG_DATA" ]] || [[ -z "$(ls -A "$PG_DATA")" ]] || fail '数据库目录非空且没有 PG_VERSION，不执行 initdb。'
  install -d -o "$PG_USER" -g "$PG_USER" -m 700 "$PG_DATA"
  configure_postgres_selinux
  runuser -u "$PG_USER" -- "$PG_PREFIX/bin/initdb" -D "$PG_DATA" -U "$PG_USER" --encoding=UTF8 --locale=C.UTF-8 --auth-local=peer --auth-host=scram-sha-256
  cat >> "$PG_DATA/postgresql.conf" <<EOF
listen_addresses = '127.0.0.1'
port = $PG_PORT
unix_socket_directories = '$PG_RUN'
password_encryption = 'scram-sha-256'
EOF
else
  configure_postgres_selinux
fi
[[ "$(cat "$PG_DATA/PG_VERSION")" = 18 ]] || fail '已有数据不是 PostgreSQL 18，不执行覆盖或跨版本初始化。'
cat > /etc/systemd/system/monoflow-postgresql.service <<EOF
[Unit]
Description=MonoFlow private PostgreSQL 18
After=network.target
[Service]
Type=simple
User=$PG_USER
Group=$PG_USER
ExecStart=$PG_PREFIX/bin/postgres -D $PG_DATA
ExecReload=/bin/kill -HUP \$MAINPID
KillSignal=SIGINT
TimeoutStopSec=120
Restart=on-failure
RestartSec=5
[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload; systemctl enable --now monoflow-postgresql
for attempt in {1..30}; do "$PG_PREFIX/bin/pg_isready" -h "$PG_RUN" -p "$PG_PORT" >/dev/null && break; sleep 1; done
"$PG_PREFIX/bin/pg_isready" -h "$PG_RUN" -p "$PG_PORT" >/dev/null || fail 'PostgreSQL 未就绪，查看 journalctl -u monoflow-postgresql。'
psql_admin() { runuser -u "$PG_USER" -- "$PG_PREFIX/bin/psql" -X -v ON_ERROR_STOP=1 -h "$PG_RUN" -p "$PG_PORT" -d "${1:-postgres}"; }
# Identifiers are fixed; no interpolated password or browser-supplied SQL.
psql_admin <<'SQL'
SELECT 'CREATE ROLE monoflow LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION' WHERE NOT EXISTS(SELECT 1 FROM pg_roles WHERE rolname='monoflow') \gexec
DO $$ BEGIN IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname='monoflow' AND (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication)) THEN RAISE EXCEPTION 'monoflow role must not be privileged'; END IF; END $$;
SELECT 'CREATE DATABASE monoflow OWNER monoflow' WHERE NOT EXISTS(SELECT 1 FROM pg_database WHERE datname='monoflow') \gexec
SQL
psql_admin monoflow <<'SQL'
CREATE EXTENSION IF NOT EXISTS vector;
SQL
log '核对应用连接（Unix socket + peer，运行账号不是数据库超级用户）…'
runuser -u "$APP_USER" -- psql -X -v ON_ERROR_STOP=1 -h "$PG_RUN" -p "$PG_PORT" -d monoflow -c 'SELECT current_user,version();'
EXISTING_USERS="$(psql_admin monoflow <<'SQL'
\t on
SELECT CASE WHEN to_regclass('public.users') IS NULL THEN $$SELECT 'new'$$ ELSE $$SELECT CASE WHEN count(*)=0 THEN 'new' ELSE 'existing' END FROM users$$ END \gexec
SQL
)"
NEW_INSTALL=0
if [[ "$EXISTING_USERS" = *new* ]]; then
  NEW_INSTALL=1
  ADMIN_LOGIN="${MONOFLOW_ADMIN_LOGIN:-admin}"
  ADMIN_PASSWORD="${MONOFLOW_ADMIN_PASSWORD:-}"
  if [[ -z "$ADMIN_PASSWORD" && -t 0 ]]; then read -r -s -p '初始管理员密码（12–128 位）：' ADMIN_PASSWORD; printf '\n'; fi
  [[ ${#ADMIN_PASSWORD} -ge 12 && ${#ADMIN_PASSWORD} -le 128 && "$ADMIN_PASSWORD" != *$'\n'* && "$ADMIN_PASSWORD" != *$'\r'* ]] || fail '首次部署须提供 12–128 位管理员密码；不会生成默认密码。'
  [[ "$ADMIN_LOGIN" =~ ^[A-Za-z0-9_.-]{1,60}$ ]] || fail '管理员账号格式无效。'
fi
# Preserve original env on upgrades. Controlled paths are stable outside releases.
if [[ ! -f "$CONFIG/monoflow.env" ]]; then
  cat > "$CONFIG/monoflow.env" <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_HTTPS_PORT=443
DOTNET_ROOT=$DOTNET_HOME
PATH=$PG_PREFIX/bin:/usr/bin:/bin
ConnectionStrings__MonoFlow="Host=$PG_RUN;Port=$PG_PORT;Database=monoflow;Username=monoflow"
Storage__Root=$DATA/files
Security__CookieKeyRing=$DATA/keys/cookies
Security__ModelKeyRing=$DATA/keys/models
Backup__Directory=$BACKUPS
AllowedHosts="$SERVER_NAME;localhost;127.0.0.1"
EOF
  chmod 600 "$CONFIG/monoflow.env"
fi
# Only normalize new installations; retain an existing site's listener environment.
if [[ "$KEEP_NGINX" = 0 ]] && grep -q '^ASPNETCORE_URLS=' "$CONFIG/monoflow.env"; then
  sed -i '/^ASPNETCORE_URLS=/d' "$CONFIG/monoflow.env"
  log '已从 monoflow.env 移除 ASPNETCORE_URLS；应用端口以发布包 appsettings.json 的 Urls 为准。'
fi
if [[ "$LEGACY" = 0 ]]; then
  sed -i '/^Deployment__Root=/d' "$CONFIG/monoflow.env"
  printf 'Deployment__Root=%s\n' "$ROOT" >> "$CONFIG/monoflow.env"
fi
if [[ "$LEGACY" = 1 ]]; then
  RELEASE="$ROOT/releases/$VERSION"
  if [[ -e "$RELEASE" ]]; then
    [[ "$(readlink -f "$ROOT/current" 2>/dev/null || true)" != "$RELEASE" ]] || { verify_current_release; exit 0; }
    [[ ! -f "$RELEASE/release.json" ]] || cmp -s "$PACKAGE/release.json" "$RELEASE/release.json" || fail '已有相同编号的发布元数据不一致。'
  fi
  PREVIOUS="$(readlink -f "$ROOT/current" 2>/dev/null || true)"
else
  PREVIOUS=""
  if [[ -f "$CONFIG/installed-release.json" && -f "$APP/MonoFlow.Web.dll" ]]; then
    [[ "$PACKAGE" != "$ROOT" ]] || fail '升级请上传到单独的新包目录，再执行 manage-linux.sh update --package 新包目录；不能覆盖正在运行的 app。'
    PREVIOUS="$ROOT"
  fi
  RELEASE="$ROOT"
  [[ -z "$PREVIOUS" ]] || RELEASE="$ROOT/.upgrade-$VERSION"
  [[ "$RELEASE" = "$ROOT" || ! -e "$RELEASE" ]] || fail '上次升级暂存目录仍存在，请先检查并保留故障现场。'
fi
mkdir -p "$RELEASE/app"
if [[ "$PACKAGE" != "$RELEASE" ]]; then
  cp -a "$PACKAGE/app/." "$RELEASE/app/"
  cp "$PACKAGE/release.json" "$RELEASE/release.json"
fi
source "$(dirname "$0")/model-files.sh"
install_release_models "$PACKAGE" "${PREVIOUS:-$ROOT}" "$RELEASE" "$CONFIG/monoflow.env"
chown -R root:root "$RELEASE/app"
chmod -R a+rX,go-w "$RELEASE/app"
[[ "$RELEASE" = "$ROOT" ]] || chmod 755 "$RELEASE"
# The server-only JSON sits beside appsettings.json but is never in the package.
# Carry the current file into the new release before the app directory switches.
# config/ is only a fallback: uninstall parks it there for reinstall.
OLD_SERVER_JSON=""
if [[ "$NEW_INSTALL" = 0 ]]; then
  for candidate in "$APP/appsettings.Production.json" "$CONFIG/appsettings.Production.json"; do
    [[ -e "$candidate" ]] || continue
    [[ -f "$candidate" && ! -L "$candidate" ]] || fail "服务器生产配置必须是普通文件：$candidate"
    OLD_SERVER_JSON="$candidate"; break
  done
  if [[ -n "$OLD_SERVER_JSON" ]]; then
    if [[ "$OLD_SERVER_JSON" = "$RELEASE/app/appsettings.Production.json" ]]; then
      chown root:"$APP_USER" "$OLD_SERVER_JSON"; chmod 640 "$OLD_SERVER_JSON"
    else
      log '保留服务器生产配置到新版本 app/appsettings.Production.json…'
      install -o root -g "$APP_USER" -m 640 "$OLD_SERVER_JSON" "$RELEASE/app/appsettings.Production.json"
    fi
  fi
fi
# systemd-run reads root-owned EnvironmentFile without sourcing shell content.
run_app() {
  local dll="$1"; shift
  systemd-run --quiet --wait --pipe --collect --unit="monoflow-deploy-$RANDOM" -p "User=$APP_USER" -p "Group=$APP_USER" -p "WorkingDirectory=$(dirname "$dll")" -p "EnvironmentFile=$CONFIG/monoflow.env" "$RUNTIME" "$dll" "$@"
}
MIGRATED=0
STOPPED=0
ACTIVATED=0
JSON_STAGE=""

trap failed_deploy EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
if [[ "$NEW_INSTALL" = 1 ]]; then
  log '把数据库连接写入 app/appsettings.Production.json（环境文件不再保存连接）…'
  JSON_STAGE="$(mktemp -d "$CONFIG/.production-json.XXXXXXXX")"
  monoflow_export_production_json "$RUNTIME" "$RELEASE/app" "$JSON_STAGE"
  monoflow_apply_production_json "$JSON_STAGE" "$RELEASE/app" --apply --no-restart-hint
  rm -rf -- "$JSON_STAGE"; JSON_STAGE=""
fi
if systemctl is-active --quiet monoflow; then systemctl stop monoflow; STOPPED=1; fi
if [[ -n "$PREVIOUS" && "$NEW_INSTALL" = 0 ]]; then
  log '用旧版本程序创建一致备份，保留数据库、产品文件和密钥目录…'
  run_app "$PREVIOUS/app/MonoFlow.Web.dll" --backup
  KEY_BACKUP="$ARCHIVE/keys-before-$VERSION"
  install -d -o root -g root -m 700 "$ARCHIVE" "$KEY_BACKUP"
  cp -a "$DATA/keys/." "$KEY_BACKUP/"
  cp "$CONFIG/monoflow.env" "$KEY_BACKUP/monoflow.env"
  if [[ -n "$OLD_SERVER_JSON" ]]; then cp "$OLD_SERVER_JSON" "$KEY_BACKUP/appsettings.Production.json"; fi
  chmod -R go-rwx "$KEY_BACKUP"
fi
log '执行 DbUp 迁移（失败则停止，不初始化已有账号）…'
MIGRATED=1 # an error can occur after SQL commit; never assume the old app is safe to restart.
run_app "$RELEASE/app/MonoFlow.Web.dll" --migrate
if [[ "$NEW_INSTALL" = 1 ]]; then
  log '初始化首个管理员…'
  # Secrets are read from a root-only temporary environment file, never process arguments.
  BOOTSTRAP_ENV="$(mktemp "$CONFIG/bootstrap.XXXXXX.env")"
  cp "$CONFIG/monoflow.env" "$BOOTSTRAP_ENV"
  escape_env() { local value="$1"; value="${value//\\/\\\\}"; value="${value//\"/\\\"}"; printf '%s' "$value"; }
  printf 'MONOFLOW_ADMIN_LOGIN="%s"\nMONOFLOW_ADMIN_PASSWORD="%s"\n' "$(escape_env "$ADMIN_LOGIN")" "$(escape_env "$ADMIN_PASSWORD")" >> "$BOOTSTRAP_ENV"
  systemd-run --quiet --wait --pipe --collect --unit="monoflow-bootstrap-$RANDOM" -p "User=$APP_USER" -p "WorkingDirectory=$RELEASE/app" -p "EnvironmentFile=$BOOTSTRAP_ENV" "$RUNTIME" "$RELEASE/app/MonoFlow.Web.dll" --bootstrap
  rm -f -- "$BOOTSTRAP_ENV"; BOOTSTRAP_ENV=""
  unset ADMIN_PASSWORD MONOFLOW_ADMIN_PASSWORD
fi
if [[ "$LEGACY" = 1 ]]; then
  [[ ! -e "$ROOT/current.next" || -L "$ROOT/current.next" ]] || fail 'current.next 不是版本软链接，请先核对。'
  rm -f -- "$ROOT/current.next"
  ln -s "$RELEASE" "$ROOT/current.next"
  mv -Tf "$ROOT/current.next" "$ROOT/current"
else
  if [[ "$RELEASE" != "$ROOT" ]]; then
    [[ ! -e "$ROOT/.previous-$VERSION" ]] || fail '旧程序保留目录已存在，未覆盖。'
    ACTIVATED=1
    mv -- "$ROOT/app" "$ROOT/.previous-$VERSION"
    mv -- "$RELEASE/app" "$ROOT/app"
    cp "$RELEASE/release.json" "$ROOT/release.json"
    # Keep the tiny release metadata as an upgrade audit; never recursively delete install roots.
  fi
  cp "$PACKAGE/release.json" "$CONFIG/installed-release.json"
fi
ACTIVATED=1
cat > /etc/systemd/system/monoflow.service <<EOF
[Unit]
Description=MonoFlow ASP.NET Core 8
Wants=monoflow-recovery.socket
After=monoflow-recovery.socket network.target monoflow-postgresql.service
Requires=monoflow-postgresql.service
[Service]
Type=simple
User=$APP_USER
Group=$APP_USER
WorkingDirectory=$APP
EnvironmentFile=$CONFIG/monoflow.env
ExecStart=$RUNTIME $APP/MonoFlow.Web.dll
Restart=on-failure
RestartSec=5
TimeoutStopSec=120
UMask=0077
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=$DATA $BACKUPS $RECOVERY
LimitNOFILE=65535
[Install]
WantedBy=multi-user.target
EOF
if [[ "$KEEP_NGINX" = 0 ]]; then write_nginx_conf; nginx -t; fi
# Do not disable SELinux. Permit nginx -> loopback application if enforcing.
if command -v getenforce >/dev/null && [[ "$(getenforce)" = Enforcing ]]; then setsebool -P httpd_can_network_connect 1; fi
printf '%s\n' "$SERVER_NAME" > "$CONFIG/server-name"
printf '%s %s\n' "$PG_PORT" "$APP_PORT" > "$CONFIG/ports"
printf '%s\n%s\n' "$CERT" "$KEY" > "$CONFIG/tls-paths"
printf '%s\n' "$MODE" > "$CONFIG/tls-mode"
install -d -m 755 "$ROOT/scripts"
if [[ "$PACKAGE" != "$ROOT" ]]; then
  for script in deploy-linux.sh manage-linux.sh uninstall-linux.sh restore-linux.sh restore-manual.sh backup-linux.sh model-files.sh install-layout.sh repair-production-json.sh; do
    install -m 755 "$PACKAGE/scripts/$script" "$ROOT/scripts/$script"
  done
  for document in README.md RECOVERY.md LAYOUT.md maintenance.html; do
    install -m 644 "$PACKAGE/scripts/$document" "$ROOT/scripts/$document"
  done
fi
chown -R root:root "$ROOT/scripts"
chmod -R go-w "$ROOT/scripts"
# Socket activation keeps the Web process unprivileged (including NoNewPrivileges=true).
# Only the application OS group can call this fixed JSON protocol; no sudo or arbitrary commands.
install -d -m 711 -o root -g root "$RECOVERY"
# The controller deletes scheduled bundles under ProtectSystem=strict. Keep its
# writable scope narrow; tmpfiles recreates the same lock path after every boot.
[[ "$(readlink -m -- "$ARCHIVE")" = "$ARCHIVE" ]] || fail '定时备份目录不能包含符号链接，请核对安装目录。'
install -d -m 700 -o root -g root "$ARCHIVE"
cat > /etc/tmpfiles.d/monoflow-backup.conf <<EOF
# Managed by MonoFlow: shared with backup-linux.sh; never replace a held lock inode.
f /run/lock/monoflow-backup.lock 0600 root root -
EOF
systemd-tmpfiles --create /etc/tmpfiles.d/monoflow-backup.conf
# C# now owns recovery. Preserve legacy nginx assets that an existing configuration may reference.
rm -f -- "$ROOT/scripts/recovery-control.py" /run/monoflow-recovery-start
cat > /etc/systemd/system/monoflow-recovery.socket <<EOF
[Unit]
Description=MonoFlow recovery control socket
[Socket]
ListenStream=/run/monoflow-recovery.sock
SocketUser=root
SocketGroup=$APP_USER
SocketMode=0660
Accept=yes
MaxConnections=4
RemoveOnStop=yes
[Install]
WantedBy=sockets.target
EOF
cat > /etc/systemd/system/monoflow-recovery@.service <<EOF
[Unit]
Description=MonoFlow recovery control request
[Service]
User=root
WorkingDirectory=$APP
EnvironmentFile=$CONFIG/monoflow.env
ExecStart=$RUNTIME $APP/MonoFlow.Web.dll --server-recovery --control
StandardInput=socket
StandardOutput=socket
StandardError=journal
RuntimeMaxSec=30
TimeoutStopSec=5
UMask=0077
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=$RECOVERY $ARCHIVE /run/lock/monoflow-backup.lock
EOF
cat > /etc/systemd/system/monoflow-recovery.service <<EOF
[Unit]
Description=MonoFlow confirmed production recovery
After=monoflow-postgresql.service
[Service]
Type=oneshot
User=root
WorkingDirectory=$APP
EnvironmentFile=$CONFIG/monoflow.env
ExecStart=$RUNTIME $APP/MonoFlow.Web.dll --server-recovery --run
ExecStopPost=$RUNTIME $APP/MonoFlow.Web.dll --server-recovery --interrupted
TimeoutStartSec=6h
TimeoutStopSec=180
UMask=0077
Environment=PATH=/usr/sbin:/usr/bin:/sbin:/bin
EOF
cat > /etc/systemd/system/monoflow-backup.service <<EOF
[Unit]
Description=MonoFlow consistent database, files and keys backup
Requires=monoflow-postgresql.service
After=monoflow-postgresql.service
[Service]
Type=oneshot
User=root
EnvironmentFile=$CONFIG/monoflow.env
ExecStart=/bin/bash $ROOT/scripts/backup-linux.sh
TimeoutStartSec=30min
UMask=0077
EOF
cat > /etc/systemd/system/monoflow-backup.timer <<EOF
[Unit]
Description=MonoFlow daily backup
[Timer]
OnCalendar=*-*-* 03:00:00 Asia/Shanghai
RandomizedDelaySec=10min
Persistent=true
[Install]
WantedBy=timers.target
EOF
systemctl daemon-reload; systemctl enable --now monoflow-recovery.socket monoflow monoflow-backup.timer; systemctl restart monoflow
if [[ "$KEEP_NGINX" = 0 ]]; then systemctl enable --now nginx; systemctl reload nginx; fi
if systemctl is-active --quiet firewalld; then
  firewall-cmd --permanent --add-service=http --add-service=https
  firewall-cmd --reload
fi
for attempt in {1..45}; do
  if curl --silent --fail --max-time 3 -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$APP_PORT/health/ready" >/dev/null; then break; fi
  sleep 1
done
verify_running_deployment
trap - EXIT INT TERM
log "部署完成：https://$SERVER_NAME/"
printf 'HTTPS 证书模式：%s（%s）\n安装目录：%s\n管理：sudo %s/scripts/manage-linux.sh start|stop|restart|status|logs|diagnose\n卸载服务但保留数据：sudo %s/scripts/uninstall-linux.sh --check\n服务器配置：%s/appsettings.Production.json\n环境与运行配置：%s/monoflow.env\n数据与备份：%s\n安全组放行 80/443；数据库与 Kestrel 仅监听本机。\n连接迁移检查：sudo %s/scripts/repair-production-json.sh --check\n' "$MODE" "$CERT" "$ROOT" "$ROOT" "$ROOT" "$APP" "$CONFIG" "$DATA" "$ROOT"
