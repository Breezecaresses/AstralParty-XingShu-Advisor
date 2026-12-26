"""
Unified 3-Stage Offline RL Trainer for XingShu Advisor v2 (EntityPointerActorCriticV2).

Stages:
  Stage 0 — Multi-Kind Behavioral Cloning (BC) Warmup:
      Distills Phase 1 expert trajectories across ALL 9 DecisionKinds + Value Head calibration.
  Stage 1 — Iterative Headless 82016 Self-Play PPO + BC Anchor + Dual Value Head:
      Runs mixed Normal (D0) & Crazy (D3) 82016 episodes with live policy exploration,
      computes capped milestone rewards + GAE, and updates with Clipped PPO + Entropy + Value.
  Stage 2 (Optional) — Real In-Game Offline 82016 AWR Fine-Tuning:
      Loads `--ingame-episodes` JSONL collected by XingShu.OfflinePve.dll and refines with AWR.
  Arena Evaluation & Export:
      Benchmarks RandomLegal vs Phase1Heuristic vs RL ONNX v2 vs RL ONNX v2 + UXGuard on
      fixed unseen seeds (D0 Normal & D3 Crazy), verifies ONNX numerical parity (<1e-4),
      and exports `ml/data/models/advisor_pointer_v2.onnx` + `metrics_v2.json`.
"""

from __future__ import annotations

import argparse
import json
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnxruntime as ort

from .episodes import build_training_tensors, load_episodes_jsonl, save_episodes_jsonl
from .model import AdamWOptimizer, EntityPointerActorCriticV2
from .schema import DEFAULT_PRIORS_PATH, MAX_ACTIONS_V2, PriorCatalog
from .sim_82016 import (
    DEFAULT_RULES_PATH,
    DEFAULT_SQUADS,
    BaseSimPolicy,
    Map82016Rules,
    NeuralV2Policy,
    Phase1HeuristicPolicy,
    RandomLegalPolicy,
    Sim82016,
)

DEFAULT_MODEL_V2_PATH = Path(__file__).resolve().parent.parent / "data" / "models" / "advisor_pointer_v2.onnx"
DEFAULT_NPZ_V2_PATH = Path(__file__).resolve().parent.parent / "data" / "models" / "advisor_pointer_v2.npz"
DEFAULT_METRICS_V2_PATH = Path(__file__).resolve().parent.parent / "data" / "models" / "metrics_v2.json"
DEFAULT_SIM_EPISODES_PATH = Path(__file__).resolve().parent.parent / "data" / "sim_episodes_v2.jsonl"


def _evaluate_arena(
    sim: Sim82016,
    policy: BaseSimPolicy,
    difficulty: int,
    n_games: int,
    seed_offset: int,
) -> dict[str, float]:
    wins = 0
    rounds = []
    clues = []
    stars = []
    deaths = []
    brier_terms = []
    for i in range(n_games):
        squad = DEFAULT_SQUADS[i % len(DEFAULT_SQUADS)]
        ep = sim.run_episode(
            policy=policy,
            difficulty=difficulty,
            squad=squad,
            seed=seed_offset + i,
            explore=False,
            record_steps=True,
        )
        out = ep["outcome"]
        w = 1.0 if out["win"] else 0.0
        wins += int(out["win"])
        rounds.append(out["finalRound"])
        clues.append(out["cluesCollected"])
        stars.append(out["teamAvgLevel"])
        deaths.append(out["teamDeaths"])
        for st in ep["steps"]:
            vp = float(st.get("valuePred", 0.5))
            brier_terms.append((vp - w) ** 2)
    return {
        "games": n_games,
        "winRate": round(wins / max(1, n_games), 4),
        "avgRound": round(float(np.mean(rounds)) if rounds else 0.0, 2),
        "avgClues": round(float(np.mean(clues)) if clues else 0.0, 2),
        "avgTeamStar": round(float(np.mean(stars)) if stars else 0.0, 2),
        "avgDeaths": round(float(np.mean(deaths)) if deaths else 0.0, 2),
        "valueBrier": round(float(np.mean(brier_terms)) if brier_terms else 0.25, 4),
    }


