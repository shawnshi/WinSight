"""Build clean A16W8 ONNX graphs for AMD XDNA 2 NPU (VitisAI target=X2) from RyzenAI FP32 assets.

Reads:
  models/RyzenAI/onnx/model_text_s256.onnx
  models/RyzenAI/onnx/vision_encoder_static_140.onnx

Writes (single-file self-contained ONNX, opset 21):
  models/RyzenAI/onnx/model_text_s256_npu_a16w8.onnx
  models/RyzenAI/onnx/vision_pre_140.onnx
  models/RyzenAI/onnx/vision_trunk_140_npu_a16w8.onnx
  models/RyzenAI/onnx/vision_post_140.onnx

Usage:
  & "C:/Program Files/RyzenAI/ryzen-ai-1.9.0/Scripts/python.exe" scripts/build-ryzenai-x2-npu-assets.py
"""
from __future__ import annotations

import argparse
import os
import tempfile
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
import onnxruntime as ort


def _cosine(a: np.ndarray, b: np.ndarray) -> float:
    a64 = a.astype(np.float64).ravel()
    b64 = b.astype(np.float64).ravel()
    na = float(np.linalg.norm(a64))
    nb = float(np.linalg.norm(b64))
    if na == 0.0 or nb == 0.0:
        return 0.0
    return float(np.dot(a64, b64) / (na * nb))


def _qparams_u16(lo: float, hi: float) -> tuple[np.float32, np.uint16]:
    lo = min(float(lo), 0.0)
    hi = max(float(hi), 0.0)
    span = max(hi - lo, 1e-8)
    scale = span / 65535.0
    zp = int(np.clip(round(-lo / scale), 0, 65535))
    return np.float32(scale), np.uint16(zp)


def _prune_to_outputs(nodes: list[onnx.NodeProto], output_names: list[str]) -> list[onnx.NodeProto]:
    node_by_out = {o: n for n in nodes for o in n.output if o}
    stack = list(output_names)
    kept: set[int] = set()
    while stack:
        t = stack.pop()
        n = node_by_out.get(t)
        if n is not None and id(n) not in kept:
            kept.add(id(n))
            for inp in n.input:
                if inp:
                    stack.append(inp)
    return [n for n in nodes if id(n) in kept]


def _set_static_dim(dim, value: int) -> None:
    dim.ClearField("dim_param")
    dim.dim_value = value


def _ensure_opset(model: onnx.ModelProto, min_opset: int = 21) -> None:
    found = False
    for imp in model.opset_import:
        if imp.domain == "":
            if imp.version < min_opset:
                imp.version = min_opset
            found = True
    if not found:
        model.opset_import.append(helper.make_opsetid("", min_opset))


def _load_inline_initializers(model: onnx.ModelProto, inits_arr: dict[str, np.ndarray], used_names: set[str]) -> list[onnx.TensorProto]:
    out = []
    seen = set()
    for init in model.graph.initializer:
        if init.name in used_names and init.name not in seen:
            seen.add(init.name)
            arr = inits_arr.get(init.name)
            if arr is not None:
                out.append(numpy_helper.from_array(arr, name=init.name))
            else:
                out.append(init)
    return out


