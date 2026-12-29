"""
Anonymized training dataset builder for Phase 2 Offline Imitation Learning.

Supports TWO complementary data sources (both strictly ZERO PII — no UIDs, nicknames,
or room IDs are ever retained):
  1) Real anonymized snapshots extracted from XingShu Server's `official_live_rooms`
     (snapshots JSONL: {"heroId", "arenaId", "round", "difficulty", "hp", "maxHp", "atk", "def", "gold", "chips": [...]})
     -> constructs realistic counterfactual 3-choose-1 chip choice episodes where the
        observed player's chip `c_k` (given owned prefix `c_1..c_{k-1}`) is the positive
        label against 2 difficulty/quality-matched counterfactual offers.
  2) Pure public `ml/data/catalog_priors.json` empirical Hero x Chip distribution
     (47,977+ aggregated builds) -> allows anyone cloning the open repo to immediately
     train and reproduce the Phase 2 ONNX model offline with zero server access!
"""

from __future__ import annotations

import argparse
import gzip
import json
import random
from pathlib import Path
from typing import Any

from .schema import DEFAULT_PRIORS_PATH, PriorCatalog


def load_live_snapshots_jsonl(path: Path | str) -> list[dict[str, Any]]:
    p = Path(path)
    if not p.exists():
        return []
    opener = gzip.open if p.suffix.lower() == ".gz" else open
    with opener(p, "rt", encoding="utf-8") as fh:
        return [json.loads(line) for line in fh if line.strip()]


def build_episodes_from_live_snapshots(
    snapshots: list[dict[str, Any]],
    catalog: PriorCatalog,
    seed: int = 2026,
    max_episodes: int = 24000,
) -> list[dict[str, Any]]:
    """
    Convert anonymized live-room build snapshots into canonical 3-choose-1 DecisionFrame
    imitation episodes: {"frame": DecisionFrame, "target": int, "weight": float}.
    """
    rng = random.Random(seed)
    all_chip_ids = sorted(catalog.chips.keys())
    if len(all_chip_ids) < 6:
        return []

    by_quality: dict[int, list[int]] = {}
    for cid in all_chip_ids:
        q = int(catalog.chips[cid].get("quality") or 1)
        by_quality.setdefault(q, []).append(cid)

    episodes: list[dict[str, Any]] = []
    for snap in snapshots:
        hero_id = int(snap.get("heroId") or 0)
        chips = [int(c) for c in (snap.get("chips") or []) if int(c) in catalog.chips]
        if hero_id <= 0 or not chips:
            continue
        # Deduplicate while preserving order
        seen: set[int] = set()
        ordered: list[int] = []
        for c in chips:
            if c not in seen:
                seen.add(c)
                ordered.append(c)

        rnd = max(1, int(snap.get("round") or 4))
        arena_id = int(snap.get("arenaId") or 82016)
        diff = int(snap.get("difficulty") or 3)
        hp = int(snap.get("hp") or 10)
        max_hp = max(1, int(snap.get("maxHp") or 10))
        atk = int(snap.get("atk") or 2)
        defense = int(snap.get("def") or 2)
        gold = int(snap.get("gold") or 10)
        # Higher-round & nightmare builds get stronger imitation weight
        ep_weight = 1.0 + 0.15 * min(4, diff) + 0.05 * min(10, rnd)

        for step_idx, pos_chip in enumerate(ordered):
            owned_prefix = ordered[:step_idx]
            pos_q = int(catalog.chips[pos_chip].get("quality") or 1)
            # Sample 2 hard counterfactual negatives not already owned by this player
            same_q_pool = [c for c in by_quality.get(pos_q, all_chip_ids) if c not in seen]
            any_pool = [c for c in all_chip_ids if c not in seen]
            if len(any_pool) < 2:
                continue

            neg1 = rng.choice(same_q_pool) if same_q_pool else rng.choice(any_pool)
            neg2_pool = [c for c in any_pool if c != neg1]
            neg2 = rng.choice(neg2_pool)

            offers = [pos_chip, neg1, neg2]
            rng.shuffle(offers)
            target_idx = offers.index(pos_chip)

            actions = []
            for idx, cid in enumerate(offers):
                cm = catalog.chips[cid]
                actions.append(
                    {
                        "index": idx,
                        "type": "chip",
                        "itemId": cid,
                        "label": cm.get("name", f"筹码#{cid}"),
                        "quality": int(cm.get("quality") or 1),
                        "cost": 0,
                        "enabled": True,
                    }
                )

            est_round = max(1, min(rnd, 1 + step_idx * 2))
            frame = {
                "schemaVersion": 1,
                "kind": "ChipSelect",
                "modeId": 4,
                "arenaId": arena_id,
                "difficulty": diff,
                "round": est_round,
                "self": {
                    "heroId": hero_id,
                    "hp": hp,
                    "maxHp": max_hp,
                    "atk": atk,
                    "def": defense,
                    "gold": gold,
                    "rerollLeft": 1,
                    "handCount": 5,
                    "handLimit": 8,
                    "ownedChips": owned_prefix,
                },
                "actions": actions,
            }
            episodes.append({"frame": frame, "target": target_idx, "weight": round(ep_weight, 3)})
            if len(episodes) >= max_episodes:
                return episodes

    return episodes


