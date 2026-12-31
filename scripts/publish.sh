#!/usr/bin/env bash
# Fixed per-platform output, replaced only after a successful publish. No archives.
set -euo pipefail
export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$PATH"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUTPUT=""
MODELS=1
OPEN_RESULT=1
PAUSE=1
TARGETS=()
usage() { cat <<'EOF'
用法：./scripts/publish.sh [linux-x64|win-x64|all]... [--project 项目目录] [--output 输出根目录] [--without-models] [--no-open] [--no-pause]
默认发布 Windows x64 和 Linux x64，目标为 net8.0 / 框架依赖，运行需要 ASP.NET Core 8 Runtime。
固定输出：artifacts/publish/linux-x64 和 artifacts/publish/win-x64。
构建成功后覆盖对应目录并清除旧文件，失败保留上次结果；不生成压缩包或版本目录。
默认附带本地 OCR / Embedding 模型，不包含数据库、凭据、密钥或开发配置。
EOF
}
fail() { printf '%s\n' "$*" >&2; exit 1; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    linux-x64|win-x64) TARGETS+=("$1"); shift ;;
    all) TARGETS+=(linux-x64 win-x64); shift ;;
    --project) [[ $# -ge 2 ]] || exit 2; ROOT="$(cd "$2" && pwd)"; shift 2 ;;
    --output) [[ $# -ge 2 ]] || exit 2; OUTPUT="$2"; shift 2 ;;
    --without-models) MODELS=0; shift ;;
    --no-open) OPEN_RESULT=0; shift ;;
    --no-pause) PAUSE=0; shift ;;
    --help|-h) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
  esac
done
finish() {
  local code=$?
  trap - EXIT
  [[ "$code" = 0 ]] || printf '\n发布失败，上次成功的输出仍保留。请查看发布日志。\n' >&2
  if [[ "$PAUSE" = 1 && -t 0 ]]; then read -r -p '按回车关闭窗口…' _reply || true; fi
  exit "$code"
}
trap finish EXIT
[[ -f "$ROOT/src/MonoFlow.Web/MonoFlow.Web.csproj" ]] || fail '未找到项目；可用 --project 指定项目根目录。'
if [[ "$MODELS" = 1 ]]; then
  for file in ppocrv5-mobile/det.onnx ppocrv5-mobile/rec.onnx ppocrv5-mobile/rec.yml qwen3-embedding-0.6b-int8/model_int8.onnx; do
    [[ -s "$ROOT/.runtime/models/$file" ]] || fail "模型文件缺失或为空：${file}；可使用 --without-models。"
  done
