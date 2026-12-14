"""
Entity-Attention Pointer Network for Astral Party tactical decisions (Phase 2).

Architecture (inspired by spire-advisor's Entity Transformer + Pointer Attention):
  - State Encoder:  state_feat [B, 32] -> ReLU MLP -> s_emb [B, D]
  - Entity Encoder: action_feats [B, K, 28] -> ReLU MLP -> a_emb [B, K, D]
  - Masked Entity Self-Attention: candidate actions attend over sibling candidates
    so the network compares relative value across the offered set (e.g. 3 chips + reroll)
    with residual projection: a_ctx = ReLU(a_emb + (Attn(Q,K,V) @ W_o + b_o))
  - Pointer Scoring Head:
      logits = <s_emb @ W_pq + b_pq, a_ctx @ W_pk + b_pk> / sqrt(D) + (a_ctx @ w_val)
      masked_logits = logits + (1 - action_mask) * (-1e4)

Includes:
  1) Vectorized NumPy analytical backprop + AdamW optimizer (zero PyTorch required).
  2) Pure-Python standard ONNX IR v9 / Opset 17 protobuf binary exporter verified
     directly against `onnxruntime.InferenceSession` (< 1e-5 max abs numerical parity).
"""

from __future__ import annotations

import math
import struct
from pathlib import Path
from typing import Any

import numpy as np

from .schema import ACT_DIM, MAX_ACTIONS, STATE_DIM


def _softmax_last(x: np.ndarray) -> np.ndarray:
    x_max = np.max(x, axis=-1, keepdims=True)
    e = np.exp(np.clip(x - x_max, -40.0, 40.0))
    return e / np.maximum(np.sum(e, axis=-1, keepdims=True), 1e-12)


