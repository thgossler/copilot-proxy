#!/usr/bin/env bash
set -euo pipefail

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

verify_bundle() {
  local directory="$1"
  local minimum_size="$2"
  local model="$repository_root/$directory/model_quantized.onnx"

  if [[ ! -f "$model" ]]; then
    echo "Missing auto-routing model: $directory/model_quantized.onnx" >&2
    exit 1
  fi
  if [[ "$(head -n 1 "$model")" == "version https://git-lfs.github.com/spec/v1" ]]; then
    echo "Unresolved Git LFS pointer: $directory/model_quantized.onnx. Run checkout with lfs: true or run 'git lfs pull'." >&2
    exit 1
  fi

  local size
  size="$(wc -c < "$model" | tr -d '[:space:]')"
  if (( size < minimum_size )); then
    echo "Auto-routing model is unexpectedly small: $directory/model_quantized.onnx ($size bytes)." >&2
    exit 1
  fi

  if command -v sha256sum >/dev/null 2>&1; then
    (cd "$repository_root/$directory" && sha256sum --check SHA256SUMS)
  else
    (cd "$repository_root/$directory" && shasum -a 256 --check SHA256SUMS)
  fi
}

git -C "$repository_root" lfs fsck
verify_bundle "Models/ComplexityRouter" 250000000
verify_bundle "Models/ContentRouter" 20000000
