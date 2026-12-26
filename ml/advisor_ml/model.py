"""
Entity-Attention Pointer Networks for Astral Party tactical decisions (Phase 2).

Includes:
  - EntityPointerNet (v1, 32/28/12, policy-only) — preserved for backward compatibility.
  - EntityPointerActorCriticV2 (v2, 72/52/dynamic-K, Policy Pointer + Dual-Context Value Head):
      * State Encoder:  state_feat [B, 72] -> ReLU MLP -> s_emb [B, D]
      * Entity Encoder: action_feats [B, K, 52] -> ReLU MLP -> a_emb [B, K, D]
      * Masked Entity Self-Attention: a_ctx = ReLU(a_emb + Attn(Q,K,V) @ W_o + b_o)
      * Policy Pointer Head:
          logits = <s_emb @ W_pq + b_pq, a_ctx @ W_pk + b_pk> / sqrt(D) + (a_ctx @ W_val)
          masked_logits = logits + (1 - action_mask) * (-1e4)
      * Value Head (Win-Probability Estimator):
          a_pool = sum(a_ctx * mask) / max(1, sum(mask))  [B, D]
          v_in   = concat([s_emb, a_pool])                [B, 2*D]
          win_prob = sigmoid(ReLU(v_in @ W_v1 + b_v1) @ W_v2 + b_v2)  [B, 1]
      * Exact vectorized NumPy analytical backprop for:
          - Weighted Behavioral Cloning (BC) + Value Head
          - Clipped PPO + AWR + BC Anchor + Entropy Bonus + Dual Value Loss (0.65 BCE + 0.35 Huber)
      * Pure-Python ONNX IR v9 / Opset 17 exporter (<110 KB, dynamic K, dual outputs).
"""

from __future__ import annotations

import math
from pathlib import Path

import numpy as np

from .schema import ACT_DIM, ACT_DIM_V2, MAX_ACTIONS, MAX_ACTIONS_V2, STATE_DIM, STATE_DIM_V2


def _softmax_last(x: np.ndarray) -> np.ndarray:
    x_max = np.max(x, axis=-1, keepdims=True)
    e = np.exp(np.clip(x - x_max, -40.0, 40.0))
    return e / np.maximum(np.sum(e, axis=-1, keepdims=True), 1e-12)


def _sigmoid(x: np.ndarray) -> np.ndarray:
    xc = np.clip(x, -30.0, 30.0)
    return 1.0 / (1.0 + np.exp(-xc))


class AdamWOptimizer:
    """Lightweight vectorized AdamW optimizer with global L2 gradient clipping."""

    def __init__(
        self,
        params: dict[str, np.ndarray],
        lr: float = 1e-3,
        weight_decay: float = 1e-4,
        beta1: float = 0.9,
        beta2: float = 0.999,
        eps: float = 1e-8,
        grad_clip: float = 1.0,
    ):
        self.lr = lr
        self.weight_decay = weight_decay
        self.beta1 = beta1
        self.beta2 = beta2
        self.eps = eps
        self.grad_clip = grad_clip
        self.t = 0
        self.m = {k: np.zeros_like(v, dtype=np.float32) for k, v in params.items()}
        self.v = {k: np.zeros_like(v, dtype=np.float32) for k, v in params.items()}

    def step(self, params: dict[str, np.ndarray], grads: dict[str, np.ndarray], lr_override: float | None = None) -> float:
        self.t += 1
        lr = self.lr if lr_override is None else lr_override
        total_norm_sq = sum(float(np.sum(g.astype(np.float64) ** 2)) for g in grads.values())
        grad_norm = math.sqrt(total_norm_sq)
        scale = min(1.0, self.grad_clip / max(grad_norm, 1e-12)) if self.grad_clip > 0 else 1.0

        bc1 = 1.0 - self.beta1 ** self.t
        bc2 = 1.0 - self.beta2 ** self.t
        for k, g_raw in grads.items():
            g = (g_raw * scale).astype(np.float32)
            self.m[k] = self.beta1 * self.m[k] + (1.0 - self.beta1) * g
            self.v[k] = self.beta2 * self.v[k] + (1.0 - self.beta2) * (g * g)
            m_hat = self.m[k] / bc1
            v_hat = self.v[k] / bc2
            # Decoupled weight decay on 2D weights only
            if params[k].ndim >= 2 and self.weight_decay > 0:
                params[k] *= (1.0 - lr * self.weight_decay)
            params[k] -= (lr * m_hat / (np.sqrt(v_hat) + self.eps)).astype(np.float32)
        return grad_norm


