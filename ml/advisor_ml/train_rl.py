"""
Unified 3-Stage Offline RL Trainer for XingShu Advisor v2 (Role-Aware 2-Support + 2-DPS Stability Edition).

Stages:
  Stage 0 — Multi-Kind Role-Aware Behavioral Cloning (BC) Warmup:
      Distills 2-Support (Seats 1-2) + 2-DPS (Seats 3-4) stability trajectories across ALL 9 DecisionKinds
      + Value Head calibration on both canonical squads and random 2-Sup/2-DPS compositions.
  Stage 1 — Iterative Crazy-Focused Self-Play PPO + Stability Value Head:
      Runs Crazy (D3, 85%) + Normal (D0, 15%) 82016 self-play episodes with live exploration,
      capped stability-first milestone shaping + GAE, and updates with Clipped PPO + BC Anchor + Entropy.
      Tracks the best checkpoint on unseen Crazy D3 validation seeds (prioritizing WinRate & low Deaths).
  Stage 2 (Optional) — Real In-Game Offline 82016 AWR Fine-Tuning.
  Arena Evaluation & Export:
      Benchmarks RandomLegal vs Phase1Heuristic vs RL_ONNX_v2 (raw) vs RL_ONNX_v2 + UXGuard on:
        - D0 Normal (canonical squads)
        - D3 Crazy Canonical (200 unseen seeds across 6 canonical 2-Sup + 2-DPS squads)
        - D3 Crazy Random Stress (100 unseen seeds with randomized 2-Sup + 2-DPS squads)
      Verifies ONNX dynamic-K numerical parity and exports `advisor_pointer_v2.onnx` + `metrics_v2.json`.
"""

from __future__ import annotations

import argparse
import json
import random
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
    sample_random_2sup_2dps_squad,
)
from .ux_guard import apply_ux_guard