def _calibrate_and_quantize_a16w8(
    model: onnx.ModelProto,
    inits_arr: dict[str, np.ndarray],
    target_mms: list[tuple[int, onnx.NodeProto, np.ndarray]],
    calib_feeds: list[dict[str, np.ndarray]],
    prefix: str,
    batch_seq_shape: tuple[int, int],
) -> None:
    """Calibrate activations for target_mms, rewrite them to A16W8 QDQ, and inject static value_info."""
    obs_names = sorted({n.input[0] for _, n, _ in target_mms} | {n.output[0] for _, n, _ in target_mms})

    # Write temporary FP32 model with all target inputs/outputs exposed for calibration.
    m_probe = onnx.ModelProto()
    m_probe.CopyFrom(model)
    for nm in obs_names:
        m_probe.graph.output.append(helper.make_tensor_value_info(nm, TensorProto.FLOAT, None))

    mins = {k: np.inf for k in obs_names}
    maxs = {k: -np.inf for k in obs_names}
    with tempfile.TemporaryDirectory(prefix="ws_cal_") as tmpdir:
        cal_path = os.path.join(tmpdir, "cal.onnx")
        onnx.save(m_probe, cal_path)
        so = ort.SessionOptions()
        so.intra_op_num_threads = 8
        sess = ort.InferenceSession(cal_path, sess_options=so, providers=["CPUExecutionProvider"])
        for feed in calib_feeds:
            outs = sess.run(obs_names, feed)
            for k, arr in zip(obs_names, outs):
                lo = float(np.min(arr))
                hi = float(np.max(arr))
                if lo < mins[k]:
                    mins[k] = lo
                if hi > maxs[k]:
                    maxs[k] = hi

    target_by_id = {id(n): (idx, w) for idx, n, w in target_mms}
    new_nodes: list[onnx.NodeProto] = []
    added_inits: list[onnx.TensorProto] = []
    vi_entries: dict[str, tuple[int, list[int]]] = {}
    b_dim, s_dim = batch_seq_shape

    for n in model.graph.node:
        if id(n) not in target_by_id:
            new_nodes.append(n)
            continue
        idx, w = target_by_id[id(n)]
        k_dim, n_dim = int(w.shape[0]), int(w.shape[1])
        pfx = f"{prefix}_{idx}"

        a_s, a_zp = _qparams_u16(mins[n.input[0]], maxs[n.input[0]])
        y_s, y_zp = _qparams_u16(mins[n.output[0]], maxs[n.output[0]])
        w_abs = max(float(np.max(np.abs(w))), 1e-8)
        w_s = np.float32(w_abs / 127.0)
        w_q = np.clip(np.round(w / w_s), -127, 127).astype(np.int8)
        w_zp = np.int8(0)

        for nm, arr in [
            (f"{pfx}_as", a_s),
            (f"{pfx}_az", a_zp),
            (f"{pfx}_ys", y_s),
            (f"{pfx}_yz", y_zp),
            (f"{pfx}_ws", w_s),
            (f"{pfx}_wz", w_zp),
            (f"{pfx}_wq", w_q),
        ]:
            added_inits.append(numpy_helper.from_array(np.array(arr), name=nm))

        aq_in = n.input[0]
        aq = f"{pfx}_aq"
        adq = f"{pfx}_adq"
        wdq = f"{pfx}_wdq"
        raw = f"{pfx}_raw"
        yq = f"{pfx}_yq"
        ydq_out = n.output[0]

        new_nodes.extend(
            [
                helper.make_node("QuantizeLinear", [aq_in, f"{pfx}_as", f"{pfx}_az"], [aq], name=f"{pfx}_a_Q"),
                helper.make_node("DequantizeLinear", [aq, f"{pfx}_as", f"{pfx}_az"], [adq], name=f"{pfx}_a_DQ"),
                helper.make_node("DequantizeLinear", [f"{pfx}_wq", f"{pfx}_ws", f"{pfx}_wz"], [wdq], name=f"{pfx}_w_DQ"),
                helper.make_node("MatMul", [adq, wdq], [raw], name=f"{pfx}_MM"),
                helper.make_node("QuantizeLinear", [raw, f"{pfx}_ys", f"{pfx}_yz"], [yq], name=f"{pfx}_y_Q"),
                helper.make_node("DequantizeLinear", [yq, f"{pfx}_ys", f"{pfx}_yz"], [ydq_out], name=f"{pfx}_y_DQ"),
            ]
        )

        # Explicit static value_info ensures VitisAI X2 TransferQDQMatMulToConv2d captures all MatMuls.
        vi_entries[aq_in] = (TensorProto.FLOAT, [b_dim, s_dim, k_dim])
        vi_entries[aq] = (TensorProto.UINT16, [b_dim, s_dim, k_dim])
        vi_entries[adq] = (TensorProto.FLOAT, [b_dim, s_dim, k_dim])
        vi_entries[wdq] = (TensorProto.FLOAT, [k_dim, n_dim])
        vi_entries[raw] = (TensorProto.FLOAT, [b_dim, s_dim, n_dim])
        vi_entries[yq] = (TensorProto.UINT16, [b_dim, s_dim, n_dim])
        vi_entries[ydq_out] = (TensorProto.FLOAT, [b_dim, s_dim, n_dim])

    used_names = {inp for n in new_nodes for inp in n.input if inp}
    kept_orig_inits = [i for i in model.graph.initializer if i.name in used_names]
    model.graph.ClearField("node")
    model.graph.node.extend(new_nodes)
    model.graph.ClearField("initializer")
    model.graph.initializer.extend(kept_orig_inits + added_inits)
    model.graph.ClearField("value_info")
    for nm, (dt, sh) in vi_entries.items():
        model.graph.value_info.append(helper.make_tensor_value_info(nm, dt, sh))
    _ensure_opset(model, 21)


def _text_calibration_feeds() -> list[dict[str, np.ndarray]]:
    # Diverse token sequences spanning lengths 6..256 (special BOS=2, EOS=1, common vocab ranges).
    rng = np.random.default_rng(2026)
    base_seqs = [
        [2, 236777, 1345, 590, 8821, 14567, 236761, 1],
        [2, 236777, 1345, 590, 8821, 14567, 236761, 4421, 9012, 1],
        [2, 4820, 19201, 33112, 9981, 4412, 7710, 1],
        [2] + rng.integers(500, 120000, size=30).tolist() + [1],
        [2] + rng.integers(500, 220000, size=62).tolist() + [1],
        [2] + rng.integers(500, 220000, size=126).tolist() + [1],
        [2] + rng.integers(500, 250000, size=190).tolist() + [1],
        [2] + rng.integers(500, 250000, size=254).tolist() + [1],
        [2] + rng.integers(230000, 255000, size=94).tolist() + [1],
        [2] + rng.integers(50, 5000, size=48).tolist() + [1],
        [2, 108, 650, 2400, 19800, 45120, 189200, 1],
        [2] + rng.integers(1000, 80000, size=220).tolist() + [1],
    ]
    feeds = []
    for seq in base_seqs:
        ids = np.zeros((1, 256), dtype=np.int64)
        mask = np.zeros((1, 256), dtype=np.int64)
        n = min(len(seq), 256)
        ids[0, :n] = seq[:n]
        mask[0, :n] = 1
        feeds.append({"input_ids": ids, "attention_mask": mask})
    return feeds


