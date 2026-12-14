"""
Canonical feature schema & tensor encoder shared between Phase 1 C# DecisionFrame
and Phase 2 Entity-Attention Pointer Network (NumPy training + ONNX Runtime inference).

Tensor contract for ONNX model:
  Inputs:
    state_feat  : float32 [1, STATE_DIM]       (STATE_DIM = 32)
    action_feats: float32 [1, MAX_ACTIONS, ACT_DIM]  (ACT_DIM = 28)
    action_mask : float32 [1, MAX_ACTIONS]     (1.0 = valid legal action, 0.0 = padding/disabled)
  Output:
    logits      : float32 [1, MAX_ACTIONS]     (raw pointer scores; masked entries set to -1e4)
"""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import numpy as np

STATE_DIM = 32
ACT_DIM = 28
MAX_ACTIONS = 12

DEFAULT_PRIORS_PATH = Path(__file__).resolve().parent.parent / "data" / "catalog_priors.json"

KIND_TO_INDEX = {
    "ChipSelect": 0,
    "ShopBuy": 1,
    "FightChallenge": 2,
    "FightCard": 3,
    "FightDefendDodge": 4,
    "MoveDice": 5,
}

ACTION_TYPE_TO_INDEX = {
    "chip": 0,
    "reroll": 1,
    "buy_card": 2,
    "skip_shop": 3,
    "challenge": 4,
    "skip_challenge": 5,
    "play_card": 6,
    "finish_cards": 7,
    "defend": 8,
    "dodge": 9,
    "dice": 10,
}


class PriorCatalog:
    """Loaded anonymized empirical catalog (from tools/sync_priors_from_api.py)."""

    def __init__(self, data: dict[str, Any]):
        self.raw = data
        self.heroes: dict[int, dict[str, Any]] = {int(k): v for k, v in (data.get("heroes") or {}).items()}
        self.chips: dict[int, dict[str, Any]] = {int(k): v for k, v in (data.get("chips") or {}).items()}
        self.cards: dict[int, dict[str, Any]] = {int(k): v for k, v in (data.get("cards") or {}).items()}
        self.hero_chips: dict[tuple[int, int], dict[str, float]] = {}
        for hkey, cmap in (data.get("heroChipPriors") or {}).items():
            hid = int(hkey)
            for ckey, aff in (cmap or {}).items():
                self.hero_chips[(hid, int(ckey))] = aff

    @classmethod
    def load(cls, path: Path | str | None = None) -> "PriorCatalog":
        p = Path(path) if path else DEFAULT_PRIORS_PATH
        if not p.exists():
            return cls({})
        return cls(json.loads(p.read_text(encoding="utf-8")))

    def hero_name(self, hero_id: int) -> str:
        return self.heroes.get(hero_id, {}).get("name", f"角色#{hero_id}")

    def chip_name(self, chip_id: int) -> str:
        return self.chips.get(chip_id, {}).get("name", f"筹码#{chip_id}")

    def card_name(self, card_id: int) -> str:
        return self.cards.get(card_id, {}).get("name", f"卡牌#{card_id}")


def _mask_to_bits10(mask: int) -> list[float]:
    return [1.0 if (mask & (1 << b)) else 0.0 for b in range(10)]


def _popcount(v: int) -> int:
    return bin(v & 0x3FF).count("1")


