#!/usr/bin/env python3
"""Export and quantize the RouteLLM complexity classifier for Copilot Proxy.

Run in an isolated Python 3.12 environment with:
  uv venv --python 3.12 .venv-complexity-router
  uv pip install --python .venv-complexity-router/bin/python \
    'optimum[onnxruntime]' transformers huggingface-hub sentencepiece onnx
  .venv-complexity-router/bin/python scripts/export_complexity_router_model.py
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

MODEL_ID = "routellm/bert_gpt4_augmented"
MODEL_REVISION = "86237e3df400762178ea98379477b8296e66d5e4"
MODEL_FILENAME = "model_quantized.onnx"
REQUIRED_TOKENIZER_FILES = (
    "sentencepiece.bpe.model",
    "tokenizer.json",
    "tokenizer_config.json",
    "special_tokens_map.json",
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("Models/ComplexityRouter"),
        help="Destination directory (default: Models/ComplexityRouter)",
    )
    parser.add_argument(
        "--revision",
        default=MODEL_REVISION,
        help="Pinned Hugging Face revision; changing this requires calibration review",
    )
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
    cpu_features = platform.machine().lower(), platform.processor().lower()
    combined = " ".join(cpu_features)
    if "intel" in combined or "x86_64" in combined or "amd64" in combined:
        try:
            with Path("/proc/cpuinfo").open(encoding="utf-8") as stream:
                flags = stream.read().lower()
        except OSError:
            flags = ""
        if "avx512_vnni" in flags:
            return AutoQuantizationConfig.avx512_vnni(is_static=False, per_channel=True)
        return AutoQuantizationConfig.avx2(is_static=False, per_channel=True)
    return AutoQuantizationConfig.avx2(is_static=False, per_channel=True)


def write_metadata(model_path: Path, snapshot: Path, output: Path, revision: str) -> dict[str, Any]:
    import onnx

    model_config = json.loads((snapshot / "config.json").read_text(encoding="utf-8"))
    tokenizer_config = json.loads((snapshot / "tokenizer_config.json").read_text(encoding="utf-8"))
    graph = onnx.load(model_path, load_external_data=False)
    inputs = [value for value in graph.graph.input if value.name]
    outputs = [value for value in graph.graph.output if value.name]
    input_names = {value.name for value in inputs}
    for required in ("input_ids", "attention_mask"):
        if required not in input_names:
            raise RuntimeError(f"Exported graph is missing required input '{required}'")
    if len(outputs) != 1:
        raise RuntimeError(f"Expected one ONNX output, found {[item.name for item in outputs]}")

    id2label = model_config.get("id2label") or {}
    label_to_index = {str(label): int(index) for index, label in id2label.items()}
    if len(label_to_index) != 3:
        raise RuntimeError(f"Expected the RouteLLM three-class head, found labels {id2label}")
    strong_label_index = 0
    strong_label = id2label[str(strong_label_index)]
    if "XLMRobertaForSequenceClassification" not in (model_config.get("architectures") or []):
        raise RuntimeError(f"Unexpected model architecture: {model_config.get('architectures')}")

    metadata = {
        "sourceModel": MODEL_ID,
        "sourceRevision": revision,
        "sourceArchitecture": model_config["architectures"][0],
        "quantization": "dynamic-int8",
        "strongScoreDefinition": "softmax(logits)[0]; RouteLLM combines classes 1 and 2 as tie/strong-win in its BERT router",
        "strongLabel": strong_label,
        "strongLabelIndex": strong_label_index,
        "logitCount": len(label_to_index),
        "beginningOfSentenceTokenId": int(model_config["bos_token_id"]),
        "endOfSentenceTokenId": int(model_config["eos_token_id"]),
        "padTokenId": int(model_config["pad_token_id"]),
        "tokenizerModel": "tokenizer.json",
        "tokenizerClass": tokenizer_config.get("tokenizer_class"),
        "inputs": {
            "inputIds": "input_ids",
            "attentionMask": "attention_mask",
            "tokenTypeIds": "token_type_ids" if "token_type_ids" in input_names else None,
        },
        "outputName": outputs[0].name,
        "files": {
            path.name: {
                "sha256": sha256(path),
                "bytes": path.stat().st_size,
            }
            for path in sorted(output.iterdir())
            if path.is_file() and path.name != "complexity-router-metadata.json" and path.name != "SHA256SUMS"
        },
    }
    return metadata


def verify_score_parity(source: Path, quantized: Path) -> None:
    import numpy as np
    import onnxruntime as ort
    from transformers import AutoTokenizer

    tokenizer = AutoTokenizer.from_pretrained(source, local_files_only=True)
    prompts = (
        "Write a C# regex to validate an email address.",
        "Design a lock-free multi-producer ring buffer in C# and analyze memory barrier edge cases.",
    )
    results: list[tuple[float, float]] = []
    sessions = [
        ort.InferenceSession(str(source / "model.onnx"), providers=["CPUExecutionProvider"]),
        ort.InferenceSession(str(quantized), providers=["CPUExecutionProvider"]),
    ]
    for prompt in prompts:
        encoded = tokenizer(prompt, return_tensors="np", truncation=True, max_length=512)
        scores: list[float] = []
        for session in sessions:
            input_names = {item.name for item in session.get_inputs()}
            values = {
                name: encoded[name].astype(np.int64)
                for name in ("input_ids", "attention_mask", "token_type_ids")
                if name in input_names and name in encoded
            }
            output = session.run(None, values)[0][0]
            scores.append(float(np.exp(output[0] - output.max()) / np.exp(output - output.max()).sum()))
        results.append((scores[0], scores[1]))
    for index, (original, quantized_score) in enumerate(results):
        if abs(original - quantized_score) > 0.03:
            raise RuntimeError(
                f"Quantized score parity failed for fixture {index}: {original} vs {quantized_score}"
            )
    print("Score parity:", ", ".join(f"{a:.6f}/{b:.6f}" for a, b in results))


def main() -> None:
    args = parse_args()
    if args.revision != MODEL_REVISION:
        raise SystemExit(
            f"Refusing to export unreviewed revision {args.revision}; update MODEL_REVISION and calibrate explicitly."
        )

    from huggingface_hub import snapshot_download
    from optimum.onnxruntime import ORTQuantizer

    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="copilot-proxy-complexity-router-") as temporary:
        temporary_path = Path(temporary)
        snapshot = Path(
            snapshot_download(
                MODEL_ID,
                revision=args.revision,
                allow_patterns=[
                    "config.json",
                    "LICENSE",
                    "model.safetensors",
                    "sentencepiece.bpe.model",
                    "special_tokens_map.json",
                    "tokenizer.json",
                    "tokenizer_config.json",
                ],
            )
        )
        exported = temporary_path / "exported"
        quantized = temporary_path / "quantized"
        exported.mkdir()
        quantized.mkdir()

        from optimum.onnxruntime import ORTModelForSequenceClassification

        model = ORTModelForSequenceClassification.from_pretrained(
            snapshot,
            export=True,
            local_files_only=True,
        )
        model.save_pretrained(exported)
        for filename in ("config.json", "LICENSE", *REQUIRED_TOKENIZER_FILES):
            shutil.copy2(snapshot / filename, exported / filename)
        quantizer = ORTQuantizer.from_pretrained(exported)
        quantized_path = quantizer.quantize(
            save_dir=quantized,
            file_suffix="quantized",
            quantization_config=quantization_config(platform.machine().lower()),
        )
        quantized_files = [quantized_path] if quantized_path.is_file() else list(quantized_path.glob("*.onnx"))
        if len(quantized_files) != 1:
            raise RuntimeError(f"Expected one quantized ONNX file, found {quantized_files}")
        for filename in ("config.json", "LICENSE", *REQUIRED_TOKENIZER_FILES):
            shutil.copy2(snapshot / filename, output / filename)
        shutil.copy2(quantized_files[0], output / MODEL_FILENAME)

        if not args.skip_verification:
            verify_score_parity(exported, output / MODEL_FILENAME)

        metadata = write_metadata(output / MODEL_FILENAME, snapshot, output, args.revision)
        (output / "complexity-router-metadata.json").write_text(
            json.dumps(metadata, indent=2) + "\n",
            encoding="utf-8",
        )
        checksums = "".join(
            f"{sha256(path)}  {path.name}\n"
            for path in sorted(output.iterdir())
            if path.is_file() and path.name != "SHA256SUMS"
        )
        (output / "SHA256SUMS").write_text(checksums, encoding="ascii")

    print(f"Wrote verified complexity router bundle to {output}")


if __name__ == "__main__":
    main()
