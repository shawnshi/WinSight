#!/usr/bin/env python3
"""
Opt-in setup script for WinSight's optional local Cross-Encoder reranker.

Exports a compact multilingual Cross-Encoder (default: BAAI/bge-reranker-v2-m3) to ONNX,
quantizes it dynamically to INT8 (QInt8) for fast Zen 5 AVX-512 / AVX-VNNI CPU inference,
and writes <models_root>/reranker/{model_int8.onnx, tokenizer.json, reranker-manifest.json}.

Usage:
    python scripts/setup-reranker-model.py --models-root "D:/projects/WinSight/models/RyzenAI"
"""

import argparse
import json
import os
import shutil
import tempfile
from pathlib import Path


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Export & quantize local ONNX Cross-Encoder reranker for WinSight.")
    parser.add_argument(
        "--models-root",
        default=os.path.join("C:", os.sep, "Program Files", "WinSight", "models", "RyzenAI"),
        help="Target WinSight model root containing or adjacent to reranker/.",
    )
    parser.add_argument(
        "--model-id",
        default="BAAI/bge-reranker-v2-m3",
        help="Hugging Face sequence-classification reranker model ID.",
    )
    parser.add_argument("--max-length", type=int, default=256, help="Maximum query+candidate token length (default: 256).")
    parser.add_argument("--skip-quantize", action="store_true", help="Keep FP32 ONNX instead of dynamic INT8 quantization.")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    try:
        from optimum.onnxruntime import ORTModelForSequenceClassification
        from onnxruntime.quantization import QuantType, quantize_dynamic
        from transformers import AutoConfig, AutoTokenizer
        import onnxruntime as ort
        import numpy as np
    except ImportError as exc:
        print(f"Missing required Python packages ({exc}). Install with:")
        print("  pip install optimum[onnxruntime] transformers onnxruntime numpy")
        return 1

    target_dir = Path(args.models_root).resolve() / "reranker"
    target_dir.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory(prefix="winsight-reranker-") as tmp_dir:
        tmp_path = Path(tmp_dir)
        print(f"[1/4] Exporting '{args.model_id}' to ONNX...")
        ort_model = ORTModelForSequenceClassification.from_pretrained(args.model_id, export=True)
        tokenizer = AutoTokenizer.from_pretrained(args.model_id)
        config = AutoConfig.from_pretrained(args.model_id)

        ort_model.save_pretrained(tmp_path)
        tokenizer.save_pretrained(tmp_path)

        raw_onnx = tmp_path / "model.onnx"
        if not raw_onnx.exists():
            raise FileNotFoundError(f"Export did not produce {raw_onnx}")

        tok_json = tmp_path / "tokenizer.json"
        if not tok_json.exists():
            raise FileNotFoundError(f"Tokenizer save did not produce {tok_json} (fast tokenizer required).")

        final_model_name = "model.onnx"
        if not args.skip_quantize:
            print("[2/4] Dynamically quantizing Cross-Encoder to INT8...")
            int8_onnx = target_dir / "model_int8.onnx"
            quantize_dynamic(
                model_input=str(raw_onnx),
                model_output=str(int8_onnx),
                weight_type=QuantType.QInt8,
            )
            final_model_name = "model_int8.onnx"
        else:
            print("[2/4] Copying FP32 ONNX model...")
            shutil.copy2(raw_onnx, target_dir / "model.onnx")

        print("[3/4] Writing tokenizer.json & reranker-manifest.json...")
        shutil.copy2(tok_json, target_dir / "tokenizer.json")
        manifest = {
            "modelId": args.model_id,
            "onnxFile": final_model_name,
            "maxLength": int(args.max_length),
            "clsTokenId": int(getattr(tokenizer, "cls_token_id", 0) or 0),
            "sepTokenId": int(getattr(tokenizer, "sep_token_id", 2) or 2),
            "padTokenId": int(getattr(tokenizer, "pad_token_id", 1) or 1),
            "doubleSep": "xlm-roberta" in (getattr(config, "model_type", "") or "").lower(),
            "activation": "sigmoid",
        }
        (target_dir / "reranker-manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

        print("[4/4] Running ONNX Runtime smoke inference...")
        sess = ort.InferenceSession(str(target_dir / final_model_name), providers=["CPUExecutionProvider"])
        sample_ids = np.array([[manifest["clsTokenId"], 100, manifest["sepTokenId"], 200, manifest["sepTokenId"]]], dtype=np.int64)
        sample_mask = np.ones_like(sample_ids, dtype=np.int64)
        feed = {"input_ids": sample_ids, "attention_mask": sample_mask}
        if any(inp.name == "token_type_ids" for inp in sess.get_inputs()):
            feed["token_type_ids"] = np.zeros_like(sample_ids, dtype=np.int64)
        out = sess.run(None, feed)[0]
        print(f"Smoke test passed. Output shape={out.shape}, installed at: {target_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