def encode_decision_frame(
    frame: dict[str, Any],
    catalog: PriorCatalog,
    max_actions: int = MAX_ACTIONS,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Encode a DecisionFrame dict into (state_feat[1, 32], action_feats[1, K, 28], action_mask[1, K]).
    """
    kind_str = str(frame.get("kind") or "ChipSelect")
    kind_idx = KIND_TO_INDEX.get(kind_str, 0)
    rnd = max(0, int(frame.get("round") or 0))
    diff = max(0, int(frame.get("difficulty") or 0))
    self_d = frame.get("self") or {}

    hero_id = int(self_d.get("heroId") or 0)
    hp = float(self_d.get("hp") or 0)
    max_hp = max(1.0, float(self_d.get("maxHp") or 10))
    atk = float(self_d.get("atk") or 0)
    defense = float(self_d.get("def") or 0)
    gold = float(self_d.get("gold") or 0)
    reroll_left = float(self_d.get("rerollLeft") or 0)
    hand_cnt = float(self_d.get("handCount") or 0)
    hand_lim = max(1.0, float(self_d.get("handLimit") or 8))
    owned_chips = [int(x) for x in (self_d.get("ownedChips") or []) if int(x) > 0]
    owned_set = set(owned_chips)

    hero_meta = catalog.heroes.get(hero_id, {})
    hero_mask = int(hero_meta.get("archetypeMask") or 5)
    hero_wr = float(hero_meta.get("winRate") or 0.90)
    hero_pr = float(hero_meta.get("pickRate") or 0.02)

    owned_arch_counts = [0.0] * 10
    for cid in owned_chips:
        cm = int(catalog.chips.get(cid, {}).get("archetypeMask") or 0)
        for b in range(10):
            if cm & (1 << b):
                owned_arch_counts[b] += 1.0
    owned_arch_norm = [min(1.0, c / 3.0) for c in owned_arch_counts]

    state = np.zeros((1, STATE_DIM), dtype=np.float32)
    # 0..11: global scalars
    state[0, 0] = min(1.5, rnd / 12.0)
    state[0, 1] = min(1.0, hp / max_hp)
    state[0, 2] = min(2.0, atk / 10.0)
    state[0, 3] = min(2.0, defense / 10.0)
    state[0, 4] = min(2.0, gold / 30.0)
    state[0, 5] = min(1.0, reroll_left / 3.0)
    state[0, 6] = min(1.0, hand_cnt / hand_lim)
    state[0, 7] = min(1.5, len(owned_chips) / 6.0)
    state[0, 8] = hero_wr
    state[0, 9] = min(1.0, hero_pr * 5.0)
    state[0, 10] = float(kind_idx) / 5.0
    state[0, 11] = min(1.0, diff / 4.0)
    # 12..21: hero archetype bits (10)
    state[0, 12:22] = _mask_to_bits10(hero_mask)
    # 22..31: owned chips archetype distribution (10)
    state[0, 22:32] = owned_arch_norm

    actions = frame.get("actions") or []
    act_feats = np.zeros((1, max_actions, ACT_DIM), dtype=np.float32)
    act_mask = np.zeros((1, max_actions), dtype=np.float32)

    for slot_i, act in enumerate(actions[:max_actions]):
        enabled = bool(act.get("enabled", True))
        act_mask[0, slot_i] = 1.0 if enabled else 0.0

        atype = str(act.get("type") or "chip")
        item_id = int(act.get("itemId") or 0)
        cost = float(act.get("cost") or 0)
        quality = int(act.get("quality") or 0)

        chip_meta = catalog.chips.get(item_id, {}) if atype == "chip" else {}
        card_meta = catalog.cards.get(item_id, {}) if atype in ("buy_card", "play_card") else {}

        if atype == "chip":
            q = quality if quality > 0 else int(chip_meta.get("quality") or 1)
            cmask = int(chip_meta.get("archetypeMask") or 0)
            g_pr = float(chip_meta.get("globalPickRate") or 0.02)
            aff = catalog.hero_chips.get((hero_id, item_id))
            h_pr = float(aff["pickRate"]) if aff else 0.0
            h_lift = float(aff["lift"]) if aff else 1.0
            has_aff = 1.0 if aff else 0.0
            overlap = float(_popcount(cmask & hero_mask)) / 3.0
            syn = sum(owned_arch_counts[b] for b in range(10) if (cmask & (1 << b))) / 4.0
            is_dup = 1.0 if item_id in owned_set else 0.0
            base_val = 0.25 * q + g_pr * 2.5
        elif atype in ("buy_card", "play_card"):
            q = 2
            cmask = 0
            role = int(card_meta.get("role") or 0)
            if role == 1:
                cmask = 1 << 0
            elif role == 2:
                cmask = 1 << 1
            elif role == 3:
                cmask = 1 << 2
            elif role == 6:
                cmask = 1 << 3
            g_pr = float(card_meta.get("baseValue") or 0.55)
            h_pr = g_pr
            h_lift = 1.0
            has_aff = 0.0
            overlap = float(_popcount(cmask & hero_mask)) / 2.0
            syn = 0.0
            is_dup = 0.0
            base_val = g_pr
        else:
            q = 0
            cmask = 0
            g_pr = 0.0
            h_pr = 0.0
            h_lift = 1.0
            has_aff = 0.0
            overlap = 0.0
            syn = 0.0
            is_dup = 0.0
            base_val = 0.45

        f = act_feats[0, slot_i]
        # 0..3: quality one-hot (Blue=1, Purple=2, Gold=3, Red/Other=4)
        if 1 <= q <= 4:
            f[q - 1] = 1.0
        # 4..12: empirical & synergy features
        f[4] = min(1.5, g_pr * 3.0)
        f[5] = min(1.5, h_pr * 3.0)
        f[6] = min(2.0, math.log1p(max(0.0, h_lift)))
        f[7] = has_aff
        f[8] = min(1.5, overlap)
        f[9] = min(1.5, syn)
        f[10] = is_dup
        f[11] = min(1.5, cost / 10.0)
        f[12] = min(2.0, base_val)
        # 13..17: action type indicators
        f[13] = 1.0 if atype == "chip" else 0.0
        f[14] = 1.0 if atype == "reroll" else 0.0
        f[15] = 1.0 if atype in ("buy_card", "play_card") else 0.0
        f[16] = 1.0 if atype in ("skip_shop", "skip_challenge", "finish_cards") else 0.0
        f[17] = 1.0 if atype in ("defend", "dodge", "dice", "challenge") else 0.0
        # 18..27: 10-bit archetype vector
        f[18:28] = _mask_to_bits10(cmask)

    return state, act_feats, act_mask