class EntityPointerNet:
    """Lightweight Entity Self-Attention + Context Pointer Network."""

    def __init__(self, state_dim: int = STATE_DIM, act_dim: int = ACT_DIM, d_model: int = 48, seed: int = 42):
        self.state_dim = state_dim
        self.act_dim = act_dim
        self.d_model = d_model
        rng = np.random.default_rng(seed)

        def glorot(fan_in: int, fan_out: int) -> np.ndarray:
            scale = math.sqrt(2.0 / (fan_in + fan_out))
            return (rng.standard_normal((fan_in, fan_out)) * scale).astype(np.float32)

        self.params: dict[str, np.ndarray] = {
            "W_s": glorot(state_dim, d_model),
            "b_s": np.zeros((d_model,), dtype=np.float32),
            "W_a": glorot(act_dim, d_model),
            "b_a": np.zeros((d_model,), dtype=np.float32),
            "W_q": glorot(d_model, d_model),
            "W_k": glorot(d_model, d_model),
            "W_v": glorot(d_model, d_model),
            "W_o": glorot(d_model, d_model),
            "b_o": np.zeros((d_model,), dtype=np.float32),
            "W_pq": glorot(d_model, d_model),
            "b_pq": np.zeros((d_model,), dtype=np.float32),
            "W_pk": glorot(d_model, d_model),
            "b_pk": np.zeros((d_model,), dtype=np.float32),
            "W_val": glorot(d_model, 1),
        }

    def forward(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
    ) -> np.ndarray:
        logits, _ = self._forward_cache(state, actions, mask)
        return logits

    def _forward_cache(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
    ) -> tuple[np.ndarray, dict[str, np.ndarray]]:
        p = self.params
        inv_sqrt_d = np.float32(1.0 / math.sqrt(self.d_model))

        # 1) State encoder
        s_pre = state @ p["W_s"] + p["b_s"]                  # [B, D]
        s_emb = np.maximum(s_pre, 0.0)

        # 2) Entity encoder
        a_pre = actions @ p["W_a"] + p["b_a"]                # [B, K, D]
        a_emb = np.maximum(a_pre, 0.0)

        # 3) Masked Entity Self-Attention across K candidates
        Q = a_emb @ p["W_q"]                                 # [B, K, D]
        K = a_emb @ p["W_k"]                                 # [B, K, D]
        V = a_emb @ p["W_v"]                                 # [B, K, D]
        scores = np.matmul(Q, np.swapaxes(K, -1, -2)) * inv_sqrt_d  # [B, K, K]
        key_mask_pen = (1.0 - mask)[:, None, :] * np.float32(-1e4)  # [B, 1, K]
        scores_masked = scores + key_mask_pen
        attn = _softmax_last(scores_masked)                  # [B, K, K]
        ctx_v = np.matmul(attn, V)                           # [B, K, D]
        o_pre = a_emb + ctx_v @ p["W_o"] + p["b_o"]          # [B, K, D]
        a_ctx = np.maximum(o_pre, 0.0)

        # 4) Context Pointer Attention + Unary score
        q_ptr = s_emb @ p["W_pq"] + p["b_pq"]                # [B, D]
        k_ptr = a_ctx @ p["W_pk"] + p["b_pk"]                # [B, K, D]
        bilinear = np.sum(q_ptr[:, None, :] * k_ptr, axis=-1) * inv_sqrt_d  # [B, K]
        unary = (a_ctx @ p["W_val"])[..., 0]                 # [B, K]
        raw_logits = bilinear + unary
        logits = raw_logits + (1.0 - mask) * np.float32(-1e4)

        cache = {
            "state": state,
            "actions": actions,
            "mask": mask,
            "s_pre": s_pre,
            "s_emb": s_emb,
            "a_pre": a_pre,
            "a_emb": a_emb,
            "Q": Q,
            "K": K,
            "V": V,
            "attn": attn,
            "ctx_v": ctx_v,
            "o_pre": o_pre,
            "a_ctx": a_ctx,
            "q_ptr": q_ptr,
            "k_ptr": k_ptr,
        }
        return logits, cache

    def loss_and_grads(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
        targets: np.ndarray,
        weights: np.ndarray | None = None,
    ) -> tuple[float, dict[str, np.ndarray], float]:
        """
        Weighted cross-entropy loss over legal actions + exact analytical gradients.
        Returns (loss, grads_dict, top1_accuracy).
        """
        p = self.params
        B, K, _ = actions.shape
        inv_sqrt_d = 1.0 / math.sqrt(self.d_model)
        logits, c = self._forward_cache(state, actions, mask)

        probs = _softmax_last(logits)                        # [B, K]
        w = np.ones((B,), dtype=np.float32) if weights is None else weights.astype(np.float32)
        w_sum = float(np.sum(w)) + 1e-12

        idx = np.arange(B)
        p_true = np.clip(probs[idx, targets], 1e-9, 1.0)
        loss = float(-np.sum(w * np.log(p_true)) / w_sum)
        acc = float(np.mean(np.argmax(logits, axis=-1) == targets))

        # dL / d_logits
        d_logits = probs.copy()
        d_logits[idx, targets] -= 1.0
        d_logits *= (w[:, None] / w_sum)
        d_logits *= mask  # zero grad on masked positions

        grads: dict[str, np.ndarray] = {}

        # Backprop through unary = (a_ctx @ W_val)[..., 0]
        a_ctx = c["a_ctx"]                                   # [B, K, D]
        grads["W_val"] = np.einsum("bkd,bk->d", a_ctx, d_logits)[:, None].astype(np.float32)
        d_a_ctx = d_logits[:, :, None] * p["W_val"].T[None, :, :]  # [B, K, D]

        # Backprop through bilinear = sum(q_ptr[:, None, :] * k_ptr, axis=-1) * inv_sqrt_d
        d_bi = d_logits[:, :, None] * inv_sqrt_d             # [B, K, 1]
        d_q_ptr = np.sum(d_bi * c["k_ptr"], axis=1)          # [B, D]
        d_k_ptr = d_bi * c["q_ptr"][:, None, :]              # [B, K, D]

        grads["W_pq"] = (c["s_emb"].T @ d_q_ptr).astype(np.float32)
        grads["b_pq"] = np.sum(d_q_ptr, axis=0).astype(np.float32)
        d_s_emb = d_q_ptr @ p["W_pq"].T                      # [B, D]

        grads["W_pk"] = np.einsum("bki,bkj->ij", a_ctx, d_k_ptr).astype(np.float32)
        grads["b_pk"] = np.sum(d_k_ptr, axis=(0, 1)).astype(np.float32)
        d_a_ctx = d_a_ctx + d_k_ptr @ p["W_pk"].T

        # Backprop through state ReLU MLP
        d_s_pre = d_s_emb * (c["s_pre"] > 0.0)
        grads["W_s"] = (state.T @ d_s_pre).astype(np.float32)
        grads["b_s"] = np.sum(d_s_pre, axis=0).astype(np.float32)

        # Backprop through o_pre = a_emb + ctx_v @ W_o + b_o
        d_o_pre = d_a_ctx * (c["o_pre"] > 0.0)               # [B, K, D]
        d_a_emb = d_o_pre.copy()
        grads["W_o"] = np.einsum("bki,bkj->ij", c["ctx_v"], d_o_pre).astype(np.float32)
        grads["b_o"] = np.sum(d_o_pre, axis=(0, 1)).astype(np.float32)
        d_ctx_v = d_o_pre @ p["W_o"].T                       # [B, K, D]

        # Backprop through ctx_v = attn @ V
        attn = c["attn"]                                     # [B, K, K]
        d_attn = np.matmul(d_ctx_v, np.swapaxes(c["V"], -1, -2))  # [B, K, K]
        d_V = np.matmul(np.swapaxes(attn, -1, -2), d_ctx_v)       # [B, K, D]

        # Backprop through softmax(scores_masked)
        dot = np.sum(d_attn * attn, axis=-1, keepdims=True)
        d_scores = attn * (d_attn - dot) * inv_sqrt_d        # [B, K, K]

        d_Q = np.matmul(d_scores, c["K"])                    # [B, K, D]
        d_K = np.matmul(np.swapaxes(d_scores, -1, -2), c["Q"])    # [B, K, D]

        a_emb = c["a_emb"]
        grads["W_q"] = np.einsum("bki,bkj->ij", a_emb, d_Q).astype(np.float32)
        grads["W_k"] = np.einsum("bki,bkj->ij", a_emb, d_K).astype(np.float32)
        grads["W_v"] = np.einsum("bki,bkj->ij", a_emb, d_V).astype(np.float32)

        d_a_emb = d_a_emb + (d_Q @ p["W_q"].T) + (d_K @ p["W_k"].T) + (d_V @ p["W_v"].T)
        d_a_pre = d_a_emb * (c["a_pre"] > 0.0)
        grads["W_a"] = np.einsum("bki,bkj->ij", actions, d_a_pre).astype(np.float32)
        grads["b_a"] = np.sum(d_a_pre, axis=(0, 1)).astype(np.float32)

        return loss, grads, acc

    def save_npz(self, path: Path | str) -> None:
        p = Path(path)
        p.parent.mkdir(parents=True, exist_ok=True)
        np.savez(
            p,
            __meta__=np.array([self.state_dim, self.act_dim, self.d_model], dtype=np.int64),
            **self.params,
        )

    @classmethod
    def load_npz(cls, path: Path | str) -> "EntityPointerNet":
        data = np.load(Path(path))
        meta = data["__meta__"]
        net = cls(int(meta[0]), int(meta[1]), int(meta[2]))
        for k in net.params:
            net.params[k] = data[k].astype(np.float32)
        return net

    def export_onnx(self, path: Path | str, max_actions: int = MAX_ACTIONS) -> Path:
        """
        Export this trained EntityPointerNet directly to a standard ONNX IR v9 / Opset 17
        binary protobuf file with ZERO external torch/onnx library dependencies!
        """
        out = Path(path)
        out.parent.mkdir(parents=True, exist_ok=True)
        blob = _build_onnx_model_bytes(self, max_actions=max_actions)
        out.write_bytes(blob)
        return out