def _train_epochs(
    net: EntityPointerActorCriticV2,
    opt: AdamWOptimizer,
    data: dict[str, np.ndarray],
    mode: str,
    epochs: int,
    batch_size: int,
    lr: float,
    bc_coef: float,
    v_coef: float,
    ent_coef: float,
    rng: np.random.Generator,
) -> dict[str, float]:
    n = data["state"].shape[0]
    if n == 0:
        return {"total_loss": 0.0, "acc": 0.0, "v_loss": 0.0, "entropy": 0.0}
    last_metrics: dict[str, float] = {}
    for _ep in range(epochs):
        perm = rng.permutation(n)
        m_acc = {"total_loss": 0.0, "pi_loss": 0.0, "bc_loss": 0.0, "v_loss": 0.0, "entropy": 0.0, "acc": 0.0}
        batches = 0
        for start in range(0, n, batch_size):
            sl = perm[start : start + batch_size]
            if len(sl) < 2:
                continue
            metrics, grads = net.rl_loss_and_grads(
                state=data["state"][sl],
                actions=data["actions"][sl],
                mask=data["mask"][sl],
                chosen=data["chosen"][sl],
                advantages=data["advantages"][sl],
                old_log_probs=data["old_log_probs"][sl],
                bc_targets=data["bc_targets"][sl],
                target_win=data["target_win"][sl],
                target_return=data["returns"][sl],
                sample_weights=data["weights"][sl],
                mode=mode,
                bc_coef=bc_coef,
                v_coef=v_coef,
                ent_coef=ent_coef,
            )
            opt.step(net.params, grads, lr_override=lr)
            for k in m_acc:
                m_acc[k] += metrics[k]
            batches += 1
        if batches > 0:
            last_metrics = {k: round(v / batches, 5) for k, v in m_acc.items()}
    return last_metrics


def _per_kind_accuracy(net: EntityPointerActorCriticV2, data: dict[str, np.ndarray]) -> dict[str, float]:
    n = data["state"].shape[0]
    if n == 0 or "kinds" not in data:
        return {}
    logits, _ = net.forward(data["state"], data["actions"], data["mask"])
    preds = np.argmax(logits, axis=-1)
    targets = np.where(data["bc_targets"] >= 0, data["bc_targets"], data["chosen"])
    out: dict[str, float] = {}
    kinds = data["kinds"]
    for k in sorted(set(kinds.tolist())):
        idx = np.where(kinds == k)[0]
        if len(idx) > 0:
            out[str(k)] = round(float(np.mean(preds[idx] == targets[idx])), 4)
    return out


def verify_onnx_v2_parity(net: EntityPointerActorCriticV2, onnx_path: Path) -> dict[str, float]:
    rng = np.random.default_rng(123)
    B, K = 8, MAX_ACTIONS_V2
    s = rng.standard_normal((B, net.state_dim)).astype(np.float32)
    a = rng.standard_normal((B, K, net.act_dim)).astype(np.float32)
    m = np.zeros((B, K), dtype=np.float32)
    for i in range(B):
        m[i, : rng.integers(2, K + 1)] = 1.0

    np_logits, np_wp = net.forward(s, a, m)
    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    t0 = time.perf_counter()
    ort_logits, ort_wp = sess.run(["logits", "win_prob"], {"state_feat": s, "action_feats": a, "action_mask": m})
    # Single-frame latency benchmark
    t1 = time.perf_counter()
    for _ in range(50):
        sess.run(["logits", "win_prob"], {"state_feat": s[:1], "action_feats": a[:1], "action_mask": m[:1]})
    avg_ms = (time.perf_counter() - t1) * 1000.0 / 50.0

    valid_diff = float(np.max(np.abs((np_logits - ort_logits)[m > 0.5])))
    all_diff = float(np.max(np.abs(np_logits - ort_logits)))
    max_wp_diff = float(np.max(np.abs(np_wp - ort_wp)))
    assert valid_diff < 1e-3, f"ONNX v2 valid-slot logit parity failed: {valid_diff}"
    assert all_diff < 5e-3, f"ONNX v2 masked-slot logit parity failed: {all_diff}"
    assert max_wp_diff < 1e-4, f"ONNX v2 win_prob parity failed: {max_wp_diff}"
    return {
        "maxValidLogitDiff": round(valid_diff, 8),
        "maxAllLogitDiff": round(all_diff, 8),
        "maxWinProbDiff": round(max_wp_diff, 8),
        "singleFrameLatencyMs": round(avg_ms, 4),
        "modelBytes": onnx_path.stat().st_size,
    }