def _text_calibration_feeds_shaped(batch_size: int, seq_len: int, num_batches: int = 8) -> list[dict[str, np.ndarray]]:
    rng = np.random.default_rng(2026)
    base_seqs = [
        [2, 236777, 1345, 590, 8821, 14567, 236761, 1],
        [2, 236777, 1345, 590, 8821, 14567, 236761, 4421, 9012, 1],
        [2, 4820, 19201, 33112, 9981, 4412, 7710, 1],
        [2] + rng.integers(500, 120000, size=max(4, min(30, seq_len - 2))).tolist() + [1],
        [2] + rng.integers(500, 220000, size=max(4, min(62, seq_len - 2))).tolist() + [1],
        [2] + rng.integers(500, 220000, size=max(4, min(94, seq_len - 2))).tolist() + [1],
        [2] + rng.integers(500, 250000, size=max(4, seq_len - 2)).tolist() + [1],
        [2] + rng.integers(230000, 255000, size=max(4, min(94, seq_len - 2))).tolist() + [1],
        [2] + rng.integers(50, 5000, size=max(4, min(48, seq_len - 2))).tolist() + [1],
        [2, 108, 650, 2400, 19800, 45120, 189200, 1],
        [2] + rng.integers(1000, 80000, size=max(4, min(seq_len - 2, 112))).tolist() + [1],
        [2] + rng.integers(1000, 250000, size=max(4, min(seq_len - 2, 120))).tolist() + [1],
    ]
    feeds = []
    cursor = 0
    for _ in range(num_batches):
        ids = np.zeros((batch_size, seq_len), dtype=np.int64)
        mask = np.zeros((batch_size, seq_len), dtype=np.int64)
        for r in range(batch_size):
            seq = base_seqs[cursor % len(base_seqs)]
            cursor += 1
            n = min(len(seq), seq_len)
            ids[r, :n] = seq[:n]
            mask[r, :n] = 1
        feeds.append({"input_ids": ids, "attention_mask": mask})
    return feeds


def build_text_a16w8(onnx_dir: Path) -> None:
    src = onnx_dir / "model_text_s256.onnx"
    dst = onnx_dir / "model_text_s256_npu_a16w8.onnx"
    print(f"[text] Loading {src} ...")
    m = onnx.load(str(src))
    inits_arr = {i.name: numpy_helper.to_array(i) for i in m.graph.initializer}

    # 1. Strip dead multimodal_merge by rewiring its downstream consumers to /model/embed_tokens/Gather/output_0.
    for n in m.graph.node:
        for idx, inp in enumerate(n.input):
            if inp == "/model/multimodal_merge/Reshape_embeds/output_0":
                n.input[idx] = "/model/embed_tokens/Gather/output_0"

    # 2. Enforce static output shapes and prune unreachable nodes.
    for o in m.graph.output:
        if o.name == "last_hidden_state":
            o.type.tensor_type.shape.dim[0].dim_value = 1
            o.type.tensor_type.shape.dim[1].dim_value = 256
        elif o.name == "sentence_embedding":
            o.type.tensor_type.shape.dim[0].dim_value = 1

    pruned_nodes = _prune_to_outputs(list(m.graph.node), [o.name for o in m.graph.output])
    print(f"[text] Pruned multimodal_merge: {len(m.graph.node)} -> {len(pruned_nodes)} nodes")
    m.graph.ClearField("node")
    m.graph.node.extend(pruned_nodes)

    used = {inp for n in pruned_nodes for inp in n.input if inp}
    inlined = _load_inline_initializers(m, inits_arr, used)
    m.graph.ClearField("initializer")
    m.graph.initializer.extend(inlined)

    # 3. Quantize all 146 2D constant-weight MatMuls to A16W8.
    target_mms = []
    for idx, n in enumerate(m.graph.node):
        if n.op_type == "MatMul" and n.input[1] in inits_arr:
            w = inits_arr[n.input[1]]
            if w.ndim == 2:
                target_mms.append((idx, n, w))
    print(f"[text] Quantizing {len(target_mms)} 2D MatMul ops to A16W8 ...")

    feeds = _text_calibration_feeds()
    _calibrate_and_quantize_a16w8(m, inits_arr, target_mms, feeds, prefix="tmm", batch_seq_shape=(1, 256))

    onnx.save(m, str(dst))
    size_mb = dst.stat().st_size / 1e6
    print(f"[text] Saved {dst} ({size_mb:.2f} MB)")

    # 4. CPU semantic parity + margin check vs FP32.
    s_fp = ort.InferenceSession(str(src), providers=["CPUExecutionProvider"])
    s_q = ort.InferenceSession(str(dst), providers=["CPUExecutionProvider"])
    eval_feeds = feeds[:3]
    y_fp = [s_fp.run(["sentence_embedding"], f)[0].ravel() for f in eval_feeds]
    y_q = [s_q.run(["sentence_embedding"], f)[0].ravel() for f in eval_feeds]
    cos_list = [_cosine(a, b) for a, b in zip(y_fp, y_q)]
    fp_margin = _cosine(y_fp[0], y_fp[1]) - _cosine(y_fp[0], y_fp[2])
    q_margin = _cosine(y_q[0], y_q[1]) - _cosine(y_q[0], y_q[2])
    print(f"[text] CPU parity cos_vs_fp32={[round(c, 6) for c in cos_list]}, margin={q_margin:.4f} (fp32={fp_margin:.4f})")
    if min(cos_list) < 0.992:
        raise RuntimeError(f"Text A16W8 cosine parity too low: {cos_list}")
    if q_margin < fp_margin - 0.03:
        raise RuntimeError(f"Text A16W8 margin degraded: {q_margin:.4f} vs fp32 {fp_margin:.4f}")