def build_episodes_from_public_priors(
    catalog: PriorCatalog,
    num_episodes: int = 8000,
    seed: int = 2026,
) -> list[dict[str, Any]]:
    """
    Generate realistic empirical Hero x Chip training episodes directly from
    `ml/data/catalog_priors.json` so training works 100% standalone offline.
    """
    rng = random.Random(seed)
    all_chips = sorted(catalog.chips.keys())
    heroes = sorted(catalog.heroes.keys())
    if not all_chips or not heroes:
        return []

    # Precompute per-hero positive chip weights from real empirical heroChipPriors + archetype match
    hero_weights: dict[int, tuple[list[int], list[float]]] = {}
    for hid in heroes:
        hmask = int(catalog.heroes[hid].get("archetypeMask") or 0)
        cids: list[int] = []
        ws: list[float] = []
        for cid in all_chips:
            cm = catalog.chips[cid]
            aff = catalog.hero_chips.get((hid, cid))
            if aff:
                w = float(aff["pickRate"]) * 4.0 + max(0.0, float(aff["lift"]) - 0.8) * 0.6
            else:
                overlap = bin(int(cm.get("archetypeMask") or 0) & hmask).count("1")
                w = float(cm.get("globalPickRate") or 0.01) * 1.5 + 0.08 * overlap + 0.03 * int(cm.get("quality") or 1)
            cids.append(cid)
            ws.append(max(0.005, w))
        hero_weights[hid] = (cids, ws)

    episodes: list[dict[str, Any]] = []
    for _ in range(num_episodes):
        hid = rng.choice(heroes)
        cids, ws = hero_weights[hid]
        # Draw 3 distinct offered chips
        offers = rng.sample(all_chips, 3)
        # Compute empirical selection scores for each offered chip given random owned prefix
        owned_k = rng.randint(0, 4)
        owned = rng.sample(cids, owned_k) if owned_k > 0 else []
        owned_set = set(owned)
        owned_mask = 0
        for oc in owned:
            owned_mask |= int(catalog.chips[oc].get("archetypeMask") or 0)

        scores = []
        for cid in offers:
            idx_in_all = cids.index(cid)
            s = ws[idx_in_all]
            cm = catalog.chips[cid]
            if cid in owned_set:
                s *= 0.25
            else:
                syn = bin(int(cm.get("archetypeMask") or 0) & owned_mask).count("1")
                s *= (1.0 + 0.22 * syn)
            scores.append(s)

        # Sample chosen target proportionally (temperature-sharpened empirical imitation)
        best_idx = max(range(3), key=lambda i: scores[i])
        if rng.random() < 0.88:
            target = best_idx
        else:
            tot = sum(scores)
            r = rng.random() * tot
            acc = 0.0
            target = best_idx
            for i, sc in enumerate(scores):
                acc += sc
                if r <= acc:
                    target = i
                    break

        actions = [
            {
                "index": i,
                "type": "chip",
                "itemId": cid,
                "label": catalog.chips[cid].get("name", f"筹码#{cid}"),
                "quality": int(catalog.chips[cid].get("quality") or 1),
                "cost": 0,
                "enabled": True,
            }
            for i, cid in enumerate(offers)
        ]
        frame = {
            "schemaVersion": 1,
            "kind": "ChipSelect",
            "modeId": 4,
            "arenaId": 82016,
            "difficulty": rng.choice([2, 3, 4]),
            "round": rng.randint(1, 10),
            "self": {
                "heroId": hid,
                "hp": rng.randint(4, 12),
                "maxHp": 12,
                "atk": rng.randint(1, 5),
                "def": rng.randint(1, 5),
                "gold": rng.randint(0, 25),
                "rerollLeft": rng.randint(0, 2),
                "handCount": rng.randint(2, 7),
                "handLimit": 8,
                "ownedChips": owned,
            },
            "actions": actions,
        }
        episodes.append({"frame": frame, "target": target, "weight": 1.0})
    return episodes


def main() -> int:
    parser = argparse.ArgumentParser(description="Build anonymized Phase 2 imitation dataset JSONL.")
    parser.add_argument("--priors", type=Path, default=DEFAULT_PRIORS_PATH)
    parser.add_argument("--live-snapshots", type=Path, default=None, help="Optional anonymized live_snapshots.jsonl")
    parser.add_argument("--prior-episodes", type=int, default=6000)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()

    catalog = PriorCatalog.load(args.priors)
    episodes: list[dict[str, Any]] = []

    if args.live_snapshots and args.live_snapshots.exists():
        snaps = load_live_snapshots_jsonl(args.live_snapshots)
        live_eps = build_episodes_from_live_snapshots(snaps, catalog)
        print(f"[dataset] Extracted {len(live_eps)} real live-room episodes from {len(snaps)} anonymized snapshots.")
        episodes.extend(live_eps)

    if args.prior_episodes > 0:
        prior_eps = build_episodes_from_public_priors(catalog, num_episodes=args.prior_episodes)
        print(f"[dataset] Generated {len(prior_eps)} empirical-prior episodes.")
        episodes.extend(prior_eps)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open("w", encoding="utf-8") as fh:
        for ep in episodes:
            fh.write(json.dumps(ep, ensure_ascii=False) + "\n")
    print(f"[dataset] Wrote {len(episodes)} total anonymized episodes -> {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