class EntityPointerNet:
    """Legacy v1 Entity Self-Attention + Context Pointer Network (32/28/12)."""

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

    def forward(self, state: np.ndarray, actions: np.ndarray, mask: np.ndarray) -> np.ndarray:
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

        s_pre = state @ p["W_s"] + p["b_s"]
        s_emb = np.maximum(s_pre, 0.0)

        a_pre = actions @ p["W_a"] + p["b_a"]
        a_emb = np.maximum(a_pre, 0.0)

        Q = a_emb @ p["W_q"]
        K = a_emb @ p["W_k"]
        V = a_emb @ p["W_v"]
        scores = np.matmul(Q, np.swapaxes(K, -1, -2)) * inv_sqrt_d
        key_mask_pen = (1.0 - mask)[:, None, :] * np.float32(-1e4)
        attn = _softmax_last(scores + key_mask_pen)
        ctx_v = np.matmul(attn, V)
        o_pre = a_emb + ctx_v @ p["W_o"] + p["b_o"]
        a_ctx = np.maximum(o_pre, 0.0)

        q_ptr = s_emb @ p["W_pq"] + p["b_pq"]
        k_ptr = a_ctx @ p["W_pk"] + p["b_pk"]
        bilinear = np.sum(q_ptr[:, None, :] * k_ptr, axis=-1) * inv_sqrt_d
        unary = (a_ctx @ p["W_val"])[..., 0]
        logits = bilinear + unary + (1.0 - mask) * np.float32(-1e4)

        cache = {
            "state": state, "actions": actions, "mask": mask,
            "s_pre": s_pre, "s_emb": s_emb, "a_pre": a_pre, "a_emb": a_emb,
            "Q": Q, "K": K, "V": V, "attn": attn, "ctx_v": ctx_v,
            "o_pre": o_pre, "a_ctx": a_ctx, "q_ptr": q_ptr, "k_ptr": k_ptr,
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
        p = self.params
        B = state.shape[0]
        inv_sqrt_d = 1.0 / math.sqrt(self.d_model)
        logits, c = self._forward_cache(state, actions, mask)

        probs = _softmax_last(logits)
        w = np.ones((B,), dtype=np.float32) if weights is None else weights.astype(np.float32)
        w_sum = float(np.sum(w)) + 1e-12

        idx = np.arange(B)
        p_true = np.clip(probs[idx, targets], 1e-9, 1.0)
        loss = float(-np.sum(w * np.log(p_true)) / w_sum)
        acc = float(np.mean(np.argmax(logits, axis=-1) == targets))

        d_logits = probs.copy()
        d_logits[idx, targets] -= 1.0
        d_logits *= (w[:, None] / w_sum)
        d_logits *= mask

        grads: dict[str, np.ndarray] = {}
        a_ctx = c["a_ctx"]
        grads["W_val"] = np.einsum("bkd,bk->d", a_ctx, d_logits)[:, None].astype(np.float32)
        d_a_ctx = d_logits[:, :, None] * p["W_val"].T[None, :, :]

        d_bi = d_logits[:, :, None] * inv_sqrt_d
        d_q_ptr = np.sum(d_bi * c["k_ptr"], axis=1)
        d_k_ptr = d_bi * c["q_ptr"][:, None, :]

        grads["W_pq"] = (c["s_emb"].T @ d_q_ptr).astype(np.float32)
        grads["b_pq"] = np.sum(d_q_ptr, axis=0).astype(np.float32)
        d_s_emb = d_q_ptr @ p["W_pq"].T

        grads["W_pk"] = np.einsum("bki,bkj->ij", a_ctx, d_k_ptr).astype(np.float32)
        grads["b_pk"] = np.sum(d_k_ptr, axis=(0, 1)).astype(np.float32)
        d_a_ctx = d_a_ctx + d_k_ptr @ p["W_pk"].T

        d_s_pre = d_s_emb * (c["s_pre"] > 0.0)
        grads["W_s"] = (state.T @ d_s_pre).astype(np.float32)
        grads["b_s"] = np.sum(d_s_pre, axis=0).astype(np.float32)

        d_o_pre = d_a_ctx * (c["o_pre"] > 0.0)
        d_a_emb = d_o_pre.copy()
        grads["W_o"] = np.einsum("bki,bkj->ij", c["ctx_v"], d_o_pre).astype(np.float32)
        grads["b_o"] = np.sum(d_o_pre, axis=(0, 1)).astype(np.float32)
        d_ctx_v = d_o_pre @ p["W_o"].T

        attn = c["attn"]
        d_attn = np.matmul(d_ctx_v, np.swapaxes(c["V"], -1, -2))
        d_V = np.matmul(np.swapaxes(attn, -1, -2), d_ctx_v)

        dot = np.sum(d_attn * attn, axis=-1, keepdims=True)
        d_scores = attn * (d_attn - dot) * inv_sqrt_d

        d_Q = np.matmul(d_scores, c["K"])
        d_K = np.matmul(np.swapaxes(d_scores, -1, -2), c["Q"])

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
        out = Path(path)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(_build_onnx_model_bytes(self, max_actions=max_actions))
        return out


class EntityPointerActorCriticV2:
    """
    Unified Multi-Decision Entity-Attention Pointer Actor-Critic (v2).
    Outputs:
      logits   [B, K]  : pointer scores (masked invalid slots set to -1e4)
      win_prob [B, 1]  : predicted PVE victory probability in (0, 1)
    """

    def __init__(
        self,
        state_dim: int = STATE_DIM_V2,
        act_dim: int = ACT_DIM_V2,
        d_model: int = 48,
        v_hid: int = 32,
        seed: int = 42,
    ):
        self.state_dim = state_dim
        self.act_dim = act_dim
        self.d_model = d_model
        self.v_hid = v_hid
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
            # Dual-context Value Head: concat([s_emb, a_pool]) [B, 2*D] -> v_hid -> 1
            "W_v1": glorot(2 * d_model, v_hid),
            "b_v1": np.zeros((v_hid,), dtype=np.float32),
            "W_v2": glorot(v_hid, 1),
            "b_v2": np.zeros((1,), dtype=np.float32),
        }

    def num_params(self) -> int:
        return sum(int(v.size) for v in self.params.values())

    def clone(self) -> "EntityPointerActorCriticV2":
        c = EntityPointerActorCriticV2(self.state_dim, self.act_dim, self.d_model, self.v_hid)
        for k, v in self.params.items():
            c.params[k] = v.copy()
        return c

    def forward(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
    ) -> tuple[np.ndarray, np.ndarray]:
        logits, win_prob, _ = self._forward_cache(state, actions, mask)
        return logits, win_prob

    def _forward_cache(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
    ) -> tuple[np.ndarray, np.ndarray, dict[str, np.ndarray]]:
        p = self.params
        inv_sqrt_d = np.float32(1.0 / math.sqrt(self.d_model))

        # 1) State encoder
        s_pre = state @ p["W_s"] + p["b_s"]                       # [B, D]
        s_emb = np.maximum(s_pre, 0.0)

        # 2) Action entity encoder
        a_pre = actions @ p["W_a"] + p["b_a"]                     # [B, K, D]
        a_emb = np.maximum(a_pre, 0.0)

        # 3) Masked Entity Self-Attention
        Q = a_emb @ p["W_q"]
        K = a_emb @ p["W_k"]
        V = a_emb @ p["W_v"]
        scores = np.matmul(Q, np.swapaxes(K, -1, -2)) * inv_sqrt_d
        key_mask_pen = (1.0 - mask)[:, None, :] * np.float32(-1e4)
        attn = _softmax_last(scores + key_mask_pen)
        ctx_v = np.matmul(attn, V)
        o_pre = a_emb + ctx_v @ p["W_o"] + p["b_o"]
        a_ctx = np.maximum(o_pre, 0.0)                            # [B, K, D]

        # 4) Policy Pointer Head
        q_ptr = s_emb @ p["W_pq"] + p["b_pq"]                     # [B, D]
        k_ptr = a_ctx @ p["W_pk"] + p["b_pk"]                     # [B, K, D]
        bilinear = np.sum(q_ptr[:, None, :] * k_ptr, axis=-1) * inv_sqrt_d
        unary = (a_ctx @ p["W_val"])[..., 0]
        logits = bilinear + unary + (1.0 - mask) * np.float32(-1e4)

        # 5) Value Head (masked-mean action pool + state embedding)
        mask_sum = np.maximum(np.sum(mask, axis=-1, keepdims=True), np.float32(1.0))  # [B, 1]
        a_pool = np.sum(a_ctx * mask[:, :, None], axis=1) / mask_sum                  # [B, D]
        v_in = np.concatenate([s_emb, a_pool], axis=-1)                               # [B, 2*D]
        v_pre = v_in @ p["W_v1"] + p["b_v1"]                                          # [B, V_HID]
        v_h = np.maximum(v_pre, 0.0)
        v_logit = v_h @ p["W_v2"] + p["b_v2"]                                         # [B, 1]
        win_prob = _sigmoid(v_logit).astype(np.float32)                               # [B, 1]

        cache = {
            "state": state, "actions": actions, "mask": mask,
            "s_pre": s_pre, "s_emb": s_emb, "a_pre": a_pre, "a_emb": a_emb,
            "Q": Q, "K": K, "V": V, "attn": attn, "ctx_v": ctx_v,
            "o_pre": o_pre, "a_ctx": a_ctx, "q_ptr": q_ptr, "k_ptr": k_ptr,
            "mask_sum": mask_sum, "a_pool": a_pool, "v_in": v_in,
            "v_pre": v_pre, "v_h": v_h, "v_logit": v_logit, "win_prob": win_prob,
        }
        return logits, win_prob, cache

    def _backward_from_heads(
        self,
        d_logits: np.ndarray,
        d_v_logit: np.ndarray,
        c: dict[str, np.ndarray],
    ) -> dict[str, np.ndarray]:
        """Exact analytical backprop given dL/d_logits [B, K] and dL/d_v_logit [B, 1]."""
        p = self.params
        D = self.d_model
        inv_sqrt_d = 1.0 / math.sqrt(D)
        mask = c["mask"]
        a_ctx = c["a_ctx"]
        grads: dict[str, np.ndarray] = {}

        # --- Value Head Backprop ---
        grads["W_v2"] = (c["v_h"].T @ d_v_logit).astype(np.float32)
        grads["b_v2"] = np.sum(d_v_logit, axis=0).astype(np.float32)
        d_v_h = d_v_logit @ p["W_v2"].T
        d_v_pre = d_v_h * (c["v_pre"] > 0.0)
        grads["W_v1"] = (c["v_in"].T @ d_v_pre).astype(np.float32)
        grads["b_v1"] = np.sum(d_v_pre, axis=0).astype(np.float32)
        d_v_in = d_v_pre @ p["W_v1"].T                            # [B, 2*D]
        d_s_emb_from_v = d_v_in[:, :D]                            # [B, D]
        d_a_pool = d_v_in[:, D:]                                  # [B, D]
        # a_pool = sum(a_ctx * mask) / mask_sum
        d_a_ctx_from_v = (d_a_pool / c["mask_sum"])[:, None, :] * mask[:, :, None]

        # --- Policy Pointer Head Backprop ---
        d_logits = d_logits * mask
        grads["W_val"] = np.einsum("bkd,bk->d", a_ctx, d_logits)[:, None].astype(np.float32)
        d_a_ctx = d_a_ctx_from_v + d_logits[:, :, None] * p["W_val"].T[None, :, :]

        d_bi = d_logits[:, :, None] * inv_sqrt_d
        d_q_ptr = np.sum(d_bi * c["k_ptr"], axis=1)
        d_k_ptr = d_bi * c["q_ptr"][:, None, :]

        grads["W_pq"] = (c["s_emb"].T @ d_q_ptr).astype(np.float32)
        grads["b_pq"] = np.sum(d_q_ptr, axis=0).astype(np.float32)
        d_s_emb = d_s_emb_from_v + (d_q_ptr @ p["W_pq"].T)

        grads["W_pk"] = np.einsum("bki,bkj->ij", a_ctx, d_k_ptr).astype(np.float32)
        grads["b_pk"] = np.sum(d_k_ptr, axis=(0, 1)).astype(np.float32)
        d_a_ctx = d_a_ctx + d_k_ptr @ p["W_pk"].T

        # --- State Encoder Backprop ---
        d_s_pre = d_s_emb * (c["s_pre"] > 0.0)
        grads["W_s"] = (c["state"].T @ d_s_pre).astype(np.float32)
        grads["b_s"] = np.sum(d_s_pre, axis=0).astype(np.float32)

        # --- Entity Self-Attention Backprop ---
        d_o_pre = d_a_ctx * (c["o_pre"] > 0.0)
        d_a_emb = d_o_pre.copy()
        grads["W_o"] = np.einsum("bki,bkj->ij", c["ctx_v"], d_o_pre).astype(np.float32)
        grads["b_o"] = np.sum(d_o_pre, axis=(0, 1)).astype(np.float32)
        d_ctx_v = d_o_pre @ p["W_o"].T

        attn = c["attn"]
        d_attn = np.matmul(d_ctx_v, np.swapaxes(c["V"], -1, -2))
        d_V = np.matmul(np.swapaxes(attn, -1, -2), d_ctx_v)

        dot = np.sum(d_attn * attn, axis=-1, keepdims=True)
        d_scores = attn * (d_attn - dot) * inv_sqrt_d

        d_Q = np.matmul(d_scores, c["K"])
        d_K = np.matmul(np.swapaxes(d_scores, -1, -2), c["Q"])

        a_emb = c["a_emb"]
        grads["W_q"] = np.einsum("bki,bkj->ij", a_emb, d_Q).astype(np.float32)
        grads["W_k"] = np.einsum("bki,bkj->ij", a_emb, d_K).astype(np.float32)
        grads["W_v"] = np.einsum("bki,bkj->ij", a_emb, d_V).astype(np.float32)

        d_a_emb = d_a_emb + (d_Q @ p["W_q"].T) + (d_K @ p["W_k"].T) + (d_V @ p["W_v"].T)
        d_a_pre = d_a_emb * (c["a_pre"] > 0.0)
        grads["W_a"] = np.einsum("bki,bkj->ij", c["actions"], d_a_pre).astype(np.float32)
        grads["b_a"] = np.sum(d_a_pre, axis=(0, 1)).astype(np.float32)
        return grads

    @staticmethod
    def _dual_value_loss_and_grad(
        v_logit: np.ndarray,
        win_prob: np.ndarray,
        target_win: np.ndarray,
        target_return: np.ndarray | None,
        sample_w: np.ndarray,
        v_coef: float,
    ) -> tuple[float, np.ndarray]:
        """
        Dual Value Loss = 0.65 * BCE(win_prob, y_win) + 0.35 * Huber(win_prob, y_ret_01).
        Returns (weighted_value_loss, dL_dv_logit [B, 1]).
        """
        B = v_logit.shape[0]
        w = sample_w.reshape(B, 1).astype(np.float64)
        w_sum = float(np.sum(w)) + 1e-12
        y_w = target_win.reshape(B, 1).astype(np.float64)
        p = np.clip(win_prob.astype(np.float64), 1e-7, 1.0 - 1e-7)

        # BCE(sigmoid(z), y) -> dBCE/dz = (p - y)
        bce = -(y_w * np.log(p) + (1.0 - y_w) * np.log(1.0 - p))
        d_bce_dz = p - y_w

        if target_return is not None:
            y_r = np.clip(target_return.reshape(B, 1).astype(np.float64), 0.0, 1.0)
            diff = p - y_r
            delta = 0.25
            abs_d = np.abs(diff)
            huber = np.where(abs_d <= delta, 0.5 * diff * diff, delta * (abs_d - 0.5 * delta))
            d_huber_dp = np.where(abs_d <= delta, diff, delta * np.sign(diff))
            d_huber_dz = d_huber_dp * p * (1.0 - p)
            val_loss_vec = 0.65 * bce + 0.35 * huber
            d_v_dz = 0.65 * d_bce_dz + 0.35 * d_huber_dz
        else:
            val_loss_vec = bce
            d_v_dz = d_bce_dz

        loss = float(v_coef * np.sum(w * val_loss_vec) / w_sum)
        d_v_logit = (v_coef * (w / w_sum) * d_v_dz).astype(np.float32)
        return loss, d_v_logit

    def rl_loss_and_grads(
        self,
        state: np.ndarray,
        actions: np.ndarray,
        mask: np.ndarray,
        chosen: np.ndarray,
        advantages: np.ndarray | None = None,
        old_log_probs: np.ndarray | None = None,
        bc_targets: np.ndarray | None = None,
        target_win: np.ndarray | None = None,
        target_return: np.ndarray | None = None,
        sample_weights: np.ndarray | None = None,
        mode: str = "ppo",
        clip_eps: float = 0.2,
        awr_beta: float = 0.5,
        bc_coef: float = 0.15,
        v_coef: float = 0.5,
        ent_coef: float = 0.015,
    ) -> tuple[dict[str, float], dict[str, np.ndarray]]:
        """
        Unified Actor-Critic loss & exact analytical gradients supporting:
          - mode="bc"  : Behavioral Cloning + Value Head
          - mode="ppo" : Clipped PPO Surrogate + BC Anchor + Entropy + Dual Value Loss
          - mode="awr" : Advantage-Weighted Regression (offline RL) + BC Anchor + Entropy + Value
        """
        B, K = mask.shape
        idx = np.arange(B)
        logits, win_prob, c = self._forward_cache(state, actions, mask)
        probs = _softmax_last(logits).astype(np.float64)
        log_probs = np.log(np.clip(probs, 1e-9, 1.0))

        w = np.ones((B,), dtype=np.float64) if sample_weights is None else sample_weights.astype(np.float64)
        w_sum = float(np.sum(w)) + 1e-12
        wn = w / w_sum  # [B]

        d_logits = np.zeros((B, K), dtype=np.float64)
        pi_loss = 0.0
        bc_loss = 0.0
        ent_val = 0.0

        # 1) Policy objective (PPO or AWR)
        if mode == "ppo" and advantages is not None and old_log_probs is not None:
            adv = advantages.astype(np.float64)
            lp_a = log_probs[idx, chosen]
            ratio = np.exp(np.clip(lp_a - old_log_probs.astype(np.float64), -10.0, 10.0))
            surr1 = ratio * adv
            surr2 = np.clip(ratio, 1.0 - clip_eps, 1.0 + clip_eps) * adv
            pi_loss = float(-np.sum(wn * np.minimum(surr1, surr2)))

            # Active gradient only where surr1 <= surr2 (unclipped branch)
            active = ((adv >= 0.0) & (ratio <= 1.0 + clip_eps)) | ((adv < 0.0) & (ratio >= 1.0 - clip_eps))
            # d(-ratio * adv)/d(lp_a) = -ratio * adv; d(lp_a)/d(logits) = one_hot(chosen) - probs
            coeff = np.where(active, -wn * ratio * adv, 0.0)  # [B]
            d_logits += (-coeff[:, None]) * probs
            d_logits[idx, chosen] += coeff

        elif mode == "awr" and advantages is not None:
            adv = advantages.astype(np.float64)
            awr_w = np.exp(np.clip(adv / max(0.05, awr_beta), -5.0, 3.0))
            awr_w = np.minimum(awr_w, 12.0)
            eff_w = wn * awr_w
            eff_w = eff_w / (float(np.sum(eff_w)) + 1e-12)
            lp_a = log_probs[idx, chosen]
            pi_loss = float(-np.sum(eff_w * lp_a))
            d_logits += eff_w[:, None] * probs
            d_logits[idx, chosen] -= eff_w

        # 2) Behavioral Cloning (pure BC mode OR BC anchor during RL)
        effective_bc_coef = 1.0 if mode == "bc" else bc_coef
        if effective_bc_coef > 0.0 and bc_targets is not None:
            valid_bc = bc_targets >= 0
            if np.any(valid_bc):
                bc_w = np.where(valid_bc, w, 0.0)
                bc_sum = float(np.sum(bc_w)) + 1e-12
                bc_wn = effective_bc_coef * (bc_w / bc_sum)
                safe_t = np.where(valid_bc, bc_targets, 0)
                lp_t = log_probs[idx, safe_t]
                bc_loss = float(-np.sum(bc_wn * lp_t))
                d_logits += bc_wn[:, None] * probs
                d_logits[idx, safe_t] -= bc_wn

        # 3) Entropy bonus: maximize H(pi) = -sum_j p_j log p_j (over legal actions)
        #    Loss term = -ent_coef * H(pi)
        #    d(-H)/dz_j = p_j * (log p_j + H)
        if ent_coef > 0.0:
            p_m = probs * mask
            lp_m = np.where(mask > 0.5, log_probs, 0.0)
            H = -np.sum(p_m * lp_m, axis=-1)  # [B]
            ent_val = float(np.sum(wn * H))
            d_neg_H = p_m * (lp_m + H[:, None])
            d_logits += (ent_coef * wn)[:, None] * d_neg_H

        # 4) Value Head Loss
        if target_win is not None and v_coef > 0.0:
            v_loss, d_v_logit = self._dual_value_loss_and_grad(
                c["v_logit"], win_prob, target_win, target_return, w, v_coef
            )
        else:
            v_loss = 0.0
            d_v_logit = np.zeros((B, 1), dtype=np.float32)

        total_loss = pi_loss + bc_loss + v_loss - ent_coef * ent_val
        grads = self._backward_from_heads(d_logits.astype(np.float32), d_v_logit, c)

        eval_targets = bc_targets if (bc_targets is not None and np.all(bc_targets >= 0)) else chosen
        acc = float(np.mean(np.argmax(logits, axis=-1) == eval_targets))
        metrics = {
            "total_loss": total_loss,
            "pi_loss": pi_loss,
            "bc_loss": bc_loss,
            "v_loss": v_loss,
            "entropy": ent_val,
            "acc": acc,
        }
        return metrics, grads

    def save_npz(self, path: Path | str) -> None:
        p = Path(path)
        p.parent.mkdir(parents=True, exist_ok=True)
        np.savez(
            p,
            __meta__=np.array([2, self.state_dim, self.act_dim, self.d_model, self.v_hid], dtype=np.int64),
            **self.params,
        )

    @classmethod
    def load_npz(cls, path: Path | str) -> "EntityPointerActorCriticV2":
        data = np.load(Path(path))
        meta = data["__meta__"]
        net = cls(int(meta[1]), int(meta[2]), int(meta[3]), int(meta[4]))
        for k in net.params:
            net.params[k] = data[k].astype(np.float32)
        return net

    def export_onnx(self, path: Path | str) -> Path:
        out = Path(path)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(_build_onnx_model_bytes_v2(self))
        return out