def build_text_batched_a16w8(onnx_dir: Path, batch_size: int = 4, seq_len: int = 128) -> None:
    src = onnx_dir / "model_text_d256.onnx"
    dst = onnx_dir / f"model_text_b{batch_size}_s{seq_len}_npu_a16w8.onnx"
    print(f"[text-b{batch_size}-s{seq_len}] Loading {src} ...")
    m = onnx.load(str(src))
    inits_arr = {i.name: numpy_helper.to_array(i) for i in m.graph.initializer}

    for n in m.graph.node:
        for idx, inp in enumerate(n.input):
            if inp == "/model/multimodal_merge/Reshape_embeds/output_0":
                n.input[idx] = "/model/embed_tokens/Gather/output_0"

    for i in m.graph.input:
        dims = i.type.tensor_type.shape.dim
        _set_static_dim(dims[0], batch_size)
        _set_static_dim(dims[1], seq_len)

    for o in m.graph.output:
        dims = o.type.tensor_type.shape.dim
        if o.name == "last_hidden_state":
            _set_static_dim(dims[0], batch_size)
            _set_static_dim(dims[1], seq_len)
        elif o.name == "sentence_embedding":
            _set_static_dim(dims[0], batch_size)

    pruned_nodes = _prune_to_outputs(list(m.graph.node), [o.name for o in m.graph.output])
    print(f"[text-b{batch_size}-s{seq_len}] Pruned multimodal_merge: {len(m.graph.node)} -> {len(pruned_nodes)} nodes")
    m.graph.ClearField("node")
    m.graph.node.extend(pruned_nodes)

    used = {inp for n in pruned_nodes for inp in n.input if inp}
    inlined = _load_inline_initializers(m, inits_arr, used)
    m.graph.ClearField("initializer")
    m.graph.initializer.extend(inlined)

    target_mms = []
    for idx, n in enumerate(m.graph.node):
        if n.op_type == "MatMul" and n.input[1] in inits_arr:
            w = inits_arr[n.input[1]]
            if w.ndim == 2:
                target_mms.append((idx, n, w))
    print(f"[text-b{batch_size}-s{seq_len}] Quantizing {len(target_mms)} 2D MatMul ops to A16W8 ...")

    feeds = _text_calibration_feeds_shaped(batch_size, seq_len, num_batches=8)
    _calibrate_and_quantize_a16w8(m, inits_arr, target_mms, feeds, prefix="tmm", batch_seq_shape=(batch_size, seq_len))

    onnx.save(m, str(dst))
    size_mb = dst.stat().st_size / 1e6
    print(f"[text-b{batch_size}-s{seq_len}] Saved {dst} ({size_mb:.2f} MB)")

    s_fp = ort.InferenceSession(str(src), providers=["CPUExecutionProvider"])
    s_q = ort.InferenceSession(str(dst), providers=["CPUExecutionProvider"])
    y_fp = s_fp.run(["sentence_embedding"], feeds[0])[0]
    y_q = s_q.run(["sentence_embedding"], feeds[0])[0]
    cos_list = [_cosine(y_fp[r], y_q[r]) for r in range(batch_size)]
    fp_margin = _cosine(y_fp[0], y_fp[1]) - _cosine(y_fp[0], y_fp[2])
    q_margin = _cosine(y_q[0], y_q[1]) - _cosine(y_q[0], y_q[2])
    print(f"[text-b{batch_size}-s{seq_len}] CPU parity cos_vs_fp32={[round(c, 6) for c in cos_list]}, margin={q_margin:.4f} (fp32={fp_margin:.4f})")
    if min(cos_list) < 0.994:
        raise RuntimeError(f"Batched text A16W8 cosine parity too low: {cos_list}")
    if q_margin < fp_margin - 0.03:
        raise RuntimeError(f"Batched text A16W8 margin degraded: {q_margin:.4f} vs fp32 {fp_margin:.4f}")


