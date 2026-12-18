#!/usr/bin/env python3
"""
Optimize Younicorn/jina-reranker-v3.5-ONNX for local DirectML GPU + CPU fallback:
  1. P0-1 Graph Surgery:
     - Strip trailing /lm_head/* nodes (DynamicQuantizeLinear, Mul, MatMulInteger, Cast, Mul)
       and the 148.38 MB logits projection weight (1.16 GiB output tensor at seq=2048).
     - Append `anchor_indices` (INT64 [num_anchors]) -> Gather(axis=1) on `/model/norm/Mul_1_output_0`
       -> `anchor_embeddings` (FLOAT32 [batch_size, num_anchors, 1024]).
  2. P1-1 DirectML Variants:
     - `onnx/model_fp16_dml.onnx`: dequantizes 196 MatMulInteger weights to FP16 MatMul,
       replacing shared DynamicQuantizeLinear producers with a single Cast(-> FP16) and
       wrapping each linear projection output with Cast(-> FLOAT32).
     - `onnx/model_q4_dml.onnx`: packs 196 MatMulInteger weights into com.microsoft.MatMulNBits
       (bits=4, block_size=32, asymmetric uint4 with FP16 scales + packed zero-points),
       similarly converting DynamicQuantizeLinear -> Cast(-> FP16) and output -> FLOAT32.
  3. Benchmark & Manifest Generation:
     - Measures load time, forward latency across seq=256, 512, 1024, 1536, and EN/ZH
       listwise ranking margins + cosine parity vs trimmed CPU Q8 baseline.
     - Automatically selects the winning DirectML variant and writes `reranker-manifest.json`.
     - Original `onnx/model_q8.onnx` and `onnx/model_q8.onnx_data` remain completely untouched.
"""

from __future__ import annotations

import argparse
import gc
import json
import os
import statistics
import sys
import tempfile
import time
from collections import deque
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper


HIDDEN_NODE_OUTPUT = "/model/norm/Mul_1_output_0"
BLOCK_SIZE = 32
DEFAULT_MODEL_DIR = Path(r"D:\projects\WinSight\models\reranker-v3.5-ONNX")


def _load_initializer_array(model_dir: Path, tensor_proto: onnx.TensorProto) -> np.ndarray:
    if tensor_proto.data_location == onnx.TensorProto.EXTERNAL:
        # onnx.load(..., load_external_data=True) already populated external arrays into raw_data/fields
        pass
    return numpy_helper.to_array(tensor_proto)


def _strip_lm_head_and_add_anchor_gather(model: onnx.ModelProto) -> onnx.ModelProto:
    """
    Remove /lm_head/* nodes, keep graph ending at /model/norm/Mul_1_output_0,
    and append anchor_indices -> Gather(axis=1) -> anchor_embeddings.
    """
    graph = model.graph
    drop_names = {
        "/model/norm/Mul_1_output_0_QuantizeLinear",
        "/lm_head/MatMul_quant",
        "/lm_head/MatMul_quant_scales_mul",
        "logits_output_quantized_cast",
        "/lm_head/MatMul_quant_output_scale_mul",
    }
    kept_nodes = [
        n for n in graph.node
        if n.name not in drop_names and "/lm_head/" not in n.name
    ]

    gather_node = helper.make_node(
        "Gather",
        inputs=[HIDDEN_NODE_OUTPUT, "anchor_indices"],
        outputs=["anchor_embeddings"],
        name="/winsight/anchor_gather",
        axis=1,
    )
    kept_nodes.append(gather_node)

    del graph.node[:]
    graph.node.extend(kept_nodes)

    anchor_input = helper.make_tensor_value_info(
        "anchor_indices", TensorProto.INT64, ["num_anchors"]
    )
    graph.input.append(anchor_input)

    del graph.output[:]
    graph.output.append(
        helper.make_tensor_value_info(
            "anchor_embeddings", TensorProto.FLOAT, ["batch_size", "num_anchors", 1024]
        )
    )

    _prune_unused_initializers(graph)
    model.ir_version = 9
    return model


def _prune_unused_initializers(graph: onnx.GraphProto) -> None:
    used = set()
    for n in graph.node:
        for inp in n.input:
            if inp:
                used.add(inp)
    kept_inits = [init for init in graph.initializer if init.name in used]
    del graph.initializer[:]
    graph.initializer.extend(kept_inits)


