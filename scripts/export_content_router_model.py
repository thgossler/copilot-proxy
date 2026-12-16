#!/usr/bin/env python3
"""Export and quantize the local content-routing embedding model.

Example environment:
  uv venv --python 3.12 .venv-content-router
  uv pip install --python .venv-content-router/bin/python \
    'optimum[onnxruntime]' transformers huggingface-hub sentencepiece onnx
  .venv-content-router/bin/python scripts/export_content_router_model.py
"""

from __future__ import annotations

import argparse
import hashlib
import json
import platform
import shutil
import tempfile
from pathlib import Path
from typing import Any

MODEL_ID = "sentence-transformers/all-MiniLM-L6-v2"
MODEL_REVISION = "1110a243fdf4706b3f48f1d95db1a4f5529b4d41"
MODEL_FILENAME = "model_quantized.onnx"
REQUIRED_TOKENIZER_FILES = (
    "vocab.txt",
    "tokenizer.json",
    "tokenizer_config.json",
    "special_tokens_map.json",
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, default=Path("Models/ContentRouter"))
    parser.add_argument("--revision", default=MODEL_REVISION)
    parser.add_argument("--skip-verification", action="store_true")
    return parser.parse_args()


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def quantization_config(machine: str) -> Any:
    from optimum.onnxruntime.configuration import AutoQuantizationConfig

    if machine in {"arm64", "aarch64"}:
        return AutoQuantizationConfig.arm64(is_static=False, per_channel=True)
    try:
        with Path("/proc/cpuinfo").open(encoding="utf-8") as stream:
            flags = stream.read().lower()
    except OSError:
        flags = ""
    if "avx512_vnni" in flags:
        return AutoQuantizationConfig.avx512_vnni(is_static=False, per_channel=True)
    return AutoQuantizationConfig.avx2(is_static=False, per_channel=True)


def mean_pool(tokens: Any, mask: Any) -> Any:
    import numpy as np

    expanded = np.expand_dims(mask, axis=-1).astype(np.float32)
    summed = np.sum(tokens * expanded, axis=1)
    count = np.maximum(np.sum(expanded, axis=1), 1e-9)
    embedding = summed / count
    norm = np.linalg.norm(embedding, axis=1, keepdims=True)
    return embedding / np.maximum(norm, 1e-12)


def inspect_graph(model_path: Path, snapshot: Path, output: Path, revision: str) -> dict[str, Any]:
    import onnx

    model_config = json.loads((snapshot / "config.json").read_text(encoding="utf-8"))
    tokenizer_config = json.loads((snapshot / "tokenizer_config.json").read_text(encoding="utf-8"))
    pooling_config = json.loads((snapshot / "1_Pooling" / "config.json").read_text(encoding="utf-8"))
    graph = onnx.load(model_path, load_external_data=False)
    inputs = [value.name for value in graph.graph.input if value.name]
    outputs = [value.name for value in graph.graph.output if value.name]
    for required in ("input_ids", "attention_mask"):
        if required not in inputs:
            raise RuntimeError(f"Exported graph is missing required input '{required}'")
    if len(outputs) != 1 or not outputs[0]:
        raise RuntimeError(f"Expected one ONNX token output, found {outputs}")

    metadata = {
        "sourceModel": MODEL_ID,
        "sourceRevision": revision,
        "sourceArchitecture": (model_config.get("architectures") or ["BertModel"])[0],
        "quantization": "dynamic-int8",
        "embeddingDimension": int(pooling_config["word_embedding_dimension"]),
        "poolingMode": "mean_tokens",
        "normalization": "l2",
        "tokenizerModel": "vocab.txt",
        "lowerCaseBeforeTokenization": bool(tokenizer_config.get("do_lower_case", True)),
        "inputs": {
            "inputIds": "input_ids",
            "attentionMask": "attention_mask",
            "tokenTypeIds": "token_type_ids" if "token_type_ids" in inputs else None,
        },
        "outputName": outputs[0],
        "files": {
            path.name: {"sha256": sha256(path), "bytes": path.stat().st_size}
            for path in sorted(output.iterdir())
            if path.is_file() and path.name not in {"content-router-metadata.json", "SHA256SUMS"}
        },
    }
    return metadata