# ==============================================================================
# Pure-Python Standard ONNX IR v9 / Opset 17 Binary Protobuf Serializers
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
    return _field_str(1, name) + _field_varint(3, val) + _field_varint(20, 2)


def _attr_ints(name: str, vals: list[int]) -> bytes:
    body = _field_str(1, name) + _field_varint(20, 7)
    for v in vals:
        body += _field_varint(8, v)
    return body


def _node(op_type: str, inputs: list[str], outputs: list[str], name: str, attrs: list[bytes] | None = None) -> bytes:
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
    shape_body = bytearray()
    for d in dims:
        dim_proto = _field_str(2, d) if isinstance(d, str) else _field_varint(1, int(d))
        shape_body += _field_bytes(1, dim_proto)
    tensor_type = _field_varint(1, 1) + _field_bytes(2, bytes(shape_body))
    type_proto = _field_bytes(1, tensor_type)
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
        _node("MatMul", ["state_feat", "W_s"], ["s_mm"], "n_s_mm"),
        _node("Add", ["s_mm", "b_s"], ["s_pre"], "n_s_add"),
        _node("Relu", ["s_pre"], ["s_emb"], "n_s_relu"),

        _node("MatMul", ["action_feats", "W_a"], ["a_mm"], "n_a_mm"),
        _node("Add", ["a_mm", "b_a"], ["a_pre"], "n_a_add"),
        _node("Relu", ["a_pre"], ["a_emb"], "n_a_relu"),

        _node("MatMul", ["a_emb", "W_q"], ["Q"], "n_q"),
        _node("MatMul", ["a_emb", "W_k"], ["K"], "n_k"),
        _node("MatMul", ["a_emb", "W_v"], ["V"], "n_v"),
        _node("Transpose", ["K"], ["K_t"], "n_kt", [_attr_ints("perm", [0, 2, 1])]),
        _node("MatMul", ["Q", "K_t"], ["qk_raw"], "n_qk"),
        _node("Mul", ["qk_raw", "c_inv_sqrt_d"], ["qk_scaled"], "n_qk_scale"),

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

        _node("MatMul", ["s_emb", "W_pq"], ["q_ptr_mm"], "n_pq_mm"),
        _node("Add", ["q_ptr_mm", "b_pq"], ["q_ptr"], "n_pq_add"),
        _node("Unsqueeze", ["q_ptr", "c_axis_1"], ["q_ptr_3d"], "n_pq_unsq"),

        _node("MatMul", ["a_ctx", "W_pk"], ["k_ptr_mm"], "n_pk_mm"),
        _node("Add", ["k_ptr_mm", "b_pk"], ["k_ptr"], "n_pk_add"),

        _node("Mul", ["q_ptr_3d", "k_ptr"], ["ptr_prod"], "n_ptr_mul"),
        _node("ReduceSum", ["ptr_prod", "c_axis_neg1"], ["ptr_dot"], "n_ptr_sum", [_attr_int("keepdims", 0)]),
        _node("Mul", ["ptr_dot", "c_inv_sqrt_d"], ["bilinear"], "n_ptr_scale"),

        _node("MatMul", ["a_ctx", "W_val"], ["unary_3d"], "n_val_mm"),
        _node("Squeeze", ["unary_3d", "c_axis_2"], ["unary"], "n_val_sq"),

        _node("Add", ["bilinear", "unary"], ["raw_logits"], "n_logits_add"),
        _node("Add", ["raw_logits", "mask_pen"], ["logits"], "n_logits_mask"),
    ]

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

    opset = _field_str(1, "") + _field_varint(2, 17)
    model = bytearray()
    model += _field_varint(1, 9)
    model += _field_str(2, "XingShuAdvisor")
    model += _field_str(3, "0.1.0")
    model += _field_bytes(7, bytes(graph))
    model += _field_bytes(8, opset)
    return bytes(model)