def _rewrite_matmul_integer_graph(
    base_model: onnx.ModelProto,
    mode: str,
) -> onnx.ModelProto:
    """
    mode: 'fp32', 'fp16', or 'q4'
    Replaces every DynamicQuantizeLinear (feeding MatMulInteger branches) with either direct FP32 pass-through
    or ONE Cast(-> FLOAT16) and replaces each MatMulInteger -> Cast -> Mul chain with MatMul(FP32),
    MatMul(FP16), or MatMulNBits(Q4, FP16), plus Cast(-> FLOAT32) for FP16-domain variants.
    """
    assert mode in ("fp32", "fp16", "q4"), f"Unsupported mode: {mode}"
    model = onnx.ModelProto()
    model.CopyFrom(base_model)
    graph = model.graph

    init_map = {init.name: init for init in graph.initializer}
    node_by_output = {}
    consumers = {}
    for n in graph.node:
        for out in n.output:
            if out:
                node_by_output[out] = n
        for inp in n.input:
            if inp:
                consumers.setdefault(inp, []).append(n)

    nodes_to_remove: set[int] = set()
    nodes_to_insert_before: dict[int, list[onnx.NodeProto]] = {}
    dql_cast_created: set[str] = set()
    new_initializers: list[onnx.TensorProto] = []
    node_idx_by_id = {id(n): i for i, n in enumerate(graph.node)}

    replaced_count = 0
    for idx, n in enumerate(graph.node):
        if n.op_type != "MatMulInteger":
            continue

        x_q_name, w_q_name, x_zp_name, w_zp_name = n.input
        mm_out_q = n.output[0]

        dql_node = node_by_output.get(x_q_name)
        if dql_node is None or dql_node.op_type != "DynamicQuantizeLinear":
            raise RuntimeError(f"Expected DynamicQuantizeLinear for {n.name}, got {dql_node}")

        x_fp32_name = dql_node.input[0]
        x_scale_name = dql_node.output[1]

        cast_after_mm = consumers[mm_out_q][0]
        if cast_after_mm.op_type != "Cast":
            raise RuntimeError(f"Expected Cast after {n.name}, got {cast_after_mm.op_type}")

        mul_out = consumers[cast_after_mm.output[0]][0]
        if mul_out.op_type != "Mul":
            raise RuntimeError(f"Expected output Mul after {cast_after_mm.name}, got {mul_out.op_type}")

        scale_mul = None
        for inp in mul_out.input:
            cand = node_by_output.get(inp)
            if cand is not None and cand.op_type == "Mul":
                scale_mul = cand
                break
        if scale_mul is None:
            raise RuntimeError(f"Could not find scale_mul for {n.name}")

        w_scale_name = None
        for inp in scale_mul.input:
            if inp != x_scale_name and inp in init_map:
                w_scale_name = inp
                break
        if w_scale_name is None:
            raise RuntimeError(f"Could not find weight scale initializer for {n.name}")

        # Mark old quantization chain nodes for removal
        nodes_to_remove.add(node_idx_by_id[id(dql_node)])
        nodes_to_remove.add(node_idx_by_id[id(n)])
        nodes_to_remove.add(node_idx_by_id[id(cast_after_mm)])
        nodes_to_remove.add(node_idx_by_id[id(scale_mul)])
        nodes_to_remove.add(node_idx_by_id[id(mul_out)])

        # Ensure ONE Cast(x_fp32 -> FLOAT16) node per DynamicQuantizeLinear when using FP16-domain ops
        x_in_name = x_fp32_name
        if mode != "fp32":
            x_in_name = f"{x_fp32_name}_fp16"
            if x_fp32_name not in dql_cast_created:
                dql_cast_created.add(x_fp32_name)
                dql_idx = node_idx_by_id[id(dql_node)]
                cast_in_node = helper.make_node(
                    "Cast",
                    inputs=[x_fp32_name],
                    outputs=[x_in_name],
                    name=f"{dql_node.name}_to_fp16",
                    to=TensorProto.FLOAT16,
                )
                nodes_to_insert_before.setdefault(dql_idx, []).append(cast_in_node)

        # Dequantize weight W_q [K, N] -> W_f32 [K, N]
        w_q = numpy_helper.to_array(init_map[w_q_name]).astype(np.float32)
        w_zp = numpy_helper.to_array(init_map[w_zp_name]).astype(np.float32)
        w_scale = numpy_helper.to_array(init_map[w_scale_name]).astype(np.float32)
        w_f32 = (w_q - w_zp) * w_scale  # shape [K, N]
        K, N = w_f32.shape

        y_fp32_name = mul_out.output[0]
        y_fp16_name = f"{y_fp32_name}_fp16"
        proj_prefix = n.name.replace("/MatMul_quant", "")

        if mode == "fp32":
            w_fp32_name = f"{w_q_name}_fp32"
            w_f32_c = np.ascontiguousarray(w_f32, dtype=np.float32)
            new_initializers.append(
                helper.make_tensor(
                    w_fp32_name,
                    TensorProto.FLOAT,
                    [K, N],
                    w_f32_c.tobytes(),
                    raw=True,
                )
            )
            mm_node = helper.make_node(
                "MatMul",
                inputs=[x_in_name, w_fp32_name],
                outputs=[y_fp32_name],
                name=f"{proj_prefix}/MatMul_fp32",
            )
            nodes_to_insert_before.setdefault(idx, []).append(mm_node)
        elif mode == "fp16":
            w_fp16_name = f"{w_q_name}_fp16"
            w_fp16 = w_f32.astype(np.float16)
            new_initializers.append(
                helper.make_tensor(
                    w_fp16_name,
                    TensorProto.FLOAT16,
                    [K, N],
                    w_fp16.tobytes(),
                    raw=True,
                )
            )
            mm_node = helper.make_node(
                "MatMul",
                inputs=[x_in_name, w_fp16_name],
                outputs=[y_fp16_name],
                name=f"{proj_prefix}/MatMul_fp16",
            )
            cast_out_node = helper.make_node(
                "Cast",
                inputs=[y_fp16_name],
                outputs=[y_fp32_name],
                name=f"{proj_prefix}/Cast_out_fp32",
                to=TensorProto.FLOAT,
            )
            nodes_to_insert_before.setdefault(idx, []).extend([mm_node, cast_out_node])
        else:
            if K % BLOCK_SIZE != 0:
                raise RuntimeError(f"K={K} not divisible by block_size={BLOCK_SIZE} on {n.name}")
            n_blocks = K // BLOCK_SIZE
            # MatMulNBits expects B layout for W^T shape [N, K]
            w_nk = np.ascontiguousarray(w_f32.T).reshape(N, n_blocks, BLOCK_SIZE)
            w_min = w_nk.min(axis=-1, keepdims=True)
            w_max = w_nk.max(axis=-1, keepdims=True)
            scales_f16 = np.maximum((w_max - w_min) / 15.0, 1e-6).astype(np.float16)
            scales_f32 = scales_f16.astype(np.float32)
            zp = np.round(-w_min / scales_f32).clip(0, 15).astype(np.uint8)
            q = np.round(w_nk / scales_f32 + zp.astype(np.float32)).clip(0, 15).astype(np.uint8)
            packed_b = np.ascontiguousarray((q[..., 0::2] | (q[..., 1::2] << 4)).astype(np.uint8))

            zp_2d = zp[..., 0]
            if n_blocks % 2 == 1:
                zp_2d = np.pad(zp_2d, ((0, 0), (0, 1)), constant_values=8)
            packed_zp = np.ascontiguousarray((zp_2d[:, 0::2] | (zp_2d[:, 1::2] << 4)).astype(np.uint8).reshape(-1))

            b_name = f"{w_q_name}_q4_b"
            s_name = f"{w_q_name}_q4_scales"
            z_name = f"{w_q_name}_q4_zp"
            new_initializers.extend([
                helper.make_tensor(b_name, TensorProto.UINT8, list(packed_b.shape), packed_b.tobytes(), raw=True),
                helper.make_tensor(s_name, TensorProto.FLOAT16, [N * n_blocks], scales_f16.reshape(-1).tobytes(), raw=True),
                helper.make_tensor(z_name, TensorProto.UINT8, list(packed_zp.shape), packed_zp.tobytes(), raw=True),
            ])
            mm_node = helper.make_node(
                "MatMulNBits",
                inputs=[x_in_name, b_name, s_name, z_name],
                outputs=[y_fp16_name],
                name=f"{proj_prefix}/MatMulNBits_q4",
                domain="com.microsoft",
                K=K,
                N=N,
                bits=4,
                block_size=BLOCK_SIZE,
                accuracy_level=4,
            )
            cast_out_node = helper.make_node(
                "Cast",
                inputs=[y_fp16_name],
                outputs=[y_fp32_name],
                name=f"{proj_prefix}/Cast_out_fp32",
                to=TensorProto.FLOAT,
            )
            nodes_to_insert_before.setdefault(idx, []).extend([mm_node, cast_out_node])
        replaced_count += 1

    rebuilt_nodes: list[onnx.NodeProto] = []
    for idx, orig in enumerate(graph.node):
        if idx in nodes_to_insert_before:
            rebuilt_nodes.extend(nodes_to_insert_before[idx])
        if idx not in nodes_to_remove:
            rebuilt_nodes.append(orig)

    # Topological sort to guarantee strict ONNX validity
    rebuilt_nodes = _toposort_nodes(rebuilt_nodes, {i.name for i in graph.initializer} | {i.name for i in new_initializers}, {i.name for i in graph.input})

    del graph.node[:]
    graph.node.extend(rebuilt_nodes)
    graph.initializer.extend(new_initializers)
    _prune_unused_initializers(graph)

    # Clear legacy stale value_info type assertions on replaced intermediate tensors
    del graph.value_info[:]
    model.ir_version = 9
    print(f"  [{mode}] Rewrote {replaced_count} MatMulInteger projections cleanly.")
    return model