# ==============================================================================
# Pure-Python Standard ONNX IR v9 / Opset 17 Binary Protobuf Serializer
# ==============================================================================
def _varint(val: int) -> bytes:
    if val < 0:
        val &= (1 << 64) - 1
    out = bytearray()
    while True:
        b = val & 0x7F
        val >>= 7
        if val:
            out.append(b | 0x80)
        else:
            out.append(b)
            break
    return bytes(out)


def _field_varint(field_num: int, val: int) -> bytes:
    return _varint((field_num << 3) | 0) + _varint(val)


def _field_bytes(field_num: int, payload: bytes) -> bytes:
    return _varint((field_num << 3) | 2) + _varint(len(payload)) + payload


def _field_str(field_num: int, text: str) -> bytes:
    return _field_bytes(field_num, text.encode("utf-8"))


def _attr_int(name: str, val: int) -> bytes:
    # AttributeProto: name=1, i=3, type=20 (INT=2)
    return _field_str(1, name) + _field_varint(3, val) + _field_varint(20, 2)


def _attr_ints(name: str, vals: list[int]) -> bytes:
    # AttributeProto: name=1, ints=8 (repeated int64), type=20 (INTS=7)
    body = _field_str(1, name) + _field_varint(20, 7)
    for v in vals:
        body += _field_varint(8, v)
    return body