fi
APP_VERSION="$(sed -n 's/.*<Version>\([0-9.]*\)<\/Version>.*/\1/p' "$ROOT/Directory.Build.props")"
[[ "$APP_VERSION" =~ ^[0-9]+\.[0-9]+(\.[0-9]+)?$ ]] || fail '未找到有效的程序版本。'
[[ ${#TARGETS[@]} -gt 0 ]] || TARGETS=(linux-x64 win-x64)
[[ -n "$OUTPUT" ]] || OUTPUT="$ROOT/artifacts/publish"
mkdir -p "$OUTPUT" "$ROOT/artifacts/logs" "$ROOT/artifacts/build-net8"
OUTPUT="$(cd "$OUTPUT" && pwd -P)"
cd "$ROOT"
if [[ -x "$ROOT/.runtime/dotnet/dotnet" ]]; then SDK="$ROOT/.runtime/dotnet/dotnet"
elif command -v dotnet >/dev/null; then SDK="$(command -v dotnet)"
else SDK=""; fi
if [[ -z "$SDK" ]] || ! "$SDK" --list-sdks | grep -E '^10\.0\.4(0[1-9]|[1-9][0-9]) ' >/dev/null; then
  printf '准备项目所需 SDK 10.0.401…\n'
  mkdir -p "$ROOT/.runtime/dotnet"
  curl --http1.1 --fail --location --retry 3 --connect-timeout 15 --max-time 120 https://dot.net/v1/dotnet-install.sh -o "$ROOT/.runtime/dotnet-install.sh"
  bash "$ROOT/.runtime/dotnet-install.sh" --version 10.0.401 --install-dir "$ROOT/.runtime/dotnet" --no-path
  SDK="$ROOT/.runtime/dotnet/dotnet"
fi
if command -v sha256sum >/dev/null; then
  hash_files() { sha256sum "$@"; }
else
  hash_files() { shasum -a 256 "$@"; }
fi
publish_target() (
  # Subshell variables remain available to the EXIT trap on failed commands.
  rid="$1"
  target="$OUTPUT/$rid"
  stage=""
  previous="$OUTPUT/.$rid.previous"
  moved_previous=0
  [[ ! -L "$target" ]] || fail "发布目录不能是软链接：$target"
  if [[ -e "$target" ]]; then
    [[ -f "$target/release.json" ]] && grep -q "\"runtime\":\"$rid\"" "$target/release.json" || fail "目录不是对应平台的 MonoFlow 发布结果，未覆盖：$target"
  fi
  [[ ! -e "$previous" && ! -L "$previous" ]] || fail "发现未完成替换的旧输出，请先核对：$previous"
  lock="$OUTPUT/.$rid.publish.lock"
  mkdir "$lock" 2>/dev/null || fail "该平台正在发布，或上次异常退出留下锁目录：$lock"
  cleanup() {
    local code=$?
    trap - EXIT
    if [[ "$moved_previous" = 1 && ! -e "$target" ]]; then mv "$previous" "$target" || code=1; fi
    [[ -z "$stage" ]] || rm -rf -- "$stage"
    rmdir "$lock" || code=1
    exit "$code"
  }
  trap cleanup EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  stage="$(mktemp -d "$OUTPUT/.publish-$rid.XXXXXX")"
  mkdir -p "$stage/app" "$stage/scripts"
  printf '\n发布 MonoFlow：net8.0 / %s / 框架依赖…\n' "$rid"
  "$SDK" publish "$ROOT/src/MonoFlow.Web/MonoFlow.Web.csproj" \
    --configuration Release --runtime "$rid" --self-contained false \
    --disable-build-servers -p:UseSharedCompilation=false -p:UseAppHost=false \
    -p:MonoFlowTargetFramework=net8.0 -p:MonoFlowBuildRoot="$ROOT/artifacts/build-net8/$rid" \
    -p:RestoreLockedMode=true --output "$stage/app" 2>&1 | tee "$ROOT/artifacts/logs/publish-$rid.log"
  [[ -f "$stage/app/MonoFlow.Web.dll" ]] || fail '发布结果缺少 MonoFlow.Web.dll。'
  grep -q 'net8.0' "$stage/app/MonoFlow.Web.runtimeconfig.json" || fail '目标框架核对失败。'
  grep -Fq "Version=v8.0/$rid" "$stage/app/MonoFlow.Web.deps.json" || fail '发布平台核对失败。'
  find "$stage/app" \( -name 'appsettings.Development*.json' -o -name 'appsettings.Local.json' -o -name 'appsettings.Production.json' \) -type f -delete
  if [[ "$MODELS" = 1 ]]; then
    mkdir -p "$stage/app/models"
    for model in ppocrv5-mobile qwen3-embedding-0.6b-int8; do
      cp -R "$ROOT/.runtime/models/$model" "$stage/app/models/"
    done
  fi
  cp "$ROOT/scripts/README.md" "$ROOT/scripts/RECOVERY.md" "$ROOT/scripts/restore-windows.ps1" "$stage/scripts/"
  if [[ "$rid" = linux-x64 ]]; then
  for script in deploy-linux.sh manage-linux.sh uninstall-linux.sh restore-linux.sh repair-production-json.sh model-files.sh backup-linux.sh restore-manual.sh maintenance.html install-layout.sh LAYOUT.md; do
      cp "$ROOT/scripts/$script" "$stage/scripts/"
    done
    chmod +x "$stage/scripts/"*.sh
  else
    cp "$ROOT/scripts/run-windows.cmd" "$stage/scripts/"
  fi
  [[ -z "$(find "$stage/app" "$stage/scripts" -type l -print -quit)" ]] || fail '发布内容不能包含软链接。'
  printf '{"schema":6,"version":"%s","appVersion":"%s","targetFramework":"net8.0","runtime":"%s","selfContained":false,"models":%s}\n' "$(date -u +%Y%m%d%H%M%S)" "$APP_VERSION" "$rid" "$MODELS" > "$stage/release.json"
  (
    cd "$stage"
    find app scripts -type f -print0 | LC_ALL=C sort -z | while IFS= read -r -d '' file; do hash_files "$file"; done > files.sha256
    hash_files release.json >> files.sha256
    hash_files --check files.sha256 >/dev/null
  )
  if [[ "$rid" = linux-x64 ]]; then bash "$stage/scripts/deploy-linux.sh" --verify-package --package "$stage"; fi
  [[ ! -L "$target" ]] || fail "发布目录已变成软链接，未覆盖：$target"
  if [[ -e "$target" ]]; then mv "$target" "$previous"; moved_previous=1; fi
  mv "$stage" "$target"
  stage=""
  if [[ "$moved_previous" = 1 ]]; then rm -rf -- "$previous"; moved_previous=0; fi
  printf '\n已更新：%s\n' "$target"
)
published=" "
for rid in "${TARGETS[@]}"; do
  [[ "$published" != *" $rid "* ]] || continue
  publish_target "$rid"
  published="$published$rid "
done
printf '\n发布完成：%s\n日志：%s/artifacts/logs/publish-<平台>.log\n' "$OUTPUT" "$ROOT"
if [[ "$OPEN_RESULT" = 1 && "$(uname -s)" = Darwin ]]; then open "$OUTPUT"; fi