def _toposort_nodes(
    nodes: list[onnx.NodeProto],
    initializer_names: set[str],
    graph_input_names: set[str],
) -> list[onnx.NodeProto]:
    known_tensors = set(initializer_names) | set(graph_input_names)
    producer_of = {}
    for idx, n in enumerate(nodes):
        for out in n.output:
            if out:
                producer_of[out] = idx

    in_degree = [0] * len(nodes)
    dependents: list[list[int]] = [[] for _ in nodes]
    for idx, n in enumerate(nodes):
        deps = set()
        for inp in n.input:
            if inp and inp not in known_tensors and inp in producer_of:
                p = producer_of[inp]
                if p != idx:
                    deps.add(p)
        in_degree[idx] = len(deps)
        for p in deps:
            dependents[p].append(idx)

    q = deque(i for i, deg in enumerate(in_degree) if deg == 0)
    ordered = []
    while q:
        u = q.popleft()
        ordered.append(nodes[u])
        for v in dependents[u]:
            in_degree[v] -= 1
            if in_degree[v] == 0:
                q.append(v)

    if len(ordered) != len(nodes):
        raise RuntimeError(f"Cycle or missing tensor during toposort: {len(ordered)} != {len(nodes)}")
    return ordered


def _save_model_with_external_data(model: onnx.ModelProto, onnx_path: Path) -> tuple[float, float]:
    data_name = onnx_path.name + "_data"
    data_path = onnx_path.with_name(data_name)
    for p in (onnx_path, data_path):
        if p.exists():
            p.unlink()

    onnx.save_model(
        model,
        str(onnx_path),
        save_as_external_data=True,
        all_tensors_to_one_file=True,
        location=data_name,
        size_threshold=1024,
        convert_attribute=False,
    )
    mb_onnx = onnx_path.stat().st_size / (1024 * 1024)
    mb_data = data_path.stat().st_size / (1024 * 1024) if data_path.exists() else 0.0
    return mb_onnx, mb_data


def _build_lbnl_prompt_and_anchors(
    tokenizer,
    query: str,
    documents: list[str],
) -> tuple[list[int], list[int]]:
    """
    Build official Jina reranker v3/v3.5 LBNL listwise prompt tokens and anchor indices:
      <|im_start|>user\n
      <|im_start|>passage\n{doc_i}<|embed_token|><|im_end|>\n ...
      <|im_start|>query\n{query}<|rerank_token|><|im_end|>\n
      <|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n
    """
    embed_id = tokenizer.token_to_id("<|embed_token|>")
    rerank_id = tokenizer.token_to_id("<|rerank_token|>")
    if embed_id is None or rerank_id is None:
        raise RuntimeError("Tokenizer missing <|embed_token|> or <|rerank_token|>")

    parts = [
        "<|im_start|>user\n"
        "You are a search relevance evaluator. Rank the candidate passages by relevance to the query.\n"
    ]
    for idx, doc in enumerate(documents):
        parts.append(f"<|im_start|>passage\n[{idx + 1}] {doc}<|embed_token|><|im_end|>\n")
    parts.append(f"<|im_start|>query\n{query}<|rerank_token|><|im_end|>\n")
    parts.append("<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n")
    prompt = "".join(parts)

    enc = tokenizer.encode(prompt, add_special_tokens=False)
    ids = list(enc.ids)
    doc_anchors = [i for i, tid in enumerate(ids) if tid == embed_id]
    query_anchors = [i for i, tid in enumerate(ids) if tid == rerank_id]
    if len(doc_anchors) != len(documents) or len(query_anchors) != 1:
        raise RuntimeError(
            f"Anchor mismatch: doc_anchors={len(doc_anchors)} vs {len(documents)}, query_anchors={len(query_anchors)}"
        )
    return ids, doc_anchors + query_anchors


def _score_from_anchor_embeddings(emb: np.ndarray) -> np.ndarray:
    """emb shape: [num_anchors, hidden_size], last row is query <|rerank_token|> embedding."""
    norms = np.linalg.norm(emb, axis=-1, keepdims=True)
    emb_n = emb / np.maximum(norms, 1e-12)
    docs = emb_n[:-1]
    qry = emb_n[-1]
    return docs @ qry


def _create_ort_session(onnx_path: Path, provider: str):
    import onnxruntime as ort

    so = ort.SessionOptions()
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    if provider == "DmlExecutionProvider":
        so.enable_mem_pattern = False
        so.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        providers = ["DmlExecutionProvider", "CPUExecutionProvider"]
    else:
        so.intra_op_num_threads = 4
        providers = ["CPUExecutionProvider"]

    t0 = time.perf_counter()
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=providers)
    load_ms = (time.perf_counter() - t0) * 1000.0
    active_eps = sess.get_providers()
    return sess, load_ms, active_eps