def build_vision_split_a16w8(onnx_dir: Path) -> None:
    src = onnx_dir / "vision_encoder_static_140.onnx"
    pre_dst = onnx_dir / "vision_pre_140.onnx"
    trunk_dst = onnx_dir / "vision_trunk_140_npu_a16w8.onnx"
    post_dst = onnx_dir / "vision_post_140.onnx"

    print(f"[vision] Loading {src} ...")
    m0 = onnx.load(str(src))
    inits_arr = {i.name: numpy_helper.to_array(i) for i in m0.graph.initializer}
    inits_tp = {i.name: numpy_helper.from_array(arr, name=i.name) for i, arr in ((x, inits_arr[x.name]) for x in m0.graph.initializer)}
    vi_meta = {
        v.name: (v.type.tensor_type.elem_type, [d.dim_value or d.dim_param for d in v.type.tensor_type.shape.dim])
        for v in m0.graph.value_info
    }

    # Resolve static boundary values by running original FP32 once on fixed [1, 1260, ...] input.
    end_idx = next(i for i, n in enumerate(m0.graph.node) if n.name == "node_add_6590")

    # Separate post nodes (after end_idx, excluding gt_64/image_mask).
    post_nodes = [
        n
        for n in m0.graph.node[end_idx + 1 :]
        if "gt_64" not in n.input and "image_mask" not in n.output
    ]
    post_nodes = _prune_to_outputs(post_nodes, ["image_features"])

    boundary_probes = ["add_86", "cat_2", "unsqueeze_5", "expand", "unsqueeze", "_to_copy_3", "val_18", "val_2", "val_3", "add_6590"]
    m_probe = onnx.ModelProto()
    m_probe.CopyFrom(m0)
    for nm in boundary_probes:
        dt, sh = vi_meta[nm]
        m_probe.graph.output.append(helper.make_tensor_value_info(nm, dt, sh))
    pos_full = np.zeros((1, 1260, 2), dtype=np.int64)
    for i in range(1260):
        pos_full[0, i, 0] = i // 36
        pos_full[0, i, 1] = i % 36
    rng = np.random.default_rng(7)
    pv_probe = rng.uniform(-1.0, 1.0, (1, 1260, 768)).astype(np.float32) * 0.6
    with tempfile.TemporaryDirectory(prefix="ws_vprobe_") as tmpdir:
        vp = os.path.join(tmpdir, "vp.onnx")
        onnx.save(m_probe, vp)
        sp = ort.InferenceSession(vp, providers=["CPUExecutionProvider"])
        b_vals = dict(zip(boundary_probes, sp.run(boundary_probes, {"pixel_values": pv_probe, "pixel_position_ids": pos_full})))

    # pre computes the 4 dynamic transformer inputs plus the 2 post pooling/mask tensors.
    pre_out_names = ["add_86", "cat_2", "unsqueeze_5", "expand", "unsqueeze", "_to_copy_3"]
    pre_nodes = _prune_to_outputs(list(m0.graph.node[: end_idx + 1]), pre_out_names)
    pre_node_ids = {id(n) for n in pre_nodes}

    # Trunk contains strictly the 16-layer ViT ancestors of add_6590 not already produced by pre.
    trunk_nodes = [
        n for n in _prune_to_outputs(list(m0.graph.node[: end_idx + 1]), ["add_6590"]) if id(n) not in pre_node_ids
    ]
    trunk_dyn_inputs = ["add_86", "cat_2", "unsqueeze_5", "expand"]
    trunk_static_fold = ["val_18", "val_2", "val_3"]

    # Sanity verify partition disjointness.
    trunk_needed_ext = set()
    trunk_prod = {o for n in trunk_nodes for o in n.output if o}
    for n in trunk_nodes:
        for inp in n.input:
            if inp and inp not in inits_tp and inp not in trunk_prod and inp not in trunk_static_fold:
                trunk_needed_ext.add(inp)
    if trunk_needed_ext != set(trunk_dyn_inputs):
        raise RuntimeError(f"Unexpected trunk external inputs: {trunk_needed_ext} vs {set(trunk_dyn_inputs)}")

    print(f"[vision] Split node counts: pre={len(pre_nodes)}, trunk={len(trunk_nodes)}, post={len(post_nodes)}")

    # --- Save vision_pre_140.onnx ---
    pre_used = {inp for n in pre_nodes for inp in n.input if inp}
    pre_inits = [inits_tp[k] for k in sorted(pre_used & inits_tp.keys())]
    pre_inputs = [
        helper.make_tensor_value_info("pixel_values", TensorProto.FLOAT, [1, 1260, 768]),
        helper.make_tensor_value_info("pixel_position_ids", TensorProto.INT64, [1, 1260, 2]),
    ]
    pre_outputs = [
        helper.make_tensor_value_info(nm, vi_meta[nm][0], list(b_vals[nm].shape))
        for nm in pre_out_names
    ]
    pre_model = helper.make_model(
        helper.make_graph(pre_nodes, "vision_pre_140", pre_inputs, pre_outputs, initializer=pre_inits),
        opset_imports=m0.opset_import,
    )
    pre_model.ir_version = m0.ir_version
    onnx.save(pre_model, str(pre_dst))

    # --- Save vision_post_140.onnx ---
    post_used = {inp for n in post_nodes for inp in n.input if inp}
    post_inits = [inits_tp[k] for k in sorted(post_used & inits_tp.keys())]
    post_inputs = [
        helper.make_tensor_value_info(nm, vi_meta[nm][0], list(b_vals[nm].shape))
        for nm in ["add_6590", "unsqueeze", "_to_copy_3"]
    ]
    post_outputs = [helper.make_tensor_value_info("image_features", TensorProto.FLOAT, [140, 512])]
    post_model = helper.make_model(
        helper.make_graph(post_nodes, "vision_post_140", post_inputs, post_outputs, initializer=post_inits),
        opset_imports=m0.opset_import,
    )
    post_model.ir_version = m0.ir_version
    onnx.save(post_model, str(post_dst))

    # --- Build & calibrate vision_trunk_140_npu_a16w8.onnx ---
    trunk_used = {inp for n in trunk_nodes for inp in n.input if inp}
    trunk_inits = [inits_tp[k] for k in sorted(trunk_used & inits_tp.keys())]
    for k in trunk_static_fold:
        trunk_inits.append(numpy_helper.from_array(b_vals[k], name=k))
    trunk_inputs = [
        helper.make_tensor_value_info(nm, vi_meta[nm][0], list(b_vals[nm].shape))
        for nm in trunk_dyn_inputs
    ]
    trunk_outputs = [helper.make_tensor_value_info("add_6590", TensorProto.FLOAT, list(b_vals["add_6590"].shape))]
    trunk_model = helper.make_model(
        helper.make_graph(trunk_nodes, "vision_trunk_140_npu_a16w8", trunk_inputs, trunk_outputs, initializer=trunk_inits),
        opset_imports=m0.opset_import,
    )
    trunk_model.ir_version = m0.ir_version

    # Generate 8 diverse calibration feeds via vision_pre_140.onnx (full grid, document-like high contrast, padded grids).
    s_pre = ort.InferenceSession(str(pre_dst), providers=["CPUExecutionProvider"])
    trunk_feeds: list[dict[str, np.ndarray]] = []
    valid_counts = [1260, 1260, 1260, 900, 576, 360, 1260, 720]
    for ci, vc in enumerate(valid_counts):
        if ci == 0:
            # Smooth ramp simulating gradient background / UI chrome.
            pv = np.linspace(-0.9, 0.9, 1260 * 768, dtype=np.float32).reshape(1, 1260, 768)
        elif ci == 1:
            # High-contrast binary blocks simulating sharp black-on-white scanned document text.
            pv = (rng.integers(0, 2, size=(1, 1260, 768)).astype(np.float32) * 1.8 - 0.9)
        elif ci == 2:
            pv = rng.standard_normal((1, 1260, 768)).astype(np.float32) * 0.45
        else:
            pv = rng.uniform(-0.85, 0.85, (1, 1260, 768)).astype(np.float32) * (0.4 + 0.1 * ci)
        pos = np.full((1, 1260, 2), -1, dtype=np.int64)
        w_grid = 36 if vc >= 900 else 24
        for p in range(vc):
            pos[0, p, 0] = p // w_grid
            pos[0, p, 1] = p % w_grid
        pre_out = dict(zip(pre_out_names, s_pre.run(pre_out_names, {"pixel_values": pv, "pixel_position_ids": pos})))
        trunk_feeds.append({k: pre_out[k] for k in trunk_dyn_inputs})

    target_mms = []
    for idx, n in enumerate(trunk_model.graph.node):
        if n.op_type == "MatMul" and n.input[1] in inits_arr:
            w = inits_arr[n.input[1]]
            if w.ndim == 2 and w.shape[0] >= 64 and w.shape[1] >= 64:
                target_mms.append((idx, n, w))
    print(f"[vision] Quantizing {len(target_mms)} ViT MatMul ops to A16W8 ...")
    _calibrate_and_quantize_a16w8(trunk_model, inits_arr, target_mms, trunk_feeds, prefix="vmm", batch_seq_shape=(1, 1260))

    onnx.save(trunk_model, str(trunk_dst))
    print(
        f"[vision] Saved pre ({pre_dst.stat().st_size/1e6:.2f} MB), "
        f"trunk ({trunk_dst.stat().st_size/1e6:.2f} MB), post ({post_dst.stat().st_size/1e6:.2f} MB)"
    )

    # --- End-to-end 3-stage parity check vs vision_encoder_static_140.onnx ---
    s_orig = ort.InferenceSession(str(src), providers=["CPUExecutionProvider"])
    s_trunk = ort.InferenceSession(str(trunk_dst), providers=["CPUExecutionProvider"])
    s_post = ort.InferenceSession(str(post_dst), providers=["CPUExecutionProvider"])

    for label, vc in [("full-1260", 1260), ("partial-576", 576)]:
        pv = rng.uniform(-0.85, 0.85, (1, 1260, 768)).astype(np.float32) * 0.65
        if vc < 1260:
            pv[:, vc:, :] = 0.0
        pos = np.full((1, 1260, 2), -1, dtype=np.int64)
        for p in range(vc):
            pos[0, p, 0] = p // 36
            pos[0, p, 1] = p % 36
        y_fp = s_orig.run(["image_features"], {"pixel_values": pv, "pixel_position_ids": pos})[0]
        po = dict(zip(pre_out_names, s_pre.run(pre_out_names, {"pixel_values": pv, "pixel_position_ids": pos})))
        to = s_trunk.run(["add_6590"], {k: po[k] for k in trunk_dyn_inputs})[0]
        y_split = s_post.run(["image_features"], {"add_6590": to, "unsqueeze": po["unsqueeze"], "_to_copy_3": po["_to_copy_3"]})[0]

        n_tok = vc // 9
        cos_valid = _cosine(y_fp[:n_tok], y_split[:n_tok])
        print(f"[vision] {label} valid_tokens={n_tok} cos_vs_fp32={cos_valid:.6f}")
        if cos_valid < 0.992:
            raise RuntimeError(f"Vision split A16W8 cosine parity too low on {label}: {cos_valid:.6f}")


