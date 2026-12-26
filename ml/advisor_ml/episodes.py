"""
Canonical zero-PII Episode JSONL I/O, Capped Milestone Reward Shaping, GAE,
and Balanced Multi-Kind Training Batch Builder shared by:
  - sim_82016.py (headless self-play episodes)
  - XingShu.OfflinePve.dll (real in-game offline 82016 episodes)
"""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import numpy as np

from .schema import ACT_DIM_V2, MAX_ACTIONS_V2, PriorCatalog, STATE_DIM_V2, encode_decision_frame_v2


def save_episodes_jsonl(episodes: list[dict[str, Any]], path: Path | str, append: bool = False) -> int:
    p = Path(path)
    p.parent.mkdir(parents=True, exist_ok=True)
    mode = "a" if append else "w"
    count = 0
    with p.open(mode, encoding="utf-8") as f:
        for ep in episodes:
            f.write(json.dumps(ep, ensure_ascii=False, separators=(",", ":")) + "\n")
            count += 1
    return count


def load_episodes_jsonl(path: Path | str, max_episodes: int = 0) -> list[dict[str, Any]]:
    p = Path(path)
    if not p.exists():
        return []
    out: list[dict[str, Any]] = []
    with p.open("r", encoding="utf-8") as f:
        for line in f:
            s = line.strip()
            if not s:
                continue
            try:
                ep = json.loads(s)
                if isinstance(ep, dict) and isinstance(ep.get("steps"), list) and ep["steps"]:
                    out.append(ep)
                    if max_episodes > 0 and len(out) >= max_episodes:
                        break
            except json.JSONDecodeError:
                continue
    return out