def _benchmark_variant(
    onnx_path: Path,
    provider: str,
    tokenizer,
    en_case: tuple[str, list[str]],
    zh_case: tuple[str, list[str]],
    seq_lengths: list[int],
    pad_token_id: int,
) -> dict:
    sess, load_ms, active_eps = _create_ort_session(onnx_path, provider)
    if provider == "DmlExecutionProvider" and "DmlExecutionProvider" not in active_eps:
        return {"error": f"DmlExecutionProvider not active: {active_eps}"}

    def run_tokens(ids: list[int], anchors: list[int]) -> np.ndarray:
        seq = len(ids)
        feed = {
            "input_ids": np.array([ids], dtype=np.int64),
            "attention_mask": np.ones((1, seq), dtype=np.int64),
            "position_ids": np.arange(seq, dtype=np.int64).reshape(1, seq),
            "anchor_indices": np.array(anchors, dtype=np.int64),
        }
        return sess.run(["anchor_embeddings"], feed)[0][0]

    # Warmup + EN / ZH parity cases
    en_ids, en_anc = _build_lbnl_prompt_and_anchors(tokenizer, *en_case)
    zh_ids, zh_anc = _build_lbnl_prompt_and_anchors(tokenizer, *zh_case)
    _ = run_tokens(en_ids, en_anc)

    t0 = time.perf_counter()
    en_emb = run_tokens(en_ids, en_anc)
    en_ms = (time.perf_counter() - t0) * 1000.0
    en_scores = _score_from_anchor_embeddings(en_emb)

    t0 = time.perf_counter()
    zh_emb = run_tokens(zh_ids, zh_anc)
    zh_ms = (time.perf_counter() - t0) * 1000.0
    zh_scores = _score_from_anchor_embeddings(zh_emb)

    # Synthetic sequence sweep for realistic Top-16 prefill cost
    latencies_ms = {}
    for seq in seq_lengths:
        dummy_ids = [151644] + [pad_token_id] * (seq - 2) + [151645]
        dummy_anchors = [min(32 + i * 24, seq - 2) for i in range(17)]
        feed = {
            "input_ids": np.array([dummy_ids], dtype=np.int64),
            "attention_mask": np.ones((1, seq), dtype=np.int64),
            "position_ids": np.arange(seq, dtype=np.int64).reshape(1, seq),
            "anchor_indices": np.array(dummy_anchors, dtype=np.int64),
        }
        # Warmup once per seq shape (triggers DML shader/workspace allocation)
        sess.run(["anchor_embeddings"], feed)
        times = []
        for _ in range(3):
            s = time.perf_counter()
            sess.run(["anchor_embeddings"], feed)
            times.append((time.perf_counter() - s) * 1000.0)
        latencies_ms[seq] = round(statistics.median(times), 2)

    del sess
    gc.collect()

    return {
        "provider": active_eps[0],
        "load_ms": round(load_ms, 1),
        "en_ms": round(en_ms, 1),
        "en_scores": [round(float(x), 4) for x in en_scores],
        "en_emb": en_emb,
        "zh_ms": round(zh_ms, 1),
        "zh_scores": [round(float(x), 4) for x in zh_scores],
        "zh_emb": zh_emb,
        "latencies_ms": latencies_ms,
    }


