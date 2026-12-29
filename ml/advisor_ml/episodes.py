"""
Canonical zero-PII Episode JSONL I/O, Stability-First Role-Aware Milestone Reward Shaping,
GAE, and Balanced Multi-Kind Training Batch Builder shared by:
  - sim_82016.py (headless self-play episodes)
  - XingShu.OfflinePve.dll (real in-game offline 82016 episodes)
"""

from __future__ import annotations

import gzip
import json
import math
from pathlib import Path
from typing import Any

import numpy as np

from .schema import ACT_DIM_V2, MAX_ACTIONS_V2, PriorCatalog, STATE_DIM_V2, encode_decision_frame_v2


def save_episodes_jsonl(episodes: list[dict[str, Any]], path: Path | str, append: bool = False) -> int:
    p = Path(path)
    p.parent.mkdir(parents=True, exist_ok=True)
    is_gz = p.suffix.lower() == ".gz"
    mode = "at" if append else "wt"
    count = 0
    opener = gzip.open if is_gz else open
    with opener(p, mode, encoding="utf-8") as f:
        for ep in episodes:
            f.write(json.dumps(ep, ensure_ascii=False, separators=(",", ":")) + "\n")
            count += 1
    return count


def load_episodes_jsonl(path: Path | str, max_episodes: int = 0) -> list[dict[str, Any]]:
    p = Path(path)
    if not p.exists():
        return []
    is_gz = p.suffix.lower() == ".gz"
    out: list[dict[str, Any]] = []
    opener = gzip.open if is_gz else open
    with opener(p, "rt", encoding="utf-8") as f:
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

    Stability-first shaping:
      - Heavily penalizes hero deaths (-0.16/death -> protects Boss Progress clock!)
      - Rewards Clues (+0.06), Missions (+0.05), DPS Star-Ups (+0.04), Support ATM funding (+0.03),
        and Revealed-Boss damage (+0.35 * dhp / bmax).
      - Strictly capped in [-0.65, +0.65] total per episode so terminal win (+1.0) / loss (-1.0)
        ALWAYS dominates optimization!
    """
    steps = episode.get("steps") or []
    T = len(steps)
    if T == 0:
        empty = np.zeros((0,), dtype=np.float32)
        return empty, empty, empty

    outcome = episode.get("outcome") or {}
    win = 1.0 if bool(outcome.get("win", False)) else 0.0
    deaths_final = int(outcome.get("teamDeaths", 0))
    # Stability bonus for clean 0-death victory, penalty for messy deaths
    terminal_r = (1.10 if deaths_final == 0 else 0.92) if win > 0.5 else -1.05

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
            dr += 0.02 * max(0, int(snap.get("dpsStars", 0)) - int(prev_snap.get("dpsStars", 0)))
            dr += 0.025 * max(0, int(snap.get("transfers", 0)) - int(prev_snap.get("transfers", 0)))
            dr -= 0.16 * max(0, int(snap.get("deaths", 0)) - int(prev_snap.get("deaths", 0)))
            if snap.get("bossRevealed") and prev_snap.get("bossRevealed"):
                bmax = max(1, int(snap.get("bossMaxHp", 1)))
                dhp = max(0, int(prev_snap.get("bossHp", 0)) - int(snap.get("bossHp", 0)))
                dr += 0.35 * (dhp / float(bmax))
            # Enforce cumulative shaping cap in [-0.65, +0.65]
            new_tot = max(-0.65, min(0.65, shaping_total + dr))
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

    adv_arr = np.array(advs, dtype=np.float32)
    adv_std = float(np.std(adv_arr))
    if adv_std > 1e-5:
        adv_arr = (adv_arr - float(np.mean(adv_arr))) / (adv_std + 1e-6)
    adv_arr = np.clip(adv_arr, -4.0, 4.0)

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
