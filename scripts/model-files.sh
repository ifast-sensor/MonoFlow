#!/usr/bin/env bash
# Called after the application files have been copied into the release.
install_release_models() {
  local package="$1" current="$2" release="$3" config="$4"
  local model key value candidate source target
  for model in ppocrv5-mobile qwen3-embedding-0.6b-int8; do
    target="$release/app/models/$model"
    if [[ ! -d "$target" ]]; then
      source=""
      for candidate in "$package/app/models/$model" "$package/models/$model" "$current/app/models/$model" "$current/$model"; do
        if [[ -d "$candidate" ]]; then source="$candidate"; break; fi
      done
      [[ -n "$source" ]] || continue
      mkdir -p "$target"
      cp -a "$source/." "$target/"
    fi
    if [[ "$model" = ppocrv5-mobile ]]; then
      key=Knowledge__OcrModelDirectory; value="models/$model"
    else
      key=Knowledge__ModelPath; value="models/$model/model_int8.onnx"
    fi
    if ! grep -q "^$key=" "$config"; then
      printf '%s=%s\n' "$key" "$value" >> "$config"
    fi
    # Preserve old installer-generated absolute settings without duplicating model files.
    if grep -Fq "$current/$model" "$config" && [[ ! -e "$release/$model" && ! -L "$release/$model" ]]; then
      ln -s "app/models/$model" "$release/$model"
    fi
  done
}