def _quantize_q8_reduce_range_from_fp16(model_dir: Path, en_case, zh_case, tokenizer, pad_token_id: int) -> tuple[Path, dict]:
    onnx_dir = model_dir / "onnx"
    fp16_path = onnx_dir / "model_fp16_dml.onnx"
    q8_cpu_path = onnx_dir / "model_q8_cpu.onnx"

    print(f"[Q8] Loading {fp16_path} and quantizing 196 MatMuls with AVX2-safe reduce_range INT8...")
    model = onnx.load(str(fp16_path), load_external_data=True)
    graph = model.graph
    init_map = {init.name: init for init in graph.initializer}
    node_by_output = {}
    consumers = {}
    for n in graph.node:
        for out in n.output:
            if out:
                node_by_output[out] = n
        for inp in n.input:
            if inp:
                consumers.setdefault(inp, []).append(n)

    node_idx_by_id = {id(n): i for i, n in enumerate(graph.node)}
    nodes_to_remove: set[int] = set()
    nodes_to_insert_before: dict[int, list[onnx.NodeProto]] = {}
    new_initializers: list[onnx.TensorProto] = []
    dql_outputs_by_input: dict[str, tuple[str, str, str]] = {}
    cast_in_to_remove_candidates: set[int] = set()
    replaced_matmul_nodes: set[int] = set()

    for idx, n in enumerate(graph.node):
        if n.op_type != "MatMul" or len(n.input) != 2:
            continue
        a_name, b_name = n.input
        b_init = init_map.get(b_name)
        if b_init is None or b_init.data_type != TensorProto.FLOAT16:
            continue
        cast_in = node_by_output.get(a_name)
        if cast_in is None or cast_in.op_type != "Cast":
            continue
        out_consumers = consumers.get(n.output[0], [])
        if len(out_consumers) != 1 or out_consumers[0].op_type != "Cast":
            continue
        cast_out = out_consumers[0]

        nodes_to_remove.add(idx)
        nodes_to_remove.add(node_idx_by_id[id(cast_out)])
        replaced_matmul_nodes.add(idx)
        cast_in_to_remove_candidates.add(node_idx_by_id[id(cast_in)])

        x_fp32_name = cast_in.input[0]
        if x_fp32_name not in dql_outputs_by_input:
            safe_prefix = f"{cast_in.name}_dql"
            xq, xs, xzp = f"{safe_prefix}_xq", f"{safe_prefix}_scale", f"{safe_prefix}_zp"
            nodes_to_insert_before.setdefault(node_idx_by_id[id(cast_in)], []).append(
                helper.make_node("DynamicQuantizeLinear", inputs=[x_fp32_name], outputs=[xq, xs, xzp], name=safe_prefix)
            )
            dql_outputs_by_input[x_fp32_name] = (xq, xs, xzp)
        else:
            xq, xs, xzp = dql_outputs_by_input[x_fp32_name]

        w_f32 = numpy_helper.to_array(b_init).astype(np.float32)
        K, N = w_f32.shape
        # reduce_range (7-bit INT8: -63..63) prevents x86 AVX2 vpdpbusd 16-bit accumulator overflow!
        w_scale = np.maximum(np.max(np.abs(w_f32), axis=0) / 63.0, 1e-8).astype(np.float32)
        w_q = np.ascontiguousarray(np.clip(np.round(w_f32 / w_scale), -63, 63).astype(np.int8))
        w_zp = np.zeros((), dtype=np.int8)

        proj_prefix = n.name.replace("/MatMul_fp16", "")
        wq_name, ws_name, wzp_name = f"{proj_prefix}/weight_qint8", f"{proj_prefix}/weight_scale", f"{proj_prefix}/weight_zp"
        new_initializers.extend([
            helper.make_tensor(wq_name, TensorProto.INT8, [K, N], w_q.tobytes(), raw=True),
            helper.make_tensor(ws_name, TensorProto.FLOAT, [N], w_scale.tobytes(), raw=True),
            helper.make_tensor(wzp_name, TensorProto.INT8, [], w_zp.tobytes(), raw=True),
        ])
        mm_q_out, mm_f_out, s_out, y_fp32_name = f"{proj_prefix}/MatMul_q_out", f"{proj_prefix}/MatMul_cast_out", f"{proj_prefix}/scale_mul_out", cast_out.output[0]
        nodes_to_insert_before.setdefault(idx, []).extend([
            helper.make_node("MatMulInteger", inputs=[xq, wq_name, xzp, wzp_name], outputs=[mm_q_out], name=f"{proj_prefix}/MatMulInteger"),
            helper.make_node("Cast", inputs=[mm_q_out], outputs=[mm_f_out], name=f"{proj_prefix}/Cast_i32_to_f32", to=TensorProto.FLOAT),
            helper.make_node("Mul", inputs=[xs, ws_name], outputs=[s_out], name=f"{proj_prefix}/Mul_scale"),
            helper.make_node("Mul", inputs=[mm_f_out, s_out], outputs=[y_fp32_name], name=f"{proj_prefix}/Mul_dequant"),
        ])

    for c_idx in cast_in_to_remove_candidates:
        c_node = graph.node[c_idx]
        if all(node_idx_by_id[id(cons)] in replaced_matmul_nodes for cons in consumers.get(c_node.output[0], [])):
            nodes_to_remove.add(c_idx)

    rebuilt_nodes = []
    for idx, orig in enumerate(graph.node):
        if idx in nodes_to_insert_before:
            rebuilt_nodes.extend(nodes_to_insert_before[idx])
        if idx not in nodes_to_remove:
            rebuilt_nodes.append(orig)
    rebuilt_nodes = _toposort_nodes(rebuilt_nodes, {i.name for i in graph.initializer} | {i.name for i in new_initializers}, {i.name for i in graph.input})
    del graph.node[:]
    graph.node.extend(rebuilt_nodes)
    graph.initializer.extend(new_initializers)
    _prune_unused_initializers(graph)
    del graph.value_info[:]
    model.ir_version = 9
    q8_o, q8_d = _save_model_with_external_data(model, q8_cpu_path)
    del model
    gc.collect()
    print(f"      Saved reduce_range Q8 CPU: {q8_o + q8_d:.2f} MB")
    q8_res = _benchmark_variant(q8_cpu_path, "CPUExecutionProvider", tokenizer, en_case, zh_case, [160, 224, 256, 320, 512], pad_token_id)
    q8_res["size_mb"] = round(q8_o + q8_d, 2)
    return q8_cpu_path, q8_res


def _export_q4_from_fp16(model_dir: Path, en_case, zh_case, tokenizer, pad_token_id: int) -> tuple[Path, dict, dict]:
    onnx_dir = model_dir / "onnx"
    fp16_path = onnx_dir / "model_fp16_dml.onnx"
    q4_path = onnx_dir / "model_q4_dml.onnx"

    print(f"[Q4] Loading {fp16_path} and packing 196 FP16 MatMuls into MatMulNBits(bits=4, block=32)...")
    model = onnx.load(str(fp16_path), load_external_data=True)
    graph = model.graph
    init_map = {init.name: init for init in graph.initializer}
    node_by_output = {}
    for n in graph.node:
        for out in n.output:
            if out:
                node_by_output[out] = n

    node_idx_by_id = {id(n): i for i, n in enumerate(graph.node)}
    nodes_to_remove: set[int] = set()
    nodes_to_insert_before: dict[int, list[onnx.NodeProto]] = {}
    new_initializers: list[onnx.TensorProto] = []

    for idx, n in enumerate(graph.node):
        if n.op_type != "MatMul" or len(n.input) != 2:
            continue
        a_name, b_name = n.input
        b_init = init_map.get(b_name)
        if b_init is None or b_init.data_type != TensorProto.FLOAT16:
            continue
        cast_in = node_by_output.get(a_name)
        if cast_in is None or cast_in.op_type != "Cast":
            continue

        w_f32 = numpy_helper.to_array(b_init).astype(np.float32)
        K, N = w_f32.shape
        if K % BLOCK_SIZE != 0:
            raise RuntimeError(f"K={K} not divisible by {BLOCK_SIZE} on {n.name}")
        n_blocks = K // BLOCK_SIZE
        w_nk = np.ascontiguousarray(w_f32.T).reshape(N, n_blocks, BLOCK_SIZE)
        w_min = w_nk.min(axis=-1, keepdims=True)
        w_max = w_nk.max(axis=-1, keepdims=True)
        scales_f16 = np.maximum((w_max - w_min) / 15.0, 1e-6).astype(np.float16)
        scales_f32 = scales_f16.astype(np.float32)
        zp = np.round(-w_min / scales_f32).clip(0, 15).astype(np.uint8)
        q = np.round(w_nk / scales_f32 + zp.astype(np.float32)).clip(0, 15).astype(np.uint8)
        packed_b = np.ascontiguousarray((q[..., 0::2] | (q[..., 1::2] << 4)).astype(np.uint8))

        zp_2d = zp[..., 0]
        if n_blocks % 2 == 1:
            zp_2d = np.pad(zp_2d, ((0, 0), (0, 1)), constant_values=8)
        packed_zp = np.ascontiguousarray((zp_2d[:, 0::2] | (zp_2d[:, 1::2] << 4)).astype(np.uint8).reshape(-1))

        proj_prefix = n.name.replace("/MatMul_fp16", "")
        b_name_q4, s_name_q4, z_name_q4 = f"{proj_prefix}/q4_b", f"{proj_prefix}/q4_scales", f"{proj_prefix}/q4_zp"
        new_initializers.extend([
            helper.make_tensor(b_name_q4, TensorProto.UINT8, list(packed_b.shape), packed_b.tobytes(), raw=True),
            helper.make_tensor(s_name_q4, TensorProto.FLOAT16, [N * n_blocks], scales_f16.reshape(-1).tobytes(), raw=True),
            helper.make_tensor(z_name_q4, TensorProto.UINT8, list(packed_zp.shape), packed_zp.tobytes(), raw=True),
        ])
        nodes_to_remove.add(idx)
        nodes_to_insert_before.setdefault(idx, []).append(
            helper.make_node(
                "MatMulNBits",
                inputs=[a_name, b_name_q4, s_name_q4, z_name_q4],
                outputs=[n.output[0]],
                name=f"{proj_prefix}/MatMulNBits_q4",
                domain="com.microsoft",
                K=K,
                N=N,
                bits=4,
                block_size=BLOCK_SIZE,
                accuracy_level=4,
            )
        )

    rebuilt_nodes = []
    for idx, orig in enumerate(graph.node):
        if idx in nodes_to_insert_before:
            rebuilt_nodes.extend(nodes_to_insert_before[idx])
        if idx not in nodes_to_remove:
            rebuilt_nodes.append(orig)
    rebuilt_nodes = _toposort_nodes(rebuilt_nodes, {i.name for i in graph.initializer} | {i.name for i in new_initializers}, {i.name for i in graph.input})
    del graph.node[:]
    graph.node.extend(rebuilt_nodes)
    graph.initializer.extend(new_initializers)
    _prune_unused_initializers(graph)
    del graph.value_info[:]
    model.ir_version = 9
    q4_o, q4_d = _save_model_with_external_data(model, q4_path)
    del model
    gc.collect()
    print(f"      Saved Q4 DML: {q4_o + q4_d:.2f} MB")
    seqs = [160, 224, 256, 320, 512]
    q4_dml_res = _benchmark_variant(q4_path, "DmlExecutionProvider", tokenizer, en_case, zh_case, seqs, pad_token_id)
    q4_dml_res["size_mb"] = round(q4_o + q4_d, 2)
    q4_cpu_res = _benchmark_variant(q4_path, "CPUExecutionProvider", tokenizer, en_case, zh_case, [160, 256], pad_token_id)
    return q4_path, q4_dml_res, q4_cpu_res