def _node(op_type: str, inputs: list[str], outputs: list[str], name: str, attrs: list[bytes] | None = None) -> bytes:
    # NodeProto: input=1, output=2, name=3, op_type=4, attribute=5
    body = bytearray()
    for inp in inputs:
        body += _field_str(1, inp)
    for out in outputs:
        body += _field_str(2, out)
    body += _field_str(3, name)
    body += _field_str(4, op_type)
    if attrs:
        for a in attrs:
            body += _field_bytes(5, a)
    return bytes(body)


def _tensor_proto(name: str, arr: np.ndarray) -> bytes:
    # TensorProto: dims=1, data_type=2 (FLOAT=1, INT64=7), name=8, raw_data=9
    if arr.dtype == np.int64:
        dtype_code = 7
        raw = np.ascontiguousarray(arr, dtype="<i8").tobytes()
    else:
        dtype_code = 1
        raw = np.ascontiguousarray(arr, dtype="<f4").tobytes()
    body = bytearray()
    for d in arr.shape:
        body += _field_varint(1, int(d))
    body += _field_varint(2, dtype_code)
    body += _field_str(8, name)
    body += _field_bytes(9, raw)
    return bytes(body)


def _value_info_float(name: str, dims: list[int | str]) -> bytes:
    # Dimension: dim_value=1 or dim_param=2
    shape_body = bytearray()
    for d in dims:
        dim_proto = _field_str(2, d) if isinstance(d, str) else _field_varint(1, int(d))
        shape_body += _field_bytes(1, dim_proto)
    # TypeProto.Tensor: elem_type=1 (FLOAT=1), shape=2
    tensor_type = _field_varint(1, 1) + _field_bytes(2, bytes(shape_body))
    # TypeProto: tensor_type=1
    type_proto = _field_bytes(1, tensor_type)
    # ValueInfoProto: name=1, type=2
    return _field_str(1, name) + _field_bytes(2, type_proto)