def verify_score_parity(exported: Path, quantized: Path) -> None:
    import numpy as np
    import onnxruntime as ort
    from transformers import AutoTokenizer

    tokenizer = AutoTokenizer.from_pretrained(exported, local_files_only=True)
    texts = (
        "Search our internal knowledge base for architecture documentation.",
        "Design a lock-free multi-producer ring buffer in C# and analyze memory barriers.",
    )
    sessions = [
        ort.InferenceSession(str(exported / "model.onnx"), providers=["CPUExecutionProvider"]),
        ort.InferenceSession(str(quantized), providers=["CPUExecutionProvider"]),
    ]
    encoded = tokenizer(list(texts), return_tensors="np", padding=True, truncation=True, max_length=256)
    vectors: list[Any] = []
    for session in sessions:
        names = {item.name for item in session.get_inputs()}
        values = {
            name: encoded[name].astype(np.int64)
            for name in ("input_ids", "attention_mask", "token_type_ids")
            if name in names and name in encoded
        }
        tokens = session.run(None, values)[0]
        vectors.append(mean_pool(tokens, encoded["attention_mask"]))
    delta = np.max(np.abs(vectors[0] - vectors[1]))
    if delta > 0.02:
        raise RuntimeError(f"Quantized embedding parity failed; max absolute delta {delta}")
    similarities = np.sum(vectors[0] * vectors[1], axis=1)
    if np.min(similarities) < 0.995:
        raise RuntimeError(f"Quantized embedding cosine parity failed: {similarities}")
    print("Embedding parity:", ", ".join(f"{value:.6f}" for value in similarities))


def main() -> None:
    args = parse_args()
    if args.revision != MODEL_REVISION:
        raise SystemExit(f"Refusing unreviewed revision {args.revision}; update MODEL_REVISION explicitly.")

    from huggingface_hub import snapshot_download
    from optimum.onnxruntime import ORTModelForFeatureExtraction, ORTQuantizer

    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="copilot-proxy-content-router-") as temporary:
        temporary_path = Path(temporary)
        snapshot = Path(snapshot_download(
            MODEL_ID,
            revision=args.revision,
            allow_patterns=[
                "config.json",
                "model.safetensors",
                "1_Pooling/config.json",
                "special_tokens_map.json",
                "tokenizer.json",
                "tokenizer_config.json",
                "vocab.txt",
            ],
        ))
        exported = temporary_path / "exported"
        quantized = temporary_path / "quantized"
        exported.mkdir()
        quantized.mkdir()

        model = ORTModelForFeatureExtraction.from_pretrained(
            snapshot,
            export=True,
            local_files_only=True,
        )
        model.save_pretrained(exported)
        for filename in ("config.json", *REQUIRED_TOKENIZER_FILES):
            shutil.copy2(snapshot / filename, exported / filename)

        quantizer = ORTQuantizer.from_pretrained(exported)
        quantized_result = quantizer.quantize(
            save_dir=quantized,
            file_suffix="quantized",
            quantization_config=quantization_config(platform.machine().lower()),
        )
        quantized_files = [quantized_result] if quantized_result.is_file() else list(quantized_result.glob("*.onnx"))
        if len(quantized_files) != 1:
            raise RuntimeError(f"Expected one quantized ONNX file, found {quantized_files}")

        for filename in ("config.json", *REQUIRED_TOKENIZER_FILES):
            shutil.copy2(snapshot / filename, output / filename)
        shutil.copy2(snapshot / "1_Pooling" / "config.json", output / "pooling_config.json")
        shutil.copy2(quantized_files[0], output / MODEL_FILENAME)
        if not (Path(__file__).parents[1] / "Models" / "ComplexityRouter" / "LICENSE").exists():
            raise RuntimeError("Expected existing Apache-2.0 license artifact under Models/ComplexityRouter/LICENSE")
        shutil.copy2(Path(__file__).parents[1] / "Models" / "ComplexityRouter" / "LICENSE", output / "LICENSE")

        if not args.skip_verification:
            verify_score_parity(exported, output / MODEL_FILENAME)

        metadata = inspect_graph(output / MODEL_FILENAME, snapshot, output, args.revision)
        (output / "content-router-metadata.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
        checksums = "".join(
            f"{sha256(path)}  {path.name}\n"
            for path in sorted(output.iterdir())
            if path.is_file() and path.name != "SHA256SUMS"
        )
        (output / "SHA256SUMS").write_text(checksums, encoding="ascii")

    print(f"Wrote verified content-router bundle to {output}")


if __name__ == "__main__":
    main()