def _export_from_fp16(model_dir: Path, eval_q4: bool = False) -> int:
    from tokenizers import Tokenizer

    onnx_dir = model_dir / "onnx"
    fp16_path = onnx_dir / "model_fp16_dml.onnx"
    if not fp16_path.exists():
        print(f"ERROR: Missing FP16 model: {fp16_path}", file=sys.stderr)
        return 1

    tokenizer = Tokenizer.from_file(str(model_dir / "tokenizer.json"))
    cfg = json.loads((model_dir / "config.json").read_text(encoding="utf-8"))
    pad_token_id = int(cfg.get("pad_token_id", 151643))

    en_case = (
        "benefits of green tea polyphenols",
        [
            "Green tea catechins and EGCG polyphenols provide antioxidant cardiovascular benefits.",
            "Quarterly GAAP financial balance sheet overview for municipal utilities.",
            "绿茶中的茶多酚与儿茶素具有抗氧化与心血管保护作用。",
            "Windows firewall inbound rule configuration guide for enterprise SMB shares.",
        ],
    )
    zh_case = (
        "电子病历六级评审标准核心要求",
        [
            "国家卫健委电子病历系统功能应用水平分级评价六级要求实现全院级临床数据中心、闭环管理及高级临床决策支持。",
            "今日食堂午餐供应红烧牛肉面、清炒西兰花与水果拼盘。",
            "三级公立医院在推进电子病历六级评审时需重点打通检验检查、手术麻醉与护理闭环记录。",
            "Nvidia RTX driver update release notes for DirectX 12 shader model 6.8.",
        ],
    )
    dml_res = _benchmark_variant(fp16_path, "DmlExecutionProvider", tokenizer, en_case, zh_case, [160, 224, 256, 320, 512], pad_token_id)
    print(f"  [DML FP16] load={dml_res['load_ms']}ms seq={dml_res['latencies_ms']} en={dml_res['en_scores']} zh={dml_res['zh_scores']}")

    if eval_q4:
        q4_path, q4_dml, q4_cpu = _export_q4_from_fp16(model_dir, en_case, zh_case, tokenizer, pad_token_id)
        if "error" not in q4_dml:
            cos_en = float(np.dot(dml_res["en_emb"].ravel(), q4_dml["en_emb"].ravel()) / (np.linalg.norm(dml_res["en_emb"]) * np.linalg.norm(q4_dml["en_emb"])))
            cos_zh = float(np.dot(dml_res["zh_emb"].ravel(), q4_dml["zh_emb"].ravel()) / (np.linalg.norm(dml_res["zh_emb"]) * np.linalg.norm(q4_dml["zh_emb"])))
            print(f"  [DML Q4  ] size={q4_dml['size_mb']}MB load={q4_dml['load_ms']}ms seq={q4_dml['latencies_ms']} cos_vs_fp16=(EN:{cos_en:.6f}, ZH:{cos_zh:.6f}) en={q4_dml['en_scores']} zh={q4_dml['zh_scores']}")
        else:
            print(f"  [DML Q4  ] ERROR: {q4_dml['error']}")
        if "error" not in q4_cpu:
            print(f"  [CPU Q4  ] load={q4_cpu['load_ms']}ms seq={q4_cpu['latencies_ms']} en={q4_cpu['en_scores']} zh={q4_cpu['zh_scores']}")
        else:
            print(f"  [CPU Q4  ] ERROR: {q4_cpu['error']}")

    q8_path, q8_res = _quantize_q8_reduce_range_from_fp16(model_dir, en_case, zh_case, tokenizer, pad_token_id)
    cos_en_q8 = float(np.dot(dml_res["en_emb"].ravel(), q8_res["en_emb"].ravel()) / (np.linalg.norm(dml_res["en_emb"]) * np.linalg.norm(q8_res["en_emb"])))
    cos_zh_q8 = float(np.dot(dml_res["zh_emb"].ravel(), q8_res["zh_emb"].ravel()) / (np.linalg.norm(dml_res["zh_emb"]) * np.linalg.norm(q8_res["zh_emb"])))
    print(f"  [CPU Q8rr] size={q8_res['size_mb']}MB load={q8_res['load_ms']}ms seq={q8_res['latencies_ms']} cos_vs_fp16=(EN:{cos_en_q8:.6f}, ZH:{cos_zh_q8:.6f}) en={q8_res['en_scores']} zh={q8_res['zh_scores']}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Optimize jina-reranker-v3.5-ONNX for DirectML.")
    parser.add_argument("--model-dir", type=Path, default=DEFAULT_MODEL_DIR)
    parser.add_argument("--keep-all", action="store_true", help="Keep both fp16 and q4 DML variants.")
    parser.add_argument("--export-q8-from-fp16", action="store_true", help="Export compact CPU Q8 graph from existing model_fp16_dml.onnx.")
    parser.add_argument("--export-q4-from-fp16", action="store_true", help="Export & evaluate both Q4 DML and Q8 CPU from existing model_fp16_dml.onnx.")
    args = parser.parse_args()

    model_dir = args.model_dir.resolve()
    if args.export_q8_from_fp16 or args.export_q4_from_fp16:
        return _export_from_fp16(model_dir, eval_q4=args.export_q4_from_fp16)
    onnx_dir = model_dir / "onnx"
    src_onnx = onnx_dir / "model_q8.onnx"
    if not src_onnx.exists():
        print(f"ERROR: Missing source model: {src_onnx}", file=sys.stderr)
        return 1

    from tokenizers import Tokenizer
    tokenizer = Tokenizer.from_file(str(model_dir / "tokenizer.json"))
    cfg = json.loads((model_dir / "config.json").read_text(encoding="utf-8"))
    pad_token_id = int(cfg.get("pad_token_id", 151643))

    print(f"[1/4] Loading source Q8 model from {src_onnx}...")
    t0 = time.perf_counter()
    raw_model = onnx.load(str(src_onnx), load_external_data=True)
    print(f"      Loaded in {(time.perf_counter() - t0):.2f}s ({len(raw_model.graph.node)} nodes).")

    print("[2/4] Stripping /lm_head/* and appending anchor_indices -> Gather(axis=1)...")
    trimmed_q8 = _strip_lm_head_and_add_anchor_gather(raw_model)

    with tempfile.TemporaryDirectory(prefix="winsight_reranker_q8_") as tmp_dir:
        q8_trim_path = Path(tmp_dir) / "model_q8_trimmed.onnx"
        q8_copy = onnx.ModelProto()
        q8_copy.CopyFrom(trimmed_q8)
        q8_onnx_mb, q8_data_mb = _save_model_with_external_data(q8_copy, q8_trim_path)
        del q8_copy
        print(f"      Trimmed Q8 (temp ref): {q8_onnx_mb:.2f} MB + {q8_data_mb:.2f} MB = {q8_onnx_mb + q8_data_mb:.2f} MB")

        fp16_path = onnx_dir / "model_fp16_dml.onnx"
        q4_path = onnx_dir / "model_q4_dml.onnx"

        fp32_ref_path = Path(tmp_dir) / "model_fp32_ref.onnx"
        print("[3/4] Exporting FP32 parity ref + DirectML FP16 and Q4 variants...")
        fp32_model = _rewrite_matmul_integer_graph(trimmed_q8, "fp32")
        _save_model_with_external_data(fp32_model, fp32_ref_path)
        del fp32_model
        gc.collect()

        fp16_model = _rewrite_matmul_integer_graph(trimmed_q8, "fp16")
        fp16_mb_o, fp16_mb_d = _save_model_with_external_data(fp16_model, fp16_path)
        print(f"      FP16 DML: {fp16_mb_o:.2f} MB + {fp16_mb_d:.2f} MB = {fp16_mb_o + fp16_mb_d:.2f} MB")
        del fp16_model
        gc.collect()

        q4_model = _rewrite_matmul_integer_graph(trimmed_q8, "q4")
        q4_mb_o, q4_mb_d = _save_model_with_external_data(q4_model, q4_path)
        print(f"      Q4   DML: {q4_mb_o:.2f} MB + {q4_mb_d:.2f} MB = {q4_mb_o + q4_mb_d:.2f} MB")
        del q4_model
        gc.collect()

        en_case = (
            "benefits of green tea polyphenols",
            [
                "Green tea catechins and EGCG polyphenols provide antioxidant cardiovascular benefits.",
                "Quarterly GAAP financial balance sheet overview for municipal utilities.",
                "绿茶中的茶多酚与儿茶素具有抗氧化与心血管保护作用。",
                "Windows firewall inbound rule configuration guide for enterprise SMB shares.",
            ],
        )
        zh_case = (
            "电子病历六级评审标准核心要求",
            [
                "国家卫健委电子病历系统功能应用水平分级评价六级要求实现全院级临床数据中心、闭环管理及高级临床决策支持。",
                "今日食堂午餐供应红烧牛肉面、清炒西兰花与水果拼盘。",
                "三级公立医院在推进电子病历六级评审时需重点打通检验检查、手术麻醉与护理闭环记录。",
                "Nvidia RTX driver update release notes for DirectX 12 shader model 6.8.",
            ],
        )
        seq_lengths = [256, 512, 1024, 1536]

        print("[4/4] Benchmarking exact FP32 ref vs CPU Q8 vs DML FP16 vs DML Q4...")
        ref_fp32 = _benchmark_variant(fp32_ref_path, "CPUExecutionProvider", tokenizer, en_case, zh_case, [], pad_token_id)
        print(f"  [CPU FP32  ] load={ref_fp32['load_ms']}ms en={ref_fp32['en_scores']} zh={ref_fp32['zh_scores']}")
        ref_q8 = _benchmark_variant(q8_trim_path, "CPUExecutionProvider", tokenizer, en_case, zh_case, seq_lengths, pad_token_id)
        print(f"  [CPU Q8    ] load={ref_q8['load_ms']}ms seq={ref_q8['latencies_ms']} en={ref_q8['en_scores']} zh={ref_q8['zh_scores']}")

        fp16_res = _benchmark_variant(fp16_path, "DmlExecutionProvider", tokenizer, en_case, zh_case, seq_lengths, pad_token_id)
        if "error" not in fp16_res:
            fp16_cos_en = float(np.dot(ref_fp32["en_emb"].ravel(), fp16_res["en_emb"].ravel()) / (np.linalg.norm(ref_fp32["en_emb"]) * np.linalg.norm(fp16_res["en_emb"])))
            fp16_cos_zh = float(np.dot(ref_fp32["zh_emb"].ravel(), fp16_res["zh_emb"].ravel()) / (np.linalg.norm(ref_fp32["zh_emb"]) * np.linalg.norm(fp16_res["zh_emb"])))
            fp16_res["cos_en"] = round(fp16_cos_en, 7)
            fp16_res["cos_zh"] = round(fp16_cos_zh, 7)
            print(f"  [DML FP16  ] load={fp16_res['load_ms']}ms seq={fp16_res['latencies_ms']} cos_fp32=(EN:{fp16_res['cos_en']}, ZH:{fp16_res['cos_zh']}) en={fp16_res['en_scores']} zh={fp16_res['zh_scores']}")
        else:
            print(f"  [DML FP16  ] ERROR: {fp16_res['error']}")

        q4_res = _benchmark_variant(q4_path, "DmlExecutionProvider", tokenizer, en_case, zh_case, seq_lengths, pad_token_id)
        if "error" not in q4_res:
            q4_cos_en = float(np.dot(ref_fp32["en_emb"].ravel(), q4_res["en_emb"].ravel()) / (np.linalg.norm(ref_fp32["en_emb"]) * np.linalg.norm(q4_res["en_emb"])))
            q4_cos_zh = float(np.dot(ref_fp32["zh_emb"].ravel(), q4_res["zh_emb"].ravel()) / (np.linalg.norm(ref_fp32["zh_emb"]) * np.linalg.norm(q4_res["zh_emb"])))
            q4_res["cos_en"] = round(q4_cos_en, 7)
            q4_res["cos_zh"] = round(q4_cos_zh, 7)
            print(f"  [DML Q4    ] load={q4_res['load_ms']}ms seq={q4_res['latencies_ms']} cos_fp32=(EN:{q4_res['cos_en']}, ZH:{q4_res['cos_zh']}) en={q4_res['en_scores']} zh={q4_res['zh_scores']}")
        else:
            print(f"  [DML Q4    ] ERROR: {q4_res['error']}")

        # Evaluate parity & latency against exact FP32 baseline
        candidates = []
        for name, path, res, total_mb in [
            ("fp16_dml", fp16_path, fp16_res, fp16_mb_o + fp16_mb_d),
            ("q4_dml", q4_path, q4_res, q4_mb_o + q4_mb_d),
        ]:
            if "error" in res:
                continue
            en_rank = list(np.argsort(-np.array(res["en_scores"])))
            zh_rank = list(np.argsort(-np.array(res["zh_scores"])))
            ref_en_rank = list(np.argsort(-np.array(ref_fp32["en_scores"])))
            ref_zh_rank = list(np.argsort(-np.array(ref_fp32["zh_scores"])))
            if res["cos_en"] >= 0.985 and res["cos_zh"] >= 0.985 and en_rank == ref_en_rank and zh_rank == ref_zh_rank:
                score_ms = res["latencies_ms"][512] + res["latencies_ms"][1024]
                candidates.append((score_ms, total_mb, name, path, res))

        if not candidates:
            print("ERROR: Neither DML variant passed FP32 parity >= 0.985 and exact ranking match!", file=sys.stderr)
            return 2

        candidates.sort(key=lambda t: (t[0], t[1]))
        _, winner_mb, winner_name, winner_path, winner_res = candidates[0]
        print(f"  ==> WINNER: {winner_name} ({winner_path.name}, {winner_mb:.2f} MB, seq=512: {winner_res['latencies_ms'][512]} ms, seq=1024: {winner_res['latencies_ms'][1024]} ms)")

        # Verify CPU fallback executes cleanly on winner too
        cpu_fb = _benchmark_variant(winner_path, "CPUExecutionProvider", tokenizer, en_case, zh_case, [256, 512], pad_token_id)
        print(f"  [Winner on CPU Fallback] load={cpu_fb['load_ms']}ms seq={cpu_fb['latencies_ms']} en={cpu_fb['en_scores']}")

        if not args.keep_all:
            for p in (fp16_path, q4_path):
                if p != winner_path:
                    for del_p in (p, p.with_name(p.name + "_data")):
                        if del_p.exists():
                            del_p.unlink()
                            print(f"  Removed non-winning variant: {del_p.name}")

        manifest = {
            "schemaVersion": 2,
            "architecture": "jina_reranker_v3_listwise",
            "modelName": "Younicorn/jina-reranker-v3.5-ONNX",
            "modelFile": f"onnx/{winner_path.name}",
            "tokenizerFile": "tokenizer.json",
            "preferredProvider": "DirectML",
            "fallbackProvider": "CPU",
            "variant": winner_name,
            "totalSizeMb": round(winner_mb, 2),
            "maxLength": 2048,
            "maxPromptTokens": 640,
            "maxCandidatesPerBatch": 12,
            "padTokenId": pad_token_id,
            "embedTokenId": int(tokenizer.token_to_id("<|embed_token|>")),
            "rerankTokenId": int(tokenizer.token_to_id("<|rerank_token|>")),
            "imStartTokenId": int(tokenizer.token_to_id("<|im_start|>")),
            "imEndTokenId": int(tokenizer.token_to_id("<|im_end|>")),
            "inputs": {
                "inputIds": "input_ids",
                "attentionMask": "attention_mask",
                "positionIds": "position_ids",
                "anchorIndices": "anchor_indices",
            },
            "outputName": "anchor_embeddings",
            "benchmark": {
                "winnerDmlLatenciesMs": winner_res["latencies_ms"],
                "winnerCosineEnVsFp32": winner_res["cos_en"],
                "winnerCosineZhVsFp32": winner_res["cos_zh"],
                "cpuQ8LatenciesMs": ref_q8["latencies_ms"],
                "winnerCpuFallbackLatenciesMs": cpu_fb["latencies_ms"],
            },
        }
        manifest_path = model_dir / "reranker-manifest.json"
        manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"  Wrote manifest: {manifest_path}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