def _build_onnx_model_bytes_v2(net: EntityPointerActorCriticV2) -> bytes:
    """Export EntityPointerActorCriticV2 with dynamic K and dual outputs (logits, win_prob)."""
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
        # 1) State encoder
        _node("MatMul", ["state_feat", "W_s"], ["s_mm"], "n_s_mm"),
        _node("Add", ["s_mm", "b_s"], ["s_pre"], "n_s_add"),
        _node("Relu", ["s_pre"], ["s_emb"], "n_s_relu"),

        # 2) Action entity encoder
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

        # 4) Policy Pointer Head
        _node("MatMul", ["s_emb", "W_pq"], ["q_ptr_mm"], "n_pq_mm"),
        _node("Add", ["q_ptr_mm", "b_pq"], ["q_ptr"], "n_pq_add"),
        _node("Unsqueeze", ["q_ptr", "c_axis_1"], ["q_ptr_3d"], "n_pq_unsq"),

        _node("MatMul", ["a_ctx", "W_pk"], ["k_ptr_mm"], "n_pk_mm"),
        _node("Add", ["k_ptr_mm", "b_pk"], ["k_ptr"], "n_pk_add"),

        _node("Mul", ["q_ptr_3d", "k_ptr"], ["ptr_prod"], "n_ptr_mul"),
        _node("ReduceSum", ["ptr_prod", "c_axis_neg1"], ["ptr_dot"], "n_ptr_sum", [_attr_int("keepdims", 0)]),
        _node("Mul", ["ptr_dot", "c_inv_sqrt_d"], ["bilinear"], "n_ptr_scale"),

        _node("MatMul", ["a_ctx", "W_val"], ["unary_3d"], "n_val_mm"),
        _node("Squeeze", ["unary_3d", "c_axis_2"], ["unary"], "n_val_sq"),

        _node("Add", ["bilinear", "unary"], ["raw_logits"], "n_logits_add"),
        _node("Add", ["raw_logits", "mask_pen"], ["logits"], "n_logits_mask"),

        # 5) Dual-Context Value Head: masked mean of a_ctx + concat s_emb -> MLP -> Sigmoid
        _node("Unsqueeze", ["action_mask", "c_axis_2"], ["mask_3d"], "n_v_munsq"),
        _node("Mul", ["a_ctx", "mask_3d"], ["a_ctx_masked"], "n_v_mmul"),
        _node("ReduceSum", ["a_ctx_masked", "c_axis_1"], ["a_sum"], "n_v_asum", [_attr_int("keepdims", 0)]),
        _node("ReduceSum", ["action_mask", "c_axis_neg1"], ["m_sum_raw"], "n_v_msum", [_attr_int("keepdims", 1)]),
        _node("Max", ["m_sum_raw", "c_one"], ["m_sum_safe"], "n_v_mmax"),
        _node("Div", ["a_sum", "m_sum_safe"], ["a_pool"], "n_v_apool"),
        _node("Concat", ["s_emb", "a_pool"], ["v_in"], "n_v_cat", [_attr_int("axis", 1)]),

        _node("MatMul", ["v_in", "W_v1"], ["v1_mm"], "n_v1_mm"),
        _node("Add", ["v1_mm", "b_v1"], ["v1_pre"], "n_v1_add"),
        _node("Relu", ["v1_pre"], ["v_h"], "n_v1_relu"),

        _node("MatMul", ["v_h", "W_v2"], ["v2_mm"], "n_v2_mm"),
        _node("Add", ["v2_mm", "b_v2"], ["v_logit"], "n_v2_add"),
        _node("Sigmoid", ["v_logit"], ["win_prob"], "n_v_sig"),
    ]

    graph = bytearray()
    for n in nodes:
        graph += _field_bytes(1, n)
    graph += _field_str(2, "XingShuEntityPointerActorCriticV2")
    for name, arr in initializers.items():
        graph += _field_bytes(5, _tensor_proto(name, arr))

    graph += _field_bytes(11, _value_info_float("state_feat", ["B", net.state_dim]))
    graph += _field_bytes(11, _value_info_float("action_feats", ["B", "K", net.act_dim]))
    graph += _field_bytes(11, _value_info_float("action_mask", ["B", "K"]))
    graph += _field_bytes(12, _value_info_float("logits", ["B", "K"]))
    graph += _field_bytes(12, _value_info_float("win_prob", ["B", 1]))

    opset = _field_str(1, "") + _field_varint(2, 17)
    model = bytearray()
    model += _field_varint(1, 9)
    model += _field_str(2, "XingShuAdvisor")
    model += _field_str(3, "0.2.0")
    model += _field_bytes(7, bytes(graph))
    model += _field_bytes(8, opset)
    return bytes(model)