def compute_episode_rewards_and_gae(
    episode: dict[str, Any],
    gamma: float = 0.985,
    gae_lambda: float = 0.95,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Computes (advantages [T], returns_01 [T], target_win [T]) for an episode.

    Milestone shaping is strictly capped in [-0.60, +0.60] total per episode so
    terminal win (+1.0) / loss (-1.0) ALWAYS dominates optimization!
    """
    steps = episode.get("steps") or []
    T = len(steps)
    if T == 0:
        empty = np.zeros((0,), dtype=np.float32)
        return empty, empty, empty

    outcome = episode.get("outcome") or {}
    win = 1.0 if bool(outcome.get("win", False)) else 0.0
    terminal_r = 1.0 if win > 0.5 else -1.0

    rewards = np.zeros((T,), dtype=np.float64)
    shaping_total = 0.0

    prev_snap = None
    for t, st in enumerate(steps):
        snap = st.get("snapshot")
        if snap and prev_snap:
            dr = 0.0
            dr += 0.06 * max(0, int(snap.get("clues", 0)) - int(prev_snap.get("clues", 0)))
            dr += 0.05 * max(0, int(snap.get("missions", 0)) - int(prev_snap.get("missions", 0)))
            dr += 0.03 * max(0, int(snap.get("teamStars", 0)) - int(prev_snap.get("teamStars", 0)))
            dr -= 0.08 * max(0, int(snap.get("deaths", 0)) - int(prev_snap.get("deaths", 0)))
            if snap.get("bossRevealed") and prev_snap.get("bossRevealed"):
                bmax = max(1, int(snap.get("bossMaxHp", 1)))
                dhp = max(0, int(prev_snap.get("bossHp", 0)) - int(snap.get("bossHp", 0)))
                dr += 0.25 * (dhp / float(bmax))
            # Enforce cumulative shaping cap in [-0.60, +0.60]
            new_tot = max(-0.60, min(0.60, shaping_total + dr))
            rewards[t] = new_tot - shaping_total
            shaping_total = new_tot
        prev_snap = snap

    rewards[-1] += terminal_r

    # Value baseline from stored valuePred (mapped [0,1] -> [-1,1])
    vals = np.array([2.0 * float(st.get("valuePred", 0.5)) - 1.0 for st in steps], dtype=np.float64)
    adv = np.zeros((T,), dtype=np.float64)
    last_gae = 0.0
    for t in range(T - 1, -1, -1):
        next_v = 0.0 if t == T - 1 else vals[t + 1]
        delta = rewards[t] + gamma * next_v - vals[t]
        last_gae = delta + gamma * gae_lambda * last_gae
        adv[t] = last_gae

    raw_returns = adv + vals
    # Map discounted return from [-1.6, +1.6] smoothly into [0, 1] for Value Head Huber target
    returns_01 = np.clip(0.5 + 0.35 * raw_returns, 0.0, 1.0).astype(np.float32)
    target_win = np.full((T,), win, dtype=np.float32)
    return adv.astype(np.float32), returns_01, target_win


def build_training_tensors(
    episodes: list[dict[str, Any]],
    catalog: PriorCatalog,
    max_actions: int = MAX_ACTIONS_V2,
    balance_kinds: bool = True,
) -> dict[str, np.ndarray]:
    """
    Converts a list of episodes into batched float32/int64 training arrays with
    optional sqrt inverse-frequency per-DecisionKind sample weights.
    """
    states: list[np.ndarray] = []
    act_feats: list[np.ndarray] = []
    act_masks: list[np.ndarray] = []
    chosen: list[int] = []
    old_lps: list[float] = []
    advs: list[float] = []
    rets: list[float] = []
    wins: list[float] = []
    bc_targets: list[int] = []
    kinds: list[str] = []

    for ep in episodes:
        ep_adv, ep_ret, ep_win = compute_episode_rewards_and_gae(ep)
        for t, st in enumerate(ep.get("steps") or []):
            frame = st.get("frame")
            if not frame or not (frame.get("actions") or []):
                continue
            c_idx = int(st.get("chosenIndex", 0))
            if c_idx < 0 or c_idx >= max_actions:
                continue
            s_arr, a_arr, m_arr = encode_decision_frame_v2(frame, catalog, max_actions=max_actions)
            if m_arr[0, c_idx] < 0.5:
                continue
            states.append(s_arr[0])
            act_feats.append(a_arr[0])
            act_masks.append(m_arr[0])
            chosen.append(c_idx)
            old_lps.append(float(st.get("oldLogProb", -1.0)))
            advs.append(float(ep_adv[t]))
            rets.append(float(ep_ret[t]))
            wins.append(float(ep_win[t]))
            bc_t = int(st.get("bcTarget", -1))
            if bc_t >= max_actions or (bc_t >= 0 and m_arr[0, bc_t] < 0.5):
                bc_t = -1
            bc_targets.append(bc_t)
            kinds.append(str(st.get("kind") or frame.get("kind") or "Unknown"))

    n = len(states)
    if n == 0:
        return {
            "state": np.zeros((0, STATE_DIM_V2), dtype=np.float32),
            "actions": np.zeros((0, max_actions, ACT_DIM_V2), dtype=np.float32),
            "mask": np.zeros((0, max_actions), dtype=np.float32),
            "chosen": np.zeros((0,), dtype=np.int64),
            "old_log_probs": np.zeros((0,), dtype=np.float32),
            "advantages": np.zeros((0,), dtype=np.float32),
            "returns": np.zeros((0,), dtype=np.float32),
            "target_win": np.zeros((0,), dtype=np.float32),
            "bc_targets": np.zeros((0,), dtype=np.int64),
            "weights": np.zeros((0,), dtype=np.float32),
        }

    # Normalize advantages globally across batch
    adv_arr = np.array(advs, dtype=np.float32)
    adv_std = float(np.std(adv_arr))
    if adv_std > 1e-5:
        adv_arr = (adv_arr - float(np.mean(adv_arr))) / (adv_std + 1e-6)
    adv_arr = np.clip(adv_arr, -4.0, 4.0)

    # Per-kind sqrt inverse-frequency balancing so rare kinds (FillingStation, TargetSelect, MoveDice) aren't drowned
    w_arr = np.ones((n,), dtype=np.float32)
    if balance_kinds:
        counts: dict[str, int] = {}
        for k in kinds:
            counts[k] = counts.get(k, 0) + 1
        avg_cnt = n / max(1, len(counts))
        for i, k in enumerate(kinds):
            w_arr[i] = min(3.0, max(0.4, math.sqrt(avg_cnt / max(1, counts[k]))))

    return {
        "state": np.stack(states, axis=0).astype(np.float32),
        "actions": np.stack(act_feats, axis=0).astype(np.float32),
        "mask": np.stack(act_masks, axis=0).astype(np.float32),
        "chosen": np.array(chosen, dtype=np.int64),
        "old_log_probs": np.array(old_lps, dtype=np.float32),
        "advantages": adv_arr,
        "returns": np.array(rets, dtype=np.float32),
        "target_win": np.array(wins, dtype=np.float32),
        "bc_targets": np.array(bc_targets, dtype=np.int64),
        "weights": w_arr,
        "kinds": np.array(kinds),
    }
