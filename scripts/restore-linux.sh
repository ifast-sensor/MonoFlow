#!/usr/bin/env bash
# Compatibility launcher only. Recovery logic lives in C# and never reloads nginx.
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"
monoflow_layout "$(dirname "${BASH_SOURCE[0]}")/.."
if [[ "${1:-}" = --help || "${1:-}" = -h ]]; then
  printf '%s\n' '用法：sudo restore-linux.sh --check --bundle 完整备份目录' \
    '      sudo restore-linux.sh --drill --bundle 完整备份目录 [--keep]' \
    '      sudo restore-linux.sh --cutover --bundle 完整备份目录 --yes [--confirm] [--with-keys] [--with-config]' \
    '      sudo restore-linux.sh --resume --yes --confirm（修复配置后检查并解除维护）' \
    '恢复由独立 C# 进程执行。原库与文件保留，nginx 不修改、不重载。最后重启 Web 时会短暂断连。'
  exit 0
fi
[[ "$EUID" = 0 && "$(uname -s)" = Linux ]] || { printf '请在 Linux 部署服务器使用 sudo 执行。\n' >&2; exit 1; }
[[ -r "$CONFIG/dotnet" && -r "$CONFIG/monoflow.env" ]] || { printf '未找到标准部署配置，请使用手动恢复入口。\n' >&2; exit 1; }
monoflow_check_owner
read -r runtime < "$CONFIG/dotnet"
[[ -x "$runtime" && -f "$APP/MonoFlow.Web.dll" ]] || { printf '恢复程序或 dotnet 不可用。\n' >&2; exit 1; }
# systemd reads the root-owned environment file; never source it as shell code.
exec systemd-run --quiet --wait --pipe --collect --unit="monoflow-manual-recovery-$RANDOM-$$" \
  -p "WorkingDirectory=$APP" -p "EnvironmentFile=$CONFIG/monoflow.env" \
  "$runtime" "$APP/MonoFlow.Web.dll" --server-recovery "$@"