def _mel_extract_numpy(waveform: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Match MediaAudio.Extract exactly and pack into static [1, 999, 128] + [1, 999] buffers."""
    window_len, hop, n_fft, bins, mels = 320, 160, 512, 257, 128
    hann = (0.5 - 0.5 * np.cos(np.arange(window_len, dtype=np.float64) * (2.0 * np.pi / window_len)))

    edges = np.linspace(0.0, 2595.0 * np.log10(1.0 + 8000.0 / 700.0), mels + 2)
    edges = 700.0 * (np.power(10.0, edges / 2595.0) - 1.0)
    freqs = np.arange(bins, dtype=np.float64) * (8000.0 / (bins - 1))
    filters = np.zeros((mels, bins), dtype=np.float32)
    for m in range(mels):
        down = (freqs - edges[m]) / (edges[m + 1] - edges[m])
        up = (edges[m + 2] - freqs) / (edges[m + 2] - edges[m + 1])
        filters[m] = np.maximum(0.0, np.minimum(down, up)).astype(np.float32)

    padded_samples = ((len(waveform) + 127) // 128) * 128
    n_frames = (padded_samples + 160 - 321) // hop + 1

    static_feats = np.zeros((1, 999, mels), dtype=np.float32)
    static_mask = np.zeros((1, 999), dtype=np.bool_)

    valid_limit = min(n_frames, 999)
    for f in range(valid_limit):
        is_valid = (f * hop + 160) < len(waveform)
        if not is_valid:
            continue
        static_mask[0, f] = True
        buf = np.zeros(n_fft, dtype=np.float64)
        start = f * hop - 160
        for j in range(window_len):
            s_idx = start + j
            if 0 <= s_idx < len(waveform):
                buf[j] = waveform[s_idx] * hann[j]
        spec = np.fft.rfft(buf, n=n_fft)
        power = (spec.real ** 2 + spec.imag ** 2).astype(np.float32)
        mag = np.sqrt(power)
        mel_e = filters @ mag
        static_feats[0, f, :] = np.log(mel_e + np.float32(0.001))

    return static_feats, static_mask


def _audio_calibration_feeds() -> list[dict[str, np.ndarray]]:
    rng = np.random.default_rng(2026)
    sr = 16000
    specs = [
        ("speech_10s", 10.0),
        ("harmonic_10s", 10.0),
        ("chirp_8s", 8.0),
        ("bursts_6s", 6.0),
        ("ambient_4_5s", 4.5),
        ("noise_3s", 3.0),
        ("short_1_5s", 1.5),
        ("mixed_10s", 10.0),
    ]
    feeds: list[dict[str, np.ndarray]] = []
    for kind, dur in specs:
        n = int(round(sr * dur))
        t = np.arange(n, dtype=np.float64) / sr
        if kind.startswith("speech"):
            env = (0.5 + 0.5 * np.sin(2 * np.pi * 3.2 * t)) * (np.sin(2 * np.pi * 0.45 * t) > -0.2)
            wf = env * (0.45 * np.sin(2 * np.pi * 165 * t) + 0.28 * np.sin(2 * np.pi * 510 * t) + 0.14 * np.sin(2 * np.pi * 1450 * t))
            wf += rng.normal(0.0, 0.02, n)
        elif kind.startswith("harmonic"):
            wf = 0.35 * np.sin(2 * np.pi * 220 * t) + 0.3 * np.sin(2 * np.pi * 440 * t) + 0.2 * np.sin(2 * np.pi * 880 * t) + 0.1 * np.sin(2 * np.pi * 1760 * t)
        elif kind.startswith("chirp"):
            freq = 120.0 + 2800.0 * (t / dur)
            wf = 0.55 * np.sin(2 * np.pi * freq * t) + 0.05 * rng.normal(0.0, 1.0, n)
        elif kind.startswith("bursts"):
            gate = ((np.floor(t * 2.0) % 2) == 0).astype(np.float64)
            wf = gate * (0.4 * np.sin(2 * np.pi * 330 * t) + 0.25 * rng.normal(0.0, 0.5, n))
        elif kind.startswith("ambient"):
            wf = 0.08 * np.sin(2 * np.pi * 95 * t) + 0.03 * rng.normal(0.0, 1.0, n)
        elif kind.startswith("noise"):
            wf = np.clip(rng.normal(0.0, 0.22, n), -0.95, 0.95)
        elif kind.startswith("short"):
            wf = 0.5 * np.sin(2 * np.pi * 310 * t) * np.exp(-0.4 * t) + 0.08 * np.sin(2 * np.pi * 930 * t)
        else:
            wf = 0.3 * np.sin(2 * np.pi * 260 * t + 1.5 * np.sin(2 * np.pi * 2.5 * t)) + 0.1 * rng.normal(0.0, 0.5, n)
        feats, mask = _mel_extract_numpy(np.clip(wf, -1.0, 1.0))
        feeds.append({"input_features": feats, "input_features_mask": mask})
    return feeds


def build_audio_a16w8(onnx_dir: Path) -> None:
    src = onnx_dir / "audio_encoder_10s.onnx"
    dst = onnx_dir / "audio_encoder_10s_npu_a16w8.onnx"
    print(f"[audio] Loading {src} ...")
    m = onnx.load(str(src))
    inits_arr = {i.name: numpy_helper.to_array(i) for i in m.graph.initializer}

    # Replace dynamic NonZero+GatherND output with static Conformer output + stride-4 bool mask.
    m.graph.ClearField("output")
    m.graph.output.extend(
        [
            helper.make_tensor_value_info("linear_134", TensorProto.FLOAT, [1, 250, 512]),
            helper.make_tensor_value_info("slice_8", TensorProto.BOOL, [1, 250]),
        ]
    )

    pruned_nodes = _prune_to_outputs(list(m.graph.node), ["linear_134", "slice_8"])
    print(f"[audio] Stripped NonZero/GatherND tail: {len(m.graph.node)} -> {len(pruned_nodes)} nodes")
    m.graph.ClearField("node")
    m.graph.node.extend(pruned_nodes)

    used = {inp for n in pruned_nodes for inp in n.input if inp}
    inlined = _load_inline_initializers(m, inits_arr, used)
    m.graph.ClearField("initializer")
    m.graph.initializer.extend(inlined)

    # Decompose Clip(x, lo, hi) -> Max(x, lo) + Min(tmp, hi) so VAIP X2 cannot absorb Clip and drop MatMuls.
    decomposed_nodes: list[onnx.NodeProto] = []
    clip_count = 0
    for idx, n in enumerate(m.graph.node):
        if n.op_type != "Clip":
            decomposed_nodes.append(n)
            continue
        clip_count += 1
        x = n.input[0]
        lo = n.input[1] if len(n.input) > 1 and n.input[1] else ""
        hi = n.input[2] if len(n.input) > 2 and n.input[2] else ""
        out = n.output[0]
        base_name = n.name or f"clip_{idx}"
        if lo and hi:
            tmp = f"{out}_ge_lo_{idx}"
            decomposed_nodes.append(helper.make_node("Max", [x, lo], [tmp], name=f"{base_name}_max"))
            decomposed_nodes.append(helper.make_node("Min", [tmp, hi], [out], name=f"{base_name}_min"))
        elif lo:
            decomposed_nodes.append(helper.make_node("Max", [x, lo], [out], name=f"{base_name}_max"))
        elif hi:
            decomposed_nodes.append(helper.make_node("Min", [x, hi], [out], name=f"{base_name}_min"))
        else:
            decomposed_nodes.append(helper.make_node("Identity", [x], [out], name=f"{base_name}_id"))
    print(f"[audio] Decomposed {clip_count} Clip nodes -> Max+Min ({len(m.graph.node)} -> {len(decomposed_nodes)} nodes)")
    m.graph.ClearField("node")
    m.graph.node.extend(decomposed_nodes)

    target_mms = []
    for idx, n in enumerate(m.graph.node):
        if n.op_type == "MatMul" and n.input[1] in inits_arr:
            w = inits_arr[n.input[1]]
            if w.ndim == 2:
                target_mms.append((idx, n, w))
    print(f"[audio] Quantizing {len(target_mms)} 2D MatMul ops to A16W8 ...")
    if len(target_mms) != 123:
        raise RuntimeError(f"Expected 123 2D MatMul ops in audio_encoder_10s, got {len(target_mms)}")

    feeds = _audio_calibration_feeds()
    _calibrate_and_quantize_a16w8(m, inits_arr, target_mms, feeds, prefix="amm", batch_seq_shape=(1, 250))

    onnx.save(m, str(dst))
    size_mb = dst.stat().st_size / 1e6
    print(f"[audio] Saved {dst} ({size_mb:.2f} MB)")

    # CPU semantic parity check vs original audio_encoder_10s.onnx on full (10s) and partial (3.5s) audio.
    s_fp = ort.InferenceSession(str(src), providers=["CPUExecutionProvider"])
    s_q = ort.InferenceSession(str(dst), providers=["CPUExecutionProvider"])

    sr = 16000
    eval_cases = [
        ("full-10s", 10.0, 240.0),
        ("partial-3.5s", 3.5, 415.0),
    ]
    for label, dur, freq in eval_cases:
        n = int(round(sr * dur))
        t = np.arange(n, dtype=np.float64) / sr
        wf = 0.42 * np.sin(2 * np.pi * freq * t) + 0.18 * np.sin(2 * np.pi * (freq * 2.1) * t)
        feats, mask = _mel_extract_numpy(wf)
        y_fp = s_fp.run(["audio_features"], {"input_features": feats, "input_features_mask": mask})[0]
        lin_q, sl_q = s_q.run(["linear_134", "slice_8"], {"input_features": feats, "input_features_mask": mask})
        y_q = lin_q[0][sl_q[0]]
        if y_q.shape != y_fp.shape:
            raise RuntimeError(f"Audio {label} output shape mismatch: {y_q.shape} vs {y_fp.shape}")
        cos = _cosine(y_fp, y_q)
        print(f"[audio] {label} valid_rows={y_q.shape[0]} cos_vs_fp32={cos:.6f}")
        if cos < 0.994:
            raise RuntimeError(f"Audio A16W8 cosine parity too low on {label}: {cos:.6f}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--onnx-dir",
        type=Path,
        default=Path(__file__).resolve().parent.parent / "models" / "RyzenAI" / "onnx",
    )
    parser.add_argument("--skip-text", action="store_true")
    parser.add_argument("--skip-text-b4-s128", action="store_true")
    parser.add_argument("--only-text-b4-s128", action="store_true")
    parser.add_argument("--skip-vision", action="store_true")
    parser.add_argument("--skip-audio", action="store_true")
    parser.add_argument("--only-audio", action="store_true")
    args = parser.parse_args()

    if not args.onnx_dir.exists():
        raise FileNotFoundError(f"Missing ONNX directory: {args.onnx_dir}")
    if args.only_text_b4_s128:
        build_text_batched_a16w8(args.onnx_dir, batch_size=4, seq_len=128)
    elif args.only_audio:
        build_audio_a16w8(args.onnx_dir)
    else:
        if not args.skip_text:
            build_text_a16w8(args.onnx_dir)
        if not args.skip_text_b4_s128:
            build_text_batched_a16w8(args.onnx_dir, batch_size=4, seq_len=128)
        if not args.skip_vision:
            build_vision_split_a16w8(args.onnx_dir)
        if not args.skip_audio:
            build_audio_a16w8(args.onnx_dir)
    print("DONE: Ryzen AI XDNA 2 A16W8 assets generated and verified.")


if __name__ == "__main__":
    main()