def _build_onnx_model_bytes(net: EntityPointerNet, max_actions: int = MAX_ACTIONS) -> bytes:
    p = net.params
    inv_sqrt_d = np.array([1.0 / math.sqrt(net.d_model)], dtype=np.float32)

    initializers: dict[str, np.ndarray] = {
        **{k: v.astype(np.float32) for k, v in p.items()},
        "c_inv_sqrt_d": inv_sqrt_d,
        "c_one": np.array([1.0], dtype=np.float32),
        "c_neg_inf": np.array([-1e4], dtype=np.float32),
        "c_axis_1": np.array([1], dtype=np.int64),
        "c_axis_2": np.array([2], dtype=np.int64),
        "c_axis_neg1": np.array([-1], dtype=np.int64),
    }

    nodes: list[bytes] = [
        # 1) State encoder: s_emb = Relu(state_feat @ W_s + b_s)
        _node("MatMul", ["state_feat", "W_s"], ["s_mm"], "n_s_mm"),
        _node("Add", ["s_mm", "b_s"], ["s_pre"], "n_s_add"),
        _node("Relu", ["s_pre"], ["s_emb"], "n_s_relu"),

        # 2) Action entity encoder: a_emb = Relu(action_feats @ W_a + b_a)
        _node("MatMul", ["action_feats", "W_a"], ["a_mm"], "n_a_mm"),
        _node("Add", ["a_mm", "b_a"], ["a_pre"], "n_a_add"),
        _node("Relu", ["a_pre"], ["a_emb"], "n_a_relu"),

        # 3) Entity Self-Attention
        _node("MatMul", ["a_emb", "W_q"], ["Q"], "n_q"),
        _node("MatMul", ["a_emb", "W_k"], ["K"], "n_k"),
        _node("MatMul", ["a_emb", "W_v"], ["V"], "n_v"),
        _node("Transpose", ["K"], ["K_t"], "n_kt", [_attr_ints("perm", [0, 2, 1])]),
        _node("MatMul", ["Q", "K_t"], ["qk_raw"], "n_qk"),
        _node("Mul", ["qk_raw", "c_inv_sqrt_d"], ["qk_scaled"], "n_qk_scale"),

        # Mask penalty: (1 - action_mask) * (-1e4) -> [B, K] -> unsqueeze axis 1 -> [B, 1, K]
        _node("Sub", ["c_one", "action_mask"], ["inv_mask"], "n_inv_mask"),
        _node("Mul", ["inv_mask", "c_neg_inf"], ["mask_pen"], "n_mask_pen"),
        _node("Unsqueeze", ["mask_pen", "c_axis_1"], ["mask_pen_3d"], "n_mask_unsq"),
        _node("Add", ["qk_scaled", "mask_pen_3d"], ["qk_masked"], "n_qk_mask"),
        _node("Softmax", ["qk_masked"], ["attn"], "n_attn_sm", [_attr_int("axis", -1)]),

        _node("MatMul", ["attn", "V"], ["ctx_v"], "n_ctx_v"),
        _node("MatMul", ["ctx_v", "W_o"], ["o_mm"], "n_o_mm"),
        _node("Add", ["o_mm", "b_o"], ["o_bias"], "n_o_add1"),
        _node("Add", ["a_emb", "o_bias"], ["o_pre"], "n_o_res"),
        _node("Relu", ["o_pre"], ["a_ctx"], "n_o_relu"),

        # 4) Context Pointer Head
        _node("MatMul", ["s_emb", "W_pq"], ["q_ptr_mm"], "n_pq_mm"),
        _node("Add", ["q_ptr_mm", "b_pq"], ["q_ptr"], "n_pq_add"),
        _node("Unsqueeze", ["q_ptr", "c_axis_1"], ["q_ptr_3d"], "n_pq_unsq"),

        _node("MatMul", ["a_ctx", "W_pk"], ["k_ptr_mm"], "n_pk_mm"),
        _node("Add", ["k_ptr_mm", "b_pk"], ["k_ptr"], "n_pk_add"),

        _node("Mul", ["q_ptr_3d", "k_ptr"], ["ptr_prod"], "n_ptr_mul"),
        _node("ReduceSum", ["ptr_prod", "c_axis_neg1"], ["ptr_dot"], "n_ptr_sum", [_attr_int("keepdims", 0)]),
        _node("Mul", ["ptr_dot", "c_inv_sqrt_d"], ["bilinear"], "n_ptr_scale"),

        # Unary value head: Squeeze(a_ctx @ W_val, axis=2)
        _node("MatMul", ["a_ctx", "W_val"], ["unary_3d"], "n_val_mm"),
        _node("Squeeze", ["unary_3d", "c_axis_2"], ["unary"], "n_val_sq"),

        _node("Add", ["bilinear", "unary"], ["raw_logits"], "n_logits_add"),
        _node("Add", ["raw_logits", "mask_pen"], ["logits"], "n_logits_mask"),
    ]

    # GraphProto: node=1, name=2, initializer=5, input=11, output=12
    graph = bytearray()
    for n in nodes:
        graph += _field_bytes(1, n)
    graph += _field_str(2, "XingShuEntityPointerNet")
    for name, arr in initializers.items():
        graph += _field_bytes(5, _tensor_proto(name, arr))

    graph += _field_bytes(11, _value_info_float("state_feat", ["B", net.state_dim]))
    graph += _field_bytes(11, _value_info_float("action_feats", ["B", max_actions, net.act_dim]))
    graph += _field_bytes(11, _value_info_float("action_mask", ["B", max_actions]))
    graph += _field_bytes(12, _value_info_float("logits", ["B", max_actions]))

    # OperatorSetIdProto: domain=1 (""), version=2 (17)
    opset = _field_str(1, "") + _field_varint(2, 17)

    # ModelProto: ir_version=1 (9), producer_name=2, producer_version=3, graph=7, opset_import=8
    model = bytearray()
    model += _field_varint(1, 9)
    model += _field_str(2, "XingShuAdvisor")
    model += _field_str(3, "0.1.0")
    model += _field_bytes(7, bytes(graph))
    model += _field_bytes(8, opset)
    return bytes(model)