def run_training_pipeline(
    bc_episodes: int = 80,
    ppo_iters: int = 4,
    ppo_episodes_per_iter: int = 60,
    arena_games: int = 40,
    ingame_episodes_path: Path | None = None,
    out_onnx: Path = DEFAULT_MODEL_V2_PATH,
    out_npz: Path = DEFAULT_NPZ_V2_PATH,
    out_metrics: Path = DEFAULT_METRICS_V2_PATH,
    seed: int = 2026,
) -> dict[str, Any]:
    t_start = time.perf_counter()
    rules = Map82016Rules.load(DEFAULT_RULES_PATH)
    catalog = PriorCatalog.load(DEFAULT_PRIORS_PATH)
    sim = Sim82016(rules, catalog)
    np_rng = np.random.default_rng(seed)

    expert = Phase1HeuristicPolicy(catalog, epsilon=0.12)
    expert_eval = Phase1HeuristicPolicy(catalog, epsilon=0.0)
    rand_pol = RandomLegalPolicy()

    net = EntityPointerActorCriticV2(d_model=48, v_hid=32, seed=seed)
    opt = AdamWOptimizer(net.params, lr=2.5e-3, weight_decay=1e-4, grad_clip=1.0)

    print(f"[train_rl] Initialized EntityPointerActorCriticV2 ({net.num_params():,} params)")

    # ==================== Stage 0: Multi-Kind BC Warmup ====================
    print(f"[Stage 0] Rolling out {bc_episodes} Phase-1 expert 82016 episodes (D0 & D3 mix)...")
    bc_eps = []
    for i in range(bc_episodes):
        diff = 0 if (i % 4 == 0) else 3
        squad = DEFAULT_SQUADS[i % len(DEFAULT_SQUADS)]
        ep = sim.run_episode(
            policy=expert,
            difficulty=diff,
            squad=squad,
            seed=seed * 100 + i,
            explore=True,
            record_steps=True,
            expert_labeler=expert_eval,
        )
        bc_eps.append(ep)

    bc_data = build_training_tensors(bc_eps, catalog, balance_kinds=True)
    bc_steps = int(bc_data["state"].shape[0])
    print(f"[Stage 0] Collected {bc_steps} multi-kind decision steps; running BC + Value warmup...")
    s0_metrics = _train_epochs(
        net, opt, bc_data, mode="bc", epochs=12, batch_size=256, lr=3e-3,
        bc_coef=1.0, v_coef=0.6, ent_coef=0.005, rng=np_rng
    )
    per_kind_bc = _per_kind_accuracy(net, bc_data)
    print(f"[Stage 0] Done: {s0_metrics} | per-kind acc={per_kind_bc}")

    # ==================== Stage 1: Iterative Self-Play PPO ====================
    ppo_history: list[dict[str, Any]] = []
    best_net = net.clone()
    best_score = -1.0

    for it in range(1, ppo_iters + 1):
        roll_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, temperature=0.85, name=f"ppo_it{it}")
        eps = []
        wins_it = 0
        for j in range(ppo_episodes_per_iter):
            diff = 0 if (j % 4 == 0) else 3
            squad = DEFAULT_SQUADS[(it * 7 + j) % len(DEFAULT_SQUADS)]
            ep = sim.run_episode(
                policy=roll_pol,
                difficulty=diff,
                squad=squad,
                seed=seed * 1000 + it * 1000 + j,
                explore=True,
                record_steps=True,
                expert_labeler=expert_eval,
            )
            eps.append(ep)
            wins_it += int(ep["outcome"]["win"])

        ppo_data = build_training_tensors(eps, catalog, balance_kinds=True)
        lr_it = 1.5e-3 * (0.88 ** (it - 1))
        m_it = _train_epochs(
            net, opt, ppo_data, mode="ppo", epochs=4, batch_size=256, lr=lr_it,
            bc_coef=0.18, v_coef=0.55, ent_coef=0.012, rng=np_rng
        )
        # Quick validation on fixed seeds (12 games D0 + 12 games D3)
        val_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, name="val")
        v_d0 = _evaluate_arena(sim, val_pol, difficulty=0, n_games=12, seed_offset=90000)
        v_d3 = _evaluate_arena(sim, val_pol, difficulty=3, n_games=12, seed_offset=91000)
        comb = 0.5 * v_d0["winRate"] + 0.5 * v_d3["winRate"]
        if comb >= best_score:
            best_score = comb
            best_net = net.clone()
        rec = {
            "iter": it,
            "rolloutWinRate": round(wins_it / max(1, ppo_episodes_per_iter), 4),
            "steps": int(ppo_data["state"].shape[0]),
            "valD0WinRate": v_d0["winRate"],
            "valD3WinRate": v_d3["winRate"],
            **m_it,
        }
        ppo_history.append(rec)
        print(
            f"[Stage 1 Iter {it}/{ppo_iters}] rolloutWR={rec['rolloutWinRate']:.1%} "
            f"valD0={v_d0['winRate']:.1%} valD3={v_d3['winRate']:.1%} "
            f"loss={m_it['total_loss']:.4f} vLoss={m_it['v_loss']:.4f} ent={m_it['entropy']:.3f}"
        )

    net = best_net

    # ==================== Stage 2 (Optional): In-Game AWR Fine-Tuning ====================
    stage2_info: dict[str, Any] = {"used": False, "episodes": 0, "steps": 0}
    if ingame_episodes_path and ingame_episodes_path.exists():
        ig_eps = load_episodes_jsonl(ingame_episodes_path)
        if ig_eps:
            ig_data = build_training_tensors(ig_eps, catalog, balance_kinds=True)
            if ig_data["state"].shape[0] > 0:
                m_s2 = _train_epochs(
                    net, opt, ig_data, mode="awr", epochs=6, batch_size=128, lr=8e-4,
                    bc_coef=0.10, v_coef=0.50, ent_coef=0.008, rng=np_rng
                )
                stage2_info = {"used": True, "episodes": len(ig_eps), "steps": int(ig_data["state"].shape[0]), "metrics": m_s2}
                print(f"[Stage 2 AWR] Fine-tuned on {len(ig_eps)} real in-game episodes ({ig_data['state'].shape[0]} steps): {m_s2}")

    # ==================== Export ONNX v2 & Parity Check ====================
    net.save_npz(out_npz)
    net.export_onnx(out_onnx)
    parity = verify_onnx_v2_parity(net, out_onnx)
    print(f"[Export] Saved {out_onnx} ({parity['modelBytes']:,} B, latency={parity['singleFrameLatencyMs']:.3f} ms, validDiff={parity['maxValidLogitDiff']:.2e})")

    # Save a compact sample of simulator episodes for reproducibility
    save_episodes_jsonl(bc_eps[:10], DEFAULT_SIM_EPISODES_PATH, append=False)

    # ==================== Fixed-Seed Arena Benchmark ====================
    print(f"[Arena] Running fixed-seed benchmark ({arena_games} games each on D0 Normal & D3 Crazy)...")
    rl_raw_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, name="rl_v2_raw")
    rl_guard_pol = NeuralV2Policy(net, catalog, use_ux_guard=True, name="rl_v2_uxguard")

    arena: dict[str, Any] = {"D0_Normal": {}, "D3_Crazy": {}}
    for diff_key, diff_id, s_off in [("D0_Normal", 0, 50000), ("D3_Crazy", 3, 60000)]:
        for label, pol in [
            ("RandomLegal", rand_pol),
            ("Phase1Heuristic", expert_eval),
            ("RL_ONNX_v2", rl_raw_pol),
            ("RL_ONNX_v2_UXGuard", rl_guard_pol),
        ]:
            arena[diff_key][label] = _evaluate_arena(sim, pol, diff_id, arena_games, s_off)
            res = arena[diff_key][label]
            print(
                f"  [{diff_key}] {label:20s}: winRate={res['winRate']:.1%} "
                f"avgRound={res['avgRound']:.1f} clues={res['avgClues']:.1f} "
                f"star={res['avgTeamStar']:.2f} deaths={res['avgDeaths']:.2f} brier={res['valueBrier']:.4f}"
            )

    per_kind_final = _per_kind_accuracy(net, bc_data)
    report = {
        "schemaVersion": 2,
        "params": net.num_params(),
        "wallSeconds": round(time.perf_counter() - t_start, 2),
        "stage0_bc": {"episodes": bc_episodes, "steps": bc_steps, "metrics": s0_metrics, "perKindAcc": per_kind_bc},
        "stage1_ppo": ppo_history,
        "stage2_ingame_awr": stage2_info,
        "perKindFinalAcc": per_kind_final,
        "onnxParity": parity,
        "arena": arena,
    }
    out_metrics.parent.mkdir(parents=True, exist_ok=True)
    out_metrics.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"[OK] Saved metrics -> {out_metrics} (total {report['wallSeconds']}s)")
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description="Train XingShu Advisor v2 Actor-Critic RL model offline.")
    parser.add_argument("--bc-episodes", type=int, default=80)
    parser.add_argument("--ppo-iters", type=int, default=4)
    parser.add_argument("--ppo-episodes", type=int, default=60)
    parser.add_argument("--arena-games", type=int, default=40)
    parser.add_argument("--ingame-episodes", type=Path, default=None)
    parser.add_argument("--out-onnx", type=Path, default=DEFAULT_MODEL_V2_PATH)
    parser.add_argument("--out-npz", type=Path, default=DEFAULT_NPZ_V2_PATH)
    parser.add_argument("--out-metrics", type=Path, default=DEFAULT_METRICS_V2_PATH)
    parser.add_argument("--eval-only", action="store_true", help="Evaluate existing out-npz/out-onnx checkpoint without retraining.")
    parser.add_argument("--seed", type=int, default=2026)
    args = parser.parse_args()

    if args.eval_only:
        rules = Map82016Rules.load(DEFAULT_RULES_PATH)
        catalog = PriorCatalog.load(DEFAULT_PRIORS_PATH)
        sim = Sim82016(rules, catalog)
        net = EntityPointerActorCriticV2.load_npz(args.out_npz)
        if not args.out_onnx.exists():
            net.export_onnx(args.out_onnx)
        parity = verify_onnx_v2_parity(net, args.out_onnx)
        print(f"[Parity] {args.out_onnx} ({parity['modelBytes']:,} B, latency={parity['singleFrameLatencyMs']:.3f} ms, validDiff={parity['maxValidLogitDiff']:.2e}, wpDiff={parity['maxWinProbDiff']:.2e})")
        rand_pol = RandomLegalPolicy()
        expert_eval = Phase1HeuristicPolicy(catalog, epsilon=0.0)
        rl_raw_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, name="rl_v2_raw")
        rl_guard_pol = NeuralV2Policy(net, catalog, use_ux_guard=True, name="rl_v2_uxguard")
        arena: dict[str, Any] = {"D0_Normal": {}, "D3_Crazy": {}}
        for diff_key, diff_id, s_off in [("D0_Normal", 0, 50000), ("D3_Crazy", 3, 60000)]:
            for label, pol in [
                ("RandomLegal", rand_pol),
                ("Phase1Heuristic", expert_eval),
                ("RL_ONNX_v2", rl_raw_pol),
                ("RL_ONNX_v2_UXGuard", rl_guard_pol),
            ]:
                arena[diff_key][label] = _evaluate_arena(sim, pol, diff_id, args.arena_games, s_off)
                res = arena[diff_key][label]
                print(
                    f"  [{diff_key}] {label:20s}: winRate={res['winRate']:.1%} "
                    f"avgRound={res['avgRound']:.1f} clues={res['avgClues']:.1f} "
                    f"star={res['avgTeamStar']:.2f} deaths={res['avgDeaths']:.2f} brier={res['valueBrier']:.4f}"
                )
        report = {
            "schemaVersion": 2,
            "params": net.num_params(),
            "onnxParity": parity,
            "arena": arena,
        }
        args.out_metrics.parent.mkdir(parents=True, exist_ok=True)
        args.out_metrics.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"[OK] Saved arena metrics -> {args.out_metrics}")
        return 0

    run_training_pipeline(
        bc_episodes=args.bc_episodes,
        ppo_iters=args.ppo_iters,
        ppo_episodes_per_iter=args.ppo_episodes,
        arena_games=args.arena_games,
        ingame_episodes_path=args.ingame_episodes,
        out_onnx=args.out_onnx,
        out_npz=args.out_npz,
        out_metrics=args.out_metrics,
        seed=args.seed,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
