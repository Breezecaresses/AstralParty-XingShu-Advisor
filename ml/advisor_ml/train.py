"""
Train the Phase 2 Entity-Attention Pointer Network via vectorized NumPy AdamW,
evaluate Top-1/Top-2 validation accuracy, export a standard ONNX IR v9 / Opset 17
model, and verify exact numerical parity in `onnxruntime`.
"""

from __future__ import annotations

import argparse
import json
import math
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnxruntime as ort

from .extract_server_dataset import build_episodes_from_live_snapshots, build_episodes_from_public_priors
from .model import EntityPointerNet
from .schema import ACT_DIM, DEFAULT_PRIORS_PATH, MAX_ACTIONS, STATE_DIM, PriorCatalog, encode_decision_frame


def vectorize_episodes(
    episodes: list[dict[str, Any]],
    catalog: PriorCatalog,
    max_actions: int = MAX_ACTIONS,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    n = len(episodes)
    states = np.zeros((n, STATE_DIM), dtype=np.float32)
    actions = np.zeros((n, max_actions, ACT_DIM), dtype=np.float32)
    masks = np.zeros((n, max_actions), dtype=np.float32)
    targets = np.zeros((n,), dtype=np.int64)
    weights = np.ones((n,), dtype=np.float32)

    for i, ep in enumerate(episodes):
        s, a, m = encode_decision_frame(ep["frame"], catalog, max_actions=max_actions)
        states[i] = s[0]
        actions[i] = a[0]
        masks[i] = m[0]
        targets[i] = int(ep["target"])
        weights[i] = float(ep.get("weight", 1.0))

    return states, actions, masks, targets, weights


def evaluate_model(
    net: EntityPointerNet,
    states: np.ndarray,
    actions: np.ndarray,
    masks: np.ndarray,
    targets: np.ndarray,
    weights: np.ndarray,
    batch_size: int = 512,
) -> dict[str, float]:
    n = len(states)
    if n == 0:
        return {"loss": 0.0, "top1": 0.0, "top2": 0.0}
    total_loss = 0.0
    total_w = 0.0
    top1_hits = 0
    top2_hits = 0

    for start in range(0, n, batch_size):
        end = min(n, start + batch_size)
        logits = net.forward(states[start:end], actions[start:end], masks[start:end])
        b_targets = targets[start:end]
        b_w = weights[start:end]

        l_max = np.max(logits, axis=-1, keepdims=True)
        exp = np.exp(np.clip(logits - l_max, -40.0, 40.0))
        probs = exp / np.maximum(np.sum(exp, axis=-1, keepdims=True), 1e-12)
        p_true = np.clip(probs[np.arange(end - start), b_targets], 1e-9, 1.0)
        total_loss += float(-np.sum(b_w * np.log(p_true)))
        total_w += float(np.sum(b_w))

        order = np.argsort(-logits, axis=-1)
        top1_hits += int(np.sum(order[:, 0] == b_targets))
        top2_hits += int(np.sum((order[:, 0] == b_targets) | (order[:, 1] == b_targets)))

    return {
        "loss": total_loss / max(total_w, 1e-12),
        "top1": top1_hits / n,
        "top2": top2_hits / n,
    }


def train_pointer_network(
    episodes: list[dict[str, Any]],
    catalog: PriorCatalog,
    d_model: int = 48,
    epochs: int = 25,
    batch_size: int = 256,
    lr: float = 3e-3,
    weight_decay: float = 1e-4,
    seed: int = 42,
    val_ratio: float = 0.15,
    out_onnx: Path | None = None,
    out_metrics: Path | None = None,
) -> tuple[EntityPointerNet, dict[str, Any]]:
    t0 = time.perf_counter()
    states, actions, masks, targets, weights = vectorize_episodes(episodes, catalog)
    n = len(states)
    rng = np.random.default_rng(seed)
    perm = rng.permutation(n)
    val_n = max(1, int(n * val_ratio)) if n >= 10 else 0
    val_idx = perm[:val_n]
    tr_idx = perm[val_n:]

    tr_s, tr_a, tr_m, tr_y, tr_w = states[tr_idx], actions[tr_idx], masks[tr_idx], targets[tr_idx], weights[tr_idx]
    va_s, va_a, va_m, va_y, va_w = states[val_idx], actions[val_idx], masks[val_idx], targets[val_idx], weights[val_idx]

    net = EntityPointerNet(state_dim=STATE_DIM, act_dim=ACT_DIM, d_model=d_model, seed=seed)

    # AdamW state
    m_state = {k: np.zeros_like(v) for k, v in net.params.items()}
    v_state = {k: np.zeros_like(v) for k, v in net.params.items()}
    beta1, beta2, eps = 0.9, 0.999, 1e-8
    step = 0

    best_val_top1 = -1.0
    best_params = {k: v.copy() for k, v in net.params.items()}
    history: list[dict[str, float]] = []

    for epoch in range(1, epochs + 1):
        ep_perm = rng.permutation(len(tr_s))
        # Cosine LR decay
        cur_lr = lr * (0.15 + 0.85 * 0.5 * (1.0 + math.cos(math.pi * (epoch - 1) / max(1, epochs))))
        tr_loss_acc = 0.0
        tr_batches = 0

        for start in range(0, len(tr_s), batch_size):
            bidx = ep_perm[start : start + batch_size]
            loss, grads, _ = net.loss_and_grads(tr_s[bidx], tr_a[bidx], tr_m[bidx], tr_y[bidx], tr_w[bidx])
            step += 1
            bc1 = 1.0 - beta1**step
            bc2 = 1.0 - beta2**step

            for k, p in net.params.items():
                g = np.clip(grads[k], -5.0, 5.0)
                m_state[k] = beta1 * m_state[k] + (1.0 - beta1) * g
                v_state[k] = beta2 * v_state[k] + (1.0 - beta2) * (g * g)
                m_hat = m_state[k] / bc1
                v_hat = v_state[k] / bc2
                if p.ndim >= 2:
                    p -= cur_lr * weight_decay * p
                p -= cur_lr * m_hat / (np.sqrt(v_hat) + eps)

            tr_loss_acc += loss
            tr_batches += 1

        va_eval = evaluate_model(net, va_s, va_a, va_m, va_y, va_w) if val_n > 0 else {"loss": 0.0, "top1": 0.0, "top2": 0.0}
        tr_eval_loss = tr_loss_acc / max(1, tr_batches)
        history.append({"epoch": epoch, "train_loss": round(tr_eval_loss, 4), "val_loss": round(va_eval["loss"], 4), "val_top1": round(va_eval["top1"], 4)})

        if val_n == 0 or va_eval["top1"] >= best_val_top1:
            best_val_top1 = va_eval["top1"]
            best_params = {k: v.copy() for k, v in net.params.items()}

        if epoch == 1 or epoch == epochs or epoch % 5 == 0:
            print(
                f"[train] epoch {epoch:02d}/{epochs} | lr={cur_lr:.4f} | "
                f"train_loss={tr_eval_loss:.4f} | val_loss={va_eval['loss']:.4f} | "
                f"val_top1={va_eval['top1'] * 100:.2f}% | val_top2={va_eval['top2'] * 100:.2f}%"
            )

    net.params = best_params
    final_train = evaluate_model(net, tr_s, tr_a, tr_m, tr_y, tr_w)
    final_val = evaluate_model(net, va_s, va_a, va_m, va_y, va_w) if val_n > 0 else final_train

    onnx_parity_max_diff = None
    onnx_size_bytes = 0
    if out_onnx is not None:
        net.export_onnx(out_onnx, max_actions=MAX_ACTIONS)
        onnx_size_bytes = out_onnx.stat().st_size
        # Verify numerical parity with onnxruntime immediately!
        sess = ort.InferenceSession(str(out_onnx), providers=["CPUExecutionProvider"])
        sample_k = min(32, len(states))
        np_out = net.forward(states[:sample_k], actions[:sample_k], masks[:sample_k])
        ort_out = sess.run(
            ["logits"],
            {
                "state_feat": states[:sample_k],
                "action_feats": actions[:sample_k],
                "action_mask": masks[:sample_k],
            },
        )[0]
        onnx_parity_max_diff = float(np.max(np.abs(np_out - ort_out)))
        print(
            f"[onnx] Exported {out_onnx} ({onnx_size_bytes:,} bytes) | "
            f"onnxruntime parity max_abs_diff={onnx_parity_max_diff:.2e}"
        )
        if onnx_parity_max_diff > 1e-3:
            raise RuntimeError(f"ONNX numerical parity failed: {onnx_parity_max_diff}")

    elapsed = time.perf_counter() - t0
    metrics = {
        "totalEpisodes": n,
        "trainEpisodes": len(tr_s),
        "valEpisodes": val_n,
        "dModel": d_model,
        "epochs": epochs,
        "paramCount": int(sum(v.size for v in net.params.values())),
        "trainLoss": round(final_train["loss"], 5),
        "trainTop1": round(final_train["top1"], 5),
        "valLoss": round(final_val["loss"], 5),
        "valTop1": round(final_val["top1"], 5),
        "valTop2": round(final_val["top2"], 5),
        "onnxSizeBytes": onnx_size_bytes,
        "onnxParityMaxDiff": onnx_parity_max_diff,
        "elapsedSeconds": round(elapsed, 2),
    }

    if out_metrics is not None:
        out_metrics.parent.mkdir(parents=True, exist_ok=True)
        out_metrics.write_text(json.dumps(metrics, ensure_ascii=False, indent=2), encoding="utf-8")

    return net, metrics


def main() -> int:
    parser = argparse.ArgumentParser(description="Train XingShu Advisor Phase 2 Entity-Attention Pointer ONNX model.")
    parser.add_argument("--priors", type=Path, default=DEFAULT_PRIORS_PATH)
    parser.add_argument("--dataset", type=Path, default=None, help="Pre-extracted JSONL episodes file")
    parser.add_argument("--live-snapshots", type=Path, default=None, help="Anonymized live_snapshots.jsonl")
    parser.add_argument("--prior-episodes", type=int, default=6000)
    parser.add_argument("--d-model", type=int, default=48)
    parser.add_argument("--epochs", type=int, default=25)
    parser.add_argument("--batch-size", type=int, default=256)
    parser.add_argument("--lr", type=float, default=3e-3)
    parser.add_argument(
        "--out-onnx",
        type=Path,
        default=Path(__file__).resolve().parent.parent / "data" / "models" / "advisor_pointer_v1.onnx",
    )
    parser.add_argument(
        "--out-metrics",
        type=Path,
        default=Path(__file__).resolve().parent.parent / "data" / "models" / "advisor_pointer_v1.metrics.json",
    )
    args = parser.parse_args()

    catalog = PriorCatalog.load(args.priors)
    episodes: list[dict[str, Any]] = []

    if args.dataset and args.dataset.exists():
        episodes.extend(
            json.loads(line)
            for line in args.dataset.read_text(encoding="utf-8").splitlines()
            if line.strip()
        )
    if args.live_snapshots and args.live_snapshots.exists():
        snaps = [
            json.loads(line)
            for line in args.live_snapshots.read_text(encoding="utf-8").splitlines()
            if line.strip()
        ]
        episodes.extend(build_episodes_from_live_snapshots(snaps, catalog))
    if not episodes or args.prior_episodes > 0:
        episodes.extend(build_episodes_from_public_priors(catalog, num_episodes=args.prior_episodes))

    print(f"[train] Loaded {len(episodes)} total training episodes.")
    _, metrics = train_pointer_network(
        episodes=episodes,
        catalog=catalog,
        d_model=args.d_model,
        epochs=args.epochs,
        batch_size=args.batch_size,
        lr=args.lr,
        out_onnx=args.out_onnx,
        out_metrics=args.out_metrics,
    )
    print("[train] Final metrics:", json.dumps(metrics, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
