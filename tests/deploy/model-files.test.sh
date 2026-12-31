#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd "$(dirname "$0")/../.." && pwd)"
source "$project_root/scripts/model-files.sh"
fixture="$(mktemp -d)"
trap 'rm -rf "$fixture"' EXIT
seed() { mkdir -p "$1/ppocrv5-mobile" "$1/qwen3-embedding-0.6b-int8"; printf 'ocr' > "$1/ppocrv5-mobile/det.onnx"; printf 'embedding' > "$1/qwen3-embedding-0.6b-int8/model_int8.onnx"; }
check() { [[ "$(cat "$1/app/models/ppocrv5-mobile/det.onnx")" = ocr ]]; [[ "$(cat "$1/app/models/qwen3-embedding-0.6b-int8/model_int8.onnx")" = embedding ]]; }
mkdir -p "$fixture/package" "$fixture/current"; : > "$fixture/env"
seed "$fixture/package/app/models"
install_release_models "$fixture/package" "$fixture/current" "$fixture/new" "$fixture/env"
check "$fixture/new"
grep -qx 'Knowledge__OcrModelDirectory=models/ppocrv5-mobile' "$fixture/env"
grep -qx 'Knowledge__ModelPath=models/qwen3-embedding-0.6b-int8/model_int8.onnx' "$fixture/env"
[[ ! -e "$fixture/new/ppocrv5-mobile" ]]
install_release_models "$fixture/package" "$fixture/current" "$fixture/new" "$fixture/env"
[[ $(wc -l < "$fixture/env") -eq 2 ]]
# Model-free updates retain the current release's models.
mkdir -p "$fixture/empty"; : > "$fixture/upgrade.env"
install_release_models "$fixture/empty" "$fixture/new" "$fixture/upgrade" "$fixture/upgrade.env"
check "$fixture/upgrade"
# Previous package and installation layouts remain readable; custom configuration stays unchanged.
seed "$fixture/old-package/models"; : > "$fixture/old-package.env"
install_release_models "$fixture/old-package" "$fixture/current" "$fixture/old-import" "$fixture/old-package.env"
check "$fixture/old-import"
seed "$fixture/old-current"
printf 'Knowledge__OcrModelDirectory=%s/ppocrv5-mobile\nKnowledge__ModelPath=/custom/model.onnx\n' "$fixture/old-current" > "$fixture/legacy.env"
cp "$fixture/legacy.env" "$fixture/expected.env"
install_release_models "$fixture/empty" "$fixture/old-current" "$fixture/legacy" "$fixture/legacy.env"
check "$fixture/legacy"; cmp "$fixture/legacy.env" "$fixture/expected.env"
[[ -L "$fixture/legacy/ppocrv5-mobile" && ! -e "$fixture/legacy/qwen3-embedding-0.6b-int8" ]]
[[ $(cat "$fixture/legacy/ppocrv5-mobile/det.onnx") = ocr ]]
# Without models and without a previous release, do not silently enable OCR/embedding.
: > "$fixture/none.env"
install_release_models "$fixture/empty" "$fixture/missing" "$fixture/none" "$fixture/none.env"
[[ ! -s "$fixture/none.env" && ! -e "$fixture/none/app/models" ]]
printf 'Passed: new layout, repeated deploy, model-free upgrade, legacy layouts, custom paths, no-model install.\n'
# Verify the public package-check command for the new layout, with and without models.
make_package() {
  local dest="$1" models="$2"
  mkdir -p "$dest/app" "$dest/scripts"
  printf 'fixture dll' > "$dest/app/MonoFlow.Web.dll"
  printf '{"runtimeOptions":{"tfm":"net8.0"}}' > "$dest/app/MonoFlow.Web.runtimeconfig.json"
  cp "$project_root/scripts/"{deploy-linux.sh,manage-linux.sh,model-files.sh,maintenance.html,README.md} "$dest/scripts/"
  printf '{"schema":2,"targetFramework":"net8.0","runtime":"linux-x64","selfContained":false,"models":%s}' "$models" > "$dest/release.json"
  if [[ "$models" = 1 ]]; then seed "$dest/app/models"; fi
  (cd "$dest"; find app -type f -exec shasum -a 256 {} \; > files.sha256; shasum -a 256 scripts/deploy-linux.sh scripts/manage-linux.sh scripts/model-files.sh scripts/maintenance.html scripts/README.md release.json >> files.sha256)
}
make_package "$fixture/packed" 1
make_package "$fixture/packed-empty" 0
bash "$project_root/scripts/deploy-linux.sh" --package "$fixture/packed" --verify-package >/dev/null
bash "$project_root/scripts/deploy-linux.sh" --package "$fixture/packed-empty" --verify-package >/dev/null
printf 'unexpected' > "$fixture/packed/app/models/unlisted.onnx"
if bash "$project_root/scripts/deploy-linux.sh" --package "$fixture/packed" --verify-package >/dev/null 2>&1; then echo 'Unlisted model must fail package validation' >&2; exit 1; fi
printf 'Passed: package verification accepts new model/no-model layouts and rejects unlisted files.\n'