class GuardedExpertPolicy(BaseSimPolicy):
    """Stability-first expert teacher combining Phase1RoleHeuristic + UXGuard v3."""

    name = "phase1_role_uxguard"

    def __init__(self, catalog: PriorCatalog, epsilon: float = 0.0):
        self.base = Phase1HeuristicPolicy(catalog, epsilon=0.0)
        self.epsilon = epsilon

    def select_action(
        self,
        frame: dict[str, Any],
        rng: random.Random,
        explore: bool = False,
    ) -> tuple[int, list[float], float]:
        actions = frame.get("actions") or []
        n = len(actions)
        if n == 0:
            return 0, [], 0.5
        scores = self.base.score_actions(frame)
        ranked, _, _, _ = apply_ux_guard(frame, scores)
        probs = [0.0] * n
        for item in ranked:
            idx = int(item["index"])
            if 0 <= idx < n:
                probs[idx] = float(item["prob"])
        best = int(ranked[0]["index"])
        if explore and self.epsilon > 0.0 and rng.random() < self.epsilon:
            legal = [i for i, a in enumerate(actions) if bool(a.get("enabled", True))]
            if len(legal) > 1:
                r = rng.random()
                acc = 0.0
                for i in legal:
                    acc += probs[i]
                    if r <= acc:
                        return i, probs, 0.5
        return best, probs, 0.5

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
    random_squads: bool = False,
) -> dict[str, Any]:
    wins = 0
    zero_death_wins = 0
    rounds = []
    clues = []
    stars = []
    dps_stars = []
    transfers = []
    deaths = []
    brier_terms = []
    squad_stats: dict[str, list[int]] = {}
    sq_rng = random.Random(seed_offset + 99991)

    for i in range(n_games):
        squad = sample_random_2sup_2dps_squad(sq_rng) if random_squads else DEFAULT_SQUADS[i % len(DEFAULT_SQUADS)]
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
        if out["win"] and out["teamDeaths"] == 0:
            zero_death_wins += 1
        rounds.append(out["finalRound"])
        clues.append(out["cluesCollected"])
        stars.append(out["teamAvgLevel"])
        dps_stars.append(out.get("dpsAvgLevel", out["teamAvgLevel"]))
        transfers.append(out.get("supportTransfers", 0))
        deaths.append(out["teamDeaths"])
        if not random_squads:
            sk = ",".join(str(x) for x in squad)
            st = squad_stats.setdefault(sk, [0, 0])
            st[0] += int(out["win"])
            st[1] += 1
        for st in ep["steps"]:
            vp = float(st.get("valuePred", 0.5))
            brier_terms.append((vp - w) ** 2)

    res: dict[str, Any] = {
        "games": n_games,
        "winRate": round(wins / max(1, n_games), 4),
        "zeroDeathWinRate": round(zero_death_wins / max(1, n_games), 4),
        "avgRound": round(float(np.mean(rounds)) if rounds else 0.0, 2),
        "avgClues": round(float(np.mean(clues)) if clues else 0.0, 2),
        "avgTeamStar": round(float(np.mean(stars)) if stars else 0.0, 2),
        "avgDpsStar": round(float(np.mean(dps_stars)) if dps_stars else 0.0, 2),
        "avgTransfers": round(float(np.mean(transfers)) if transfers else 0.0, 2),
        "avgDeaths": round(float(np.mean(deaths)) if deaths else 0.0, 2),
        "valueBrier": round(float(np.mean(brier_terms)) if brier_terms else 0.25, 4),
    }
    if squad_stats:
        res["bySquad"] = {k: round(v[0] / max(1, v[1]), 4) for k, v in squad_stats.items()}
    return res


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
    ort_logits, ort_wp = sess.run(["logits", "win_prob"], {"state_feat": s, "action_feats": a, "action_mask": m})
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
    bc_episodes: int = 160,
    ppo_iters: int = 8,
    ppo_episodes_per_iter: int = 100,
    arena_games: int = 200,
    random_stress_games: int = 100,
    d_model: int = 64,
    v_hid: int = 48,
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
    py_rng = random.Random(seed)

    expert = GuardedExpertPolicy(catalog, epsilon=0.06)
    expert_eval = Phase1HeuristicPolicy(catalog, epsilon=0.0)
    expert_teacher = GuardedExpertPolicy(catalog, epsilon=0.0)
    rand_pol = RandomLegalPolicy()

    net = EntityPointerActorCriticV2(d_model=d_model, v_hid=v_hid, seed=seed)
    opt = AdamWOptimizer(net.params, lr=2.5e-3, weight_decay=1e-4, grad_clip=1.0)

    print(f"[train_rl] Initialized Role-Aware EntityPointerActorCriticV2 (d={d_model}, vh={v_hid}, {net.num_params():,} params)")

    # ==================== Stage 0: Role-Aware Multi-Kind BC Warmup ====================
    print(f"[Stage 0] Rolling out {bc_episodes} Role-Aware 2-Sup/2-DPS expert episodes (90% D3 Crazy, 45% Random squads)...")
    bc_eps = []
    elite_win_eps = []
    bc_d3_wins = 0
    bc_d3_cnt = 0
    for i in range(bc_episodes):
        diff = 0 if (i % 10 == 0) else 3
        squad = sample_random_2sup_2dps_squad(py_rng) if (i % 9 in (2, 4, 6, 8)) else DEFAULT_SQUADS[i % len(DEFAULT_SQUADS)]
        ep = sim.run_episode(
            policy=expert,
            difficulty=diff,
            squad=squad,
            seed=seed * 100 + i,
            explore=True,
            record_steps=True,
            expert_labeler=expert_teacher,
        )
        bc_eps.append(ep)
        if diff == 3:
            bc_d3_cnt += 1
            bc_d3_wins += int(ep["outcome"]["win"])
            if ep["outcome"]["win"] and ep["outcome"]["teamDeaths"] == 0 and len(elite_win_eps) < 60:
                elite_win_eps.append(ep)

    bc_data = build_training_tensors(bc_eps, catalog, balance_kinds=True)
    bc_steps = int(bc_data["state"].shape[0])
    print(f"[Stage 0] Collected {bc_steps} steps (expert D3 rollout WR={bc_d3_wins}/{bc_d3_cnt}={bc_d3_wins/max(1,bc_d3_cnt):.1%}, elite0D={len(elite_win_eps)}); running BC + Value warmup...")
    s0_metrics = _train_epochs(
        net, opt, bc_data, mode="bc", epochs=16, batch_size=256, lr=3e-3,
        bc_coef=1.0, v_coef=0.65, ent_coef=0.003, rng=np_rng
    )
    per_kind_bc = _per_kind_accuracy(net, bc_data)
    print(f"[Stage 0] Done: {s0_metrics} | per-kind acc={per_kind_bc}")

    # Evaluate Stage 0 BC baseline on unseen validation set right away!
    val_raw0 = NeuralV2Policy(net, catalog, use_ux_guard=False, name="val_raw0")
    val_grd0 = NeuralV2Policy(net, catalog, use_ux_guard=True, name="val_grd0")
    v_raw0 = _evaluate_arena(sim, val_raw0, difficulty=3, n_games=60, seed_offset=91000, random_squads=False)
    v_grd0 = _evaluate_arena(sim, val_grd0, difficulty=3, n_games=60, seed_offset=91000, random_squads=False)
    v_rnd0 = _evaluate_arena(sim, val_grd0, difficulty=3, n_games=40, seed_offset=92000, random_squads=True)
    best_net = net.clone()
    best_score = (
        0.40 * v_grd0["winRate"]
        + 0.35 * v_raw0["winRate"]
        + 0.25 * v_rnd0["winRate"]
        - 0.05 * v_grd0["avgDeaths"]
        - 0.08 * v_grd0["valueBrier"]
    )
    print(
        f"[Stage 0 Val] valRaw={v_raw0['winRate']:.1%} valGuard={v_grd0['winRate']:.1%} "
        f"valRand={v_rnd0['winRate']:.1%} deaths={v_grd0['avgDeaths']:.2f} brier={v_grd0['valueBrier']:.4f}"
    )

    # ==================== Stage 1: Iterative Crazy D3 Self-Play PPO + Elite Replay ====================
    ppo_history: list[dict[str, Any]] = []

    for it in range(1, ppo_iters + 1):
        temp = max(0.40, 0.78 - 0.05 * (it - 1))
        roll_raw = NeuralV2Policy(net, catalog, use_ux_guard=False, temperature=temp, name=f"ppo_raw_it{it}")
        roll_grd = NeuralV2Policy(net, catalog, use_ux_guard=True, temperature=temp, name=f"ppo_grd_it{it}")
        eps = []
        wins_it = 0
        deaths_it = 0
        for j in range(ppo_episodes_per_iter):
            diff = 0 if (j % 10 == 0) else 3
            squad = sample_random_2sup_2dps_squad(py_rng) if (j % 9 in (2, 4, 6, 8)) else DEFAULT_SQUADS[(it * 5 + j) % len(DEFAULT_SQUADS)]
            # Mix 65% raw neural exploration + 35% UXGuard-aligned self-play for tight neural/guard synergy
            rpol = roll_grd if (j % 3 == 0) else roll_raw
            ep = sim.run_episode(
                policy=rpol,
                difficulty=diff,
                squad=squad,
                seed=seed * 1000 + it * 1000 + j,
                explore=True,
                record_steps=True,
                expert_labeler=expert_teacher,
            )
            eps.append(ep)
            wins_it += int(ep["outcome"]["win"])
            deaths_it += int(ep["outcome"]["teamDeaths"])
            if diff == 3 and ep["outcome"]["win"] and ep["outcome"]["teamDeaths"] == 0:
                if len(elite_win_eps) < 80:
                    elite_win_eps.append(ep)
                else:
                    elite_win_eps[py_rng.randrange(len(elite_win_eps))] = ep

        # Anchor PPO batch with a small elite 0-death D3 replay slice to prevent rare-kind forgetting
        replay_slice = py_rng.sample(elite_win_eps, min(20, len(elite_win_eps))) if elite_win_eps else []
        ppo_data = build_training_tensors(eps + replay_slice, catalog, balance_kinds=True)
        lr_it = 1.2e-3 * (0.88 ** (it - 1))
        bc_c = max(0.14, 0.28 - 0.02 * (it - 1))
        m_it = _train_epochs(
            net, opt, ppo_data, mode="ppo", epochs=4, batch_size=256, lr=lr_it,
            bc_coef=bc_c, v_coef=0.65, ent_coef=0.007, rng=np_rng
        )
        # Larger unseen Crazy D3 validation (60 canonical + 40 random 2-Sup/2-DPS) for low-variance selection!
        val_raw = NeuralV2Policy(net, catalog, use_ux_guard=False, name="val_raw")
        val_grd = NeuralV2Policy(net, catalog, use_ux_guard=True, name="val_grd")
        v_raw = _evaluate_arena(sim, val_raw, difficulty=3, n_games=60, seed_offset=91000, random_squads=False)
        v_grd = _evaluate_arena(sim, val_grd, difficulty=3, n_games=60, seed_offset=91000, random_squads=False)
        v_rnd = _evaluate_arena(sim, val_grd, difficulty=3, n_games=40, seed_offset=92000, random_squads=True)
        comb = (
            0.40 * v_grd["winRate"]
            + 0.35 * v_raw["winRate"]
            + 0.25 * v_rnd["winRate"]
            - 0.05 * v_grd["avgDeaths"]
            - 0.08 * v_grd["valueBrier"]
        )
        if comb >= best_score:
            best_score = comb
            best_net = net.clone()
        rec = {
            "iter": it,
            "rolloutWinRate": round(wins_it / max(1, ppo_episodes_per_iter), 4),
            "rolloutAvgDeaths": round(deaths_it / max(1, ppo_episodes_per_iter), 3),
            "steps": int(ppo_data["state"].shape[0]),
            "valD3RawWR": v_raw["winRate"],
            "valD3GuardWR": v_grd["winRate"],
            "valD3RandGuardWR": v_rnd["winRate"],
            "valD3GuardDeaths": v_grd["avgDeaths"],
            "valD3Brier": v_grd["valueBrier"],
            **m_it,
        }
        ppo_history.append(rec)
        print(
            f"[Stage 1 Iter {it}/{ppo_iters}] rollWR={rec['rolloutWinRate']:.1%} "
            f"valRaw={v_raw['winRate']:.1%} valGuard={v_grd['winRate']:.1%} valRand={v_rnd['winRate']:.1%} "
            f"deaths={v_grd['avgDeaths']:.2f} brier={v_grd['valueBrier']:.4f} vLoss={m_it['v_loss']:.4f}"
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
                    bc_coef=0.12, v_coef=0.50, ent_coef=0.008, rng=np_rng
                )
                stage2_info = {"used": True, "episodes": len(ig_eps), "steps": int(ig_data["state"].shape[0]), "metrics": m_s2}
                print(f"[Stage 2 AWR] Fine-tuned on {len(ig_eps)} real in-game episodes ({ig_data['state'].shape[0]} steps): {m_s2}")

    # ==================== Export ONNX v2 & Parity Check ====================
    net.save_npz(out_npz)
    net.export_onnx(out_onnx)
    parity = verify_onnx_v2_parity(net, out_onnx)
    print(f"[Export] Saved {out_onnx} ({parity['modelBytes']:,} B, latency={parity['singleFrameLatencyMs']:.3f} ms, validDiff={parity['maxValidLogitDiff']:.2e})")

    save_episodes_jsonl(bc_eps[:10], DEFAULT_SIM_EPISODES_PATH, append=False)

    # ==================== Large-Scale Unseen Arena Benchmark ====================
    print(f"[Arena] Running unseen benchmarks (D0={min(60, arena_games)}, D3_Canonical={arena_games}, D3_Random={random_stress_games})...")
    rl_raw_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, name="rl_v2_raw")
    rl_guard_pol = NeuralV2Policy(net, catalog, use_ux_guard=True, name="rl_v2_uxguard")

    arena: dict[str, Any] = {"D0_Normal": {}, "D3_Crazy_Canonical": {}, "D3_Crazy_Random2Sup2Dps": {}}
    bench_suites = [
        ("D0_Normal", 0, min(60, arena_games), 50000, False),
        ("D3_Crazy_Canonical", 3, arena_games, 60000, False),
        ("D3_Crazy_Random2Sup2Dps", 3, random_stress_games, 70000, True),
    ]
    for suite_key, diff_id, n_g, s_off, is_rand in bench_suites:
        for label, pol in [
            ("RandomLegal", rand_pol),
            ("Phase1RoleHeuristic", expert_eval),
            ("RL_ONNX_v2_Raw", rl_raw_pol),
            ("RL_ONNX_v2_UXGuard", rl_guard_pol),
        ]:
            arena[suite_key][label] = _evaluate_arena(sim, pol, diff_id, n_g, s_off, random_squads=is_rand)
            res = arena[suite_key][label]
            print(
                f"  [{suite_key:23s}] {label:20s}: WR={res['winRate']:.1%} (0-death={res['zeroDeathWinRate']:.1%}) "
                f"R={res['avgRound']:.1f} clues={res['avgClues']:.1f} star={res['avgTeamStar']:.2f} "
                f"dpsStar={res['avgDpsStar']:.2f} tx={res['avgTransfers']:.1f} deaths={res['avgDeaths']:.2f} brier={res['valueBrier']:.4f}"
            )

    per_kind_final = _per_kind_accuracy(net, bc_data)
    report = {
        "schemaVersion": 2,
        "roleScheme": "P1-P2 Support / P3-P4 DPS",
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
    parser = argparse.ArgumentParser(description="Train Role-Aware 2-Sup/2-DPS XingShu Advisor v2 RL model offline.")
    parser.add_argument("--bc-episodes", type=int, default=160)
    parser.add_argument("--ppo-iters", type=int, default=8)
    parser.add_argument("--ppo-episodes", type=int, default=100)
    parser.add_argument("--arena-games", type=int, default=200)
    parser.add_argument("--random-stress-games", type=int, default=100)
    parser.add_argument("--d-model", type=int, default=64)
    parser.add_argument("--v-hid", type=int, default=48)
    parser.add_argument("--ingame-episodes", type=Path, default=None)
    parser.add_argument("--out-onnx", type=Path, default=DEFAULT_MODEL_V2_PATH)
    parser.add_argument("--out-npz", type=Path, default=DEFAULT_NPZ_V2_PATH)
    parser.add_argument("--out-metrics", type=Path, default=DEFAULT_METRICS_V2_PATH)
    parser.add_argument("--eval-only", action="store_true")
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
        print(f"[Parity] {args.out_onnx} ({parity['modelBytes']:,} B, latency={parity['singleFrameLatencyMs']:.3f} ms)")
        rand_pol = RandomLegalPolicy()
        expert_eval = Phase1HeuristicPolicy(catalog, epsilon=0.0)
        rl_raw_pol = NeuralV2Policy(net, catalog, use_ux_guard=False, name="rl_v2_raw")
        rl_guard_pol = NeuralV2Policy(net, catalog, use_ux_guard=True, name="rl_v2_uxguard")
        arena: dict[str, Any] = {"D0_Normal": {}, "D3_Crazy_Canonical": {}, "D3_Crazy_Random2Sup2Dps": {}}
        for suite_key, diff_id, n_g, s_off, is_rand in [
            ("D0_Normal", 0, min(60, args.arena_games), 50000, False),
            ("D3_Crazy_Canonical", 3, args.arena_games, 60000, False),
            ("D3_Crazy_Random2Sup2Dps", 3, args.random_stress_games, 70000, True),
        ]:
            for label, pol in [
                ("RandomLegal", rand_pol),
                ("Phase1RoleHeuristic", expert_eval),
                ("RL_ONNX_v2_Raw", rl_raw_pol),
                ("RL_ONNX_v2_UXGuard", rl_guard_pol),
            ]:
                arena[suite_key][label] = _evaluate_arena(sim, pol, diff_id, n_g, s_off, random_squads=is_rand)
                res = arena[suite_key][label]
                print(
                    f"  [{suite_key:23s}] {label:20s}: WR={res['winRate']:.1%} (0-death={res['zeroDeathWinRate']:.1%}) "
                    f"R={res['avgRound']:.1f} clues={res['avgClues']:.1f} star={res['avgTeamStar']:.2f} "
                    f"dpsStar={res['avgDpsStar']:.2f} tx={res['avgTransfers']:.1f} deaths={res['avgDeaths']:.2f} brier={res['valueBrier']:.4f}"
                )
        return 0

    run_training_pipeline(
        bc_episodes=args.bc_episodes,
        ppo_iters=args.ppo_iters,
        ppo_episodes_per_iter=args.ppo_episodes,
        arena_games=args.arena_games,
        random_stress_games=args.random_stress_games,
        d_model=args.d_model,
        v_hid=args.v_hid,
        ingame_episodes_path=args.ingame_episodes,
        out_onnx=args.out_onnx,
        out_npz=args.out_npz,
        out_metrics=args.out_metrics,
        seed=args.seed,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
