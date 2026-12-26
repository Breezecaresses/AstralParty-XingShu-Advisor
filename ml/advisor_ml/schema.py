"""
Canonical feature schema & tensor encoder shared between Phase 1 C# DecisionFrame,
the headless 82016 offline simulator, and Phase 2 Entity-Attention Pointer Networks.

Supports BOTH:
  - v1 (legacy 32/28/12, policy-only): encode_decision_frame()
  - v2 (unified 80/58/16, all 9 DecisionKinds + 16 ActionTypes + Seat 1-2 Support /
      Seat 3-4 DPS role-awareness + exact combat/star/mark/PVE/boss-intercept):
      encode_decision_frame_v2()
"""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any

import numpy as np

# ---------------- v1 constants (preserved for backwards compatibility) ----------------
STATE_DIM = 32
ACT_DIM = 28
MAX_ACTIONS = 12

# ---------------- v2 constants (unified 9-kind Role-Aware Actor-Critic RL) ----------------
STATE_DIM_V2 = 80
ACT_DIM_V2 = 58
MAX_ACTIONS_V2 = 16

DEFAULT_PRIORS_PATH = Path(__file__).resolve().parent.parent / "data" / "catalog_priors.json"

# Canonical role pools (Seats 1-2 = Support, Seats 3-4 = DPS/Carry)
SUPPORT_HERO_IDS: frozenset[int] = frozenset({
    101, 102, 103, 107, 108, 112, 114, 123, 124, 126, 127, 301, 302, 303, 304, 305, 308
})
DPS_HERO_IDS: frozenset[int] = frozenset({
    104, 105, 106, 109, 110, 111, 113, 115, 116, 117, 118, 119, 120, 121, 122, 125, 128, 129, 130, 306, 307
})

# High-value chips by team role (empirically calibrated from Crazy D3 data + 82016 pool)
SUPPORT_PREFERRED_CHIPS: frozenset[int] = frozenset({
    50008, 50009, 50016, 50017, 50019, 50020, 50022, 50025, 50026, 50034,
    50035, 50036, 50040, 50041, 50042, 50082, 50083, 50086, 50092, 50093,
    50098, 50101,
})
DPS_PREFERRED_CHIPS: frozenset[int] = frozenset({
    50002, 50003, 50011, 50025, 50030, 50043, 50044, 50045, 50047, 50048,
    50052, 50083, 50085, 50089, 50090, 50091, 50092, 50098, 50099, 50100,
})

KIND_TO_INDEX = {
    "ChipSelect": 0,
    "ShopBuy": 1,
    "FightChallenge": 2,
    "FightCard": 3,
    "FightDefendDodge": 4,
    "MoveDice": 5,
}

KIND_TO_INDEX_V2 = {
    "ChipSelect": 0,
    "ShopBuy": 1,
    "FightChallenge": 2,
    "FightCard": 3,
    "FightDefendDodge": 4,
    "MoveDice": 5,
    "TargetSelect": 6,
    "ForkRoute": 7,
    "FillingStation": 8,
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

ACTION_TYPE_TO_INDEX_V2 = {
    "chip": 0,
    "pick_chip": 0,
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
    "target_monster": 11,
    "target_ally": 12,
    "fork_landing": 13,
    "stop_upgrade": 14,
    "continue_move": 15,
}

# Bit masks matching C# TargetSelectScorer & MoveRouteScorer
FLAG_TARGET_CAN_COUNTER = 0x10000
FLAG_TARGET_ALREADY_MARKED = 0x20000
FLAG_TARGET_THREATENS_LOW_HP_ALLY = 0x40000
FLAG_TARGET_IS_MISSION = 0x80000

FLAG_TILE_HAS_MONSTER = 1 << 0
FLAG_TILE_HAS_HAZARD = 1 << 1
FLAG_TILE_HAS_ALLY = 1 << 2
FLAG_TILE_STOPPABLE = 1 << 3
FLAG_TILE_PASS_STOP = 1 << 4
FLAG_TILE_PASS_MONSTER = 1 << 5
FLAG_TILE_PASS_HAZARD = 1 << 6
FLAG_TILE_PASS_BOSS = 1 << 7
FLAG_TILE_PASS_MISSION = 1 << 8
FLAG_TILE_CLOSER_BOSS = 1 << 9
FLAG_TILE_CLOSER_MISSION = 1 << 10
FLAG_TILE_PASS_SHOP = 1 << 11


def resolve_team_role(self_d: dict[str, Any]) -> str:
    """
    Determines team role ('support' for Seats 1-2, 'dps' for Seats 3-4).
    Falls back cleanly to heroId role pool when seatIndex/teamRole is absent.
    """
    explicit = str(self_d.get("teamRole") or "").strip().lower()
    if explicit in ("support", "dps"):
        return explicit
    seat = self_d.get("seatIndex")
    if seat is not None:
        try:
            return "support" if int(seat) < 2 else "dps"
        except (TypeError, ValueError):
            pass
    hero_id = int(self_d.get("heroId") or 0)
    if hero_id in SUPPORT_HERO_IDS:
        return "support"
    return "dps"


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


def _exact_combat_stats(
    hp: int,
    self_def: int,
    opp_atk: int,
    rev_die: int,
    moses_zero: bool,
    moses_stacks: int,
    dodge_avail: bool,
    bonus_dmg: int = 0,
) -> tuple[float, float, float, float]:
    """Exact discrete 1d6 defend & dodge (surv, exp_dmg) honoring Moses 1250201 & 1251201."""
    eff_hp = max(1, hp)
    if moses_zero:
        a_vals = [0]
    elif 1 <= rev_die <= 6:
        a_vals = [rev_die]
    else:
        a_vals = [1, 2, 3, 4, 5, 6]

    min_ddg = min(6, 1 + max(0, moses_stacks))
    def_alive = 0
    def_dmg_sum = 0.0
    ddg_alive = 0
    ddg_dmg_sum = 0.0
    total = 0

    for a in a_vals:
        atk_tot = opp_atk + a
        for d in range(1, 7):
            total += 1
            dmg_def = max(1, atk_tot - (self_def + d)) + max(0, bonus_dmg)
            def_dmg_sum += dmg_def
            if dmg_def < eff_hp:
                def_alive += 1

            eff_d = max(d, min_ddg)
            dodged = dodge_avail and (eff_d > a or eff_d == 6)
            dmg_ddg = 0 if dodged else (max(1, atk_tot) + max(0, bonus_dmg))
            ddg_dmg_sum += dmg_ddg
            if dmg_ddg < eff_hp:
                ddg_alive += 1

    inv = 1.0 / max(1, total)
    return (def_alive * inv, def_dmg_sum * inv, ddg_alive * inv, ddg_dmg_sum * inv)


def _exact_attack_ko(
    self_atk: int,
    opp_def: int,
    opp_hp: int,
    moses_zero: bool,
    bonus_dmg: int = 0,
) -> tuple[float, float]:
    """Exact 1d6 attack KO probability & expected damage."""
    d_vals = [0] if moses_zero else [1, 2, 3, 4, 5, 6]
    ko = 0
    dmg_sum = 0.0
    total = 0
    hp = max(1, opp_hp)
    for a in range(1, 7):
        for d in d_vals:
            total += 1
            dmg = max(1, (self_atk + a) - (opp_def + d)) + max(0, bonus_dmg)
            dmg_sum += dmg
            if dmg >= hp:
                ko += 1
    inv = 1.0 / max(1, total)
    return (ko * inv, dmg_sum * inv)


def encode_decision_frame(
    frame: dict[str, Any],
    catalog: PriorCatalog,
    max_actions: int = MAX_ACTIONS,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Legacy v1 encoder: (state_feat[1, 32], action_feats[1, K, 28], action_mask[1, K]).
    Preserved intact for v1 ONNX models and backward-compatibility tests.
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
    owned_chips = [int(x) for x in (self_d.get("ownedChips") or self_d.get("relics") or []) if int(x) > 0]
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
    state[0, 12:22] = _mask_to_bits10(hero_mask)
    state[0, 22:32] = owned_arch_norm

    actions = frame.get("actions") or []
    act_feats = np.zeros((1, max_actions, ACT_DIM), dtype=np.float32)
    act_mask = np.zeros((1, max_actions), dtype=np.float32)

    for slot_i, act in enumerate(actions[:max_actions]):
        enabled = bool(act.get("enabled", act.get("en", True)))
        act_mask[0, slot_i] = 1.0 if enabled else 0.0

        atype = str(act.get("type") or act.get("t") or "chip")
        if atype == "pick_chip":
            atype = "chip"
        item_id = int(act.get("itemId") or act.get("id") or 0)
        cost = float(act.get("cost") or act.get("c") or 0)
        quality = int(act.get("quality") or act.get("q") or 0)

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
        if 1 <= q <= 4:
            f[q - 1] = 1.0
        f[4] = min(1.5, g_pr * 3.0)
        f[5] = min(1.5, h_pr * 3.0)
        f[6] = min(2.0, math.log1p(max(0.0, h_lift)))
        f[7] = has_aff
        f[8] = min(1.5, overlap)
        f[9] = min(1.5, syn)
        f[10] = is_dup
        f[11] = min(1.5, cost / 10.0)
        f[12] = min(2.0, base_val)
        f[13] = 1.0 if atype == "chip" else 0.0
        f[14] = 1.0 if atype == "reroll" else 0.0
        f[15] = 1.0 if atype in ("buy_card", "play_card") else 0.0
        f[16] = 1.0 if atype in ("skip_shop", "skip_challenge", "finish_cards") else 0.0
        f[17] = 1.0 if atype in ("defend", "dodge", "dice", "challenge") else 0.0
        f[18:28] = _mask_to_bits10(cmask)

    return state, act_feats, act_mask


def encode_decision_frame_v2(
    frame: dict[str, Any],
    catalog: PriorCatalog,
    max_actions: int = MAX_ACTIONS_V2,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Unified v2 Role-Aware Multi-Decision Tensor Encoder:
      state_feat   : float32 [1, 80]
      action_feats : float32 [1, K, 58]
      action_mask  : float32 [1, K]
    Covers ALL 9 DecisionKinds, ALL 16 distinct ActionTypes, Seat 1-2 Support vs Seat 3-4 DPS
    role features, Boss/Mission intercept signals, anti-suicide counter risk, star-up economy,
    and Moses zero-dice/stacks exact combat math.
    """
    kind_str = str(frame.get("kind") or "ChipSelect")
    kind_idx = KIND_TO_INDEX_V2.get(kind_str, 0)
    rnd = max(0, int(frame.get("round") or 0))
    diff = max(0, int(frame.get("difficulty") or 0))
    self_d = frame.get("self") or {}
    fight = frame.get("fight") or {}
    pve = frame.get("pve") or {}

    hero_id = int(self_d.get("heroId") or 0)
    team_role = resolve_team_role(self_d)
    is_support = 1.0 if team_role == "support" else 0.0
    is_dps = 1.0 if team_role == "dps" else 0.0

    hp = int(self_d.get("hp") or 1)
    max_hp = max(1, int(self_d.get("maxHp") or 10))
    atk = int(self_d.get("atk") or 1)
    defense = int(self_d.get("def") or 0)
    gold = int(self_d.get("gold") or 0)
    level = int(self_d.get("level") or 0)
    next_star = int(self_d.get("nextStarGold") or (15 if level == 0 else (20 if level == 1 else (25 if level == 2 else 0))))
    is_pve = 1.0 if bool(self_d.get("isPveMode", True)) else 0.0
    team_avg_lv = float(self_d.get("teamAvgLevel") or level)
    team_low_hp = float(self_d.get("teamLowHpCount") or 0)
    team_shortfall = float(self_d.get("teamStarShortfallCount") or 0)
    dps_avg_star = float(self_d.get("dpsAvgLevel") or team_avg_lv)
    dps_max_shortfall = float(self_d.get("dpsMaxStarShortfall") or 0.0)
    moses_stacks = int(self_d.get("mosesPassiveStacks") or 0)
    extra_move = float(self_d.get("extraMove") or 0)
    skill_cd = float(self_d.get("skillCd") or 0)
    reroll_left = float(self_d.get("rerollLeft") or 0)
    hand_cnt = int(self_d.get("handCount") or 0)
    hand_lim = max(1, int(self_d.get("handLimit") or 8))
    owned_chips = [int(x) for x in (self_d.get("ownedChips") or self_d.get("relics") or []) if int(x) > 0]
    owned_set = set(owned_chips)

    can_upgrade_now = 1.0 if (level < 3 and next_star > 0 and gold >= next_star) else 0.0
    gold_shortfall = max(0, next_star - gold) if level < 3 else 0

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

    state = np.zeros((1, STATE_DIM_V2), dtype=np.float32)
    # 0..8: 9-kind one-hot
    if 0 <= kind_idx < 9:
        state[0, kind_idx] = 1.0
    # 9..25: self & economy scalars
    state[0, 9] = min(1.5, rnd / 18.0)
    state[0, 10] = min(1.0, max(0.0, hp / float(max_hp)))
    state[0, 11] = min(2.0, atk / 12.0)
    state[0, 12] = min(2.0, defense / 12.0)
    state[0, 13] = min(2.0, gold / 30.0)
    state[0, 14] = min(1.0, level / 3.0)
    state[0, 15] = min(1.5, next_star / 25.0)
    state[0, 16] = can_upgrade_now
    state[0, 17] = min(1.5, gold_shortfall / 25.0)
    state[0, 18] = min(1.0, hand_cnt / float(hand_lim))
    state[0, 19] = min(1.0, reroll_left / 3.0)
    state[0, 20] = min(1.5, len(owned_chips) / 8.0)
    state[0, 21] = min(1.5, extra_move / 4.0)
    state[0, 22] = min(1.0, skill_cd / 4.0)
    state[0, 23] = min(1.0, diff / 3.0)
    state[0, 24] = is_pve
    state[0, 25] = min(1.0, moses_stacks / 3.0)
    # 26..30: team & hero priors
    state[0, 26] = min(1.0, team_avg_lv / 3.0)
    state[0, 27] = min(1.0, team_low_hp / 3.0)
    state[0, 28] = min(1.0, team_shortfall / 3.0)
    state[0, 29] = hero_wr
    state[0, 30] = min(1.0, hero_pr * 5.0)

    # 31..44: 14-dim fight context
    has_fight = bool(fight)
    opp_hp = int(fight.get("oppHp") or 0)
    opp_max_hp = max(1, int(fight.get("oppMaxHp") or max(1, opp_hp)))
    opp_atk_max = int(fight.get("oppAtkMax") or 0)
    opp_def_max = int(fight.get("oppDefMax") or 0)
    self_atk_max = int(fight.get("selfAtkMax") or atk)
    self_def_min = int(fight.get("selfDefMin") or defense)
    rev_die = int(fight.get("revealedDie") or fight.get("atkDie") or 0)
    moses_zero = bool(fight.get("mosesZeroMark", False))
    dodge_avail = bool(fight.get("dodgeAvail", False))
    can_counter = bool(fight.get("canCounter", False))
    can_skip = bool(fight.get("canSkip", True))
    bonus_dmg = int(fight.get("bonusDmg") or 0)
    is_boss_target = bool(fight.get("isBossTarget", False))

    if has_fight:
        state[0, 31] = 1.0
        state[0, 32] = 1.0 if bool(fight.get("isAttacker", False)) else 0.0
        state[0, 33] = 1.0 if bool(fight.get("isMonster", True)) else 0.0
        state[0, 34] = 1.0 if can_counter else 0.0
        state[0, 35] = 1.0 if dodge_avail else 0.0
        state[0, 36] = 1.0 if can_skip else 0.0
        state[0, 37] = 1.0 if moses_zero else 0.0
        state[0, 38] = min(2.0, opp_hp / 50.0)
        state[0, 39] = min(1.0, opp_hp / float(opp_max_hp))
        state[0, 40] = min(2.0, opp_atk_max / 12.0)
        state[0, 41] = min(2.0, opp_def_max / 10.0)
        state[0, 42] = min(2.0, self_atk_max / 12.0)
        state[0, 43] = min(2.0, self_def_min / 10.0)
        state[0, 44] = rev_die / 6.0

    # 45..51: 7-dim PVE 82016 progress context
    prog = float(pve.get("progress") or rnd)
    prog_lim = max(1.0, float(pve.get("progressLimit") or (18 if diff <= 1 else 17)))
    rounds_left = max(0.0, prog_lim - prog)
    boss_rev = bool(pve.get("bossRevealed", False))
    boss_hp_ratio = min(1.0, max(0.0, float(pve.get("bossHpRatio", 1.0))))
    boss_dist = float(pve.get("selfBossDist", 12.0))
    team_deaths = float(pve.get("teamDeaths", 0.0))

    state[0, 45] = min(1.2, prog / prog_lim)
    state[0, 46] = max(0.0, rounds_left / prog_lim)
    state[0, 47] = min(1.0, float(pve.get("clues") or 0) / 5.0)
    state[0, 48] = 1.0 if boss_rev else 0.0
    state[0, 49] = boss_hp_ratio
    state[0, 50] = min(1.0, float(pve.get("missionsDone") or 0) / 4.0)
    state[0, 51] = min(1.5, float(pve.get("aliveMonsters") or 0) / 8.0)

    # 52..61: hero archetype bits; 62..71: owned chip archetype distribution
    state[0, 52:62] = _mask_to_bits10(hero_mask)
    state[0, 62:72] = owned_arch_norm

    # 72..79: 8-dim Team-Role (1-2 Support / 3-4 DPS) & Stability Race Context
    urgent_boss = 1.0 if (boss_rev and (rounds_left <= 4.0 or boss_hp_ratio <= 0.35)) else 0.0
    state[0, 72] = is_support
    state[0, 73] = is_dps
    state[0, 74] = min(1.0, dps_avg_star / 3.0)
    state[0, 75] = min(1.0, dps_max_shortfall / 20.0)
    state[0, 76] = min(1.5, rounds_left / 10.0)
    state[0, 77] = urgent_boss
    state[0, 78] = 1.0 / (1.0 + 0.25 * max(0.0, boss_dist)) if boss_rev else 0.0
    state[0, 79] = min(1.0, team_deaths / 4.0)

    # Precompute exact combat expectations once per frame when in fight
    def_surv, def_dmg, ddg_surv, ddg_dmg = (0.5, 0.0, 0.5, 0.0)
    atk_ko, atk_dmg = (0.0, 0.0)
    flat_red = max(0, int(fight.get("flatRed") or 0))
    eff_hp = max(1, hp + flat_red)
    if has_fight:
        def_surv, def_dmg, ddg_surv, ddg_dmg = _exact_combat_stats(
            eff_hp, self_def_min, opp_atk_max, rev_die, moses_zero, moses_stacks, dodge_avail, bonus_dmg
        )
        atk_ko, atk_dmg = _exact_attack_ko(self_atk_max, opp_def_max, max(1, opp_hp), moses_zero, bonus_dmg)

    actions = frame.get("actions") or []
    act_feats = np.zeros((1, max_actions, ACT_DIM_V2), dtype=np.float32)
    act_mask = np.zeros((1, max_actions), dtype=np.float32)

    for slot_i, act in enumerate(actions[:max_actions]):
        enabled = bool(act.get("enabled", act.get("en", True)))
        act_mask[0, slot_i] = 1.0 if enabled else 0.0

        atype = str(act.get("type") or act.get("t") or "chip")
        if atype == "pick_chip":
            atype = "chip"
        atype_idx = ACTION_TYPE_TO_INDEX_V2.get(atype, 0)
        item_id = int(act.get("itemId") or act.get("id") or 0)
        cost = int(act.get("cost") or act.get("c") or 0)
        quality = int(act.get("quality") or act.get("q") or 0)
        a1 = int(act.get("a1") or 0)
        a2 = int(act.get("a2") or 0)
        a3 = int(act.get("a3") or 0)
        f1 = float(act.get("f1") or 0.0)
        f2 = float(act.get("f2") or 0.0)
        f3 = float(act.get("f3") or 0.0)

        chip_meta = catalog.chips.get(item_id, {}) if atype == "chip" else {}
        card_meta = catalog.cards.get(item_id, {}) if atype in ("buy_card", "play_card") else {}

        q = quality
        cmask = 0
        g_pr = 0.0
        h_pr = 0.0
        h_lift = 1.0
        has_aff = 0.0
        overlap = 0.0
        syn = 0.0
        is_dup = 0.0
        base_val = 0.45
        role_aff = 0.0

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
            base_val = 0.28 * q + g_pr * 2.5
            if is_support > 0.5:
                role_aff = 1.0 if item_id in SUPPORT_PREFERRED_CHIPS else (0.35 if q >= 2 else 0.0)
            else:
                role_aff = 1.0 if item_id in DPS_PREFERRED_CHIPS else (0.35 if q >= 2 else 0.0)
        elif atype in ("buy_card", "play_card"):
            q = 2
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
            overlap = float(_popcount(cmask & hero_mask)) / 2.0
            base_val = g_pr
            if is_support > 0.5:
                role_aff = 1.0 if role in (2, 3, 6) else (0.6 if role == 4 else 0.35)
            else:
                role_aff = 1.0 if role in (1, 4, 6) else (0.65 if role == 2 else 0.3)

        f = act_feats[0, slot_i]
        # 0..15: exact 16-action-type one-hot
        if 0 <= atype_idx < 16:
            f[atype_idx] = 1.0
        # 16..19: quality 1..4 one-hot
        if 1 <= q <= 4:
            f[15 + q] = 1.0
        # 20..29: priors & economy
        f[20] = min(1.5, g_pr * 3.0)
        f[21] = min(1.5, h_pr * 3.0)
        f[22] = min(2.0, math.log1p(max(0.0, h_lift)))
        f[23] = has_aff
        f[24] = min(1.5, overlap)
        f[25] = min(1.5, syn)
        f[26] = is_dup
        f[27] = min(1.5, cost / 12.0)
        f[28] = min(2.0, base_val)
        f[29] = 1.0 if (atype == "buy_card" and cost == 0) else 0.0

        # 30..41: 12 kind-specific mechanics features
        breaks_star = 1.0 if (atype == "buy_card" and level < 3 and next_star > 0 and gold >= next_star and cost > 0 and gold - cost < next_star) else 0.0
        surplus_after = max(-1.0, min(1.0, (gold - cost - next_star) / 15.0)) if atype == "buy_card" else 0.0
        f[30] = breaks_star
        f[31] = surplus_after

        boss_intercept = 0.0
        mission_signal = 0.0
        counter_death_risk = 0.0
        star_delay_pen = 0.0
        boss_burst_bonus = 0.0

        if atype == "defend":
            f[32] = def_surv
            f[33] = min(2.0, def_dmg / float(max(1, hp)))
            counter_death_risk = 1.0 - def_surv
        elif atype == "dodge":
            f[32] = ddg_surv if dodge_avail else 0.0
            f[33] = min(2.0, ddg_dmg / float(max(1, hp)))
            counter_death_risk = 1.0 - (ddg_surv if dodge_avail else 0.0)
        elif atype == "challenge":
            best_c_surv = 1.0 if (not can_counter or moses_zero) else max(def_surv, ddg_surv)
            f[32] = best_c_surv
            f[33] = min(2.0, atk_dmg / float(max(1, opp_hp)))
            f[34] = atk_ko
            counter_death_risk = (1.0 - best_c_surv) * (1.0 - atk_ko)
            if is_boss_target or item_id == 1067:
                boss_intercept = 1.0 if boss_rev else 0.65
            if (a3 & FLAG_TARGET_IS_MISSION) != 0:
                mission_signal = 1.0
        elif atype == "skip_challenge":
            f[32] = 1.0
            f[33] = 0.0
            f[34] = 0.0
            if kind_str == "TargetSelect":
                # MonsterPursuit safe exit signal for low-HP / Support heroes
                role_aff = 1.0 if ((is_support > 0.5 and hp <= max(9, int(max_hp * 0.72))) or hp <= 5) else 0.15
        elif atype == "play_card":
            avg_b = 0.5 * (a1 + a2)
            if bool(fight.get("isAttacker", False)):
                ko2, dmg2 = _exact_attack_ko(int(self_atk_max + avg_b), opp_def_max, max(1, opp_hp), moses_zero, bonus_dmg)
                f[32] = 1.0
                f[33] = min(2.0, (dmg2 - atk_dmg) / float(max(1, opp_hp)))
                f[34] = max(0.0, ko2 - atk_ko)
                if item_id == 10008 and can_counter and not moses_zero:
                    role_aff = 1.0  # 暗影突袭 counter-suppression!
                if is_boss_target or opp_hp >= 35:
                    boss_burst_bonus = min(2.0, max(0.0, dmg2 - atk_dmg) / 6.0)
                    boss_intercept = 1.0 if boss_rev else 0.4
            else:
                s2, d2, _, _ = _exact_combat_stats(eff_hp, int(self_def_min + avg_b), opp_atk_max, rev_die, moses_zero, moses_stacks, dodge_avail, bonus_dmg)
                f[32] = max(0.0, s2 - def_surv)
                f[33] = max(0.0, (def_dmg - d2) / float(max(1, hp)))
                counter_death_risk = 1.0 - s2
        elif atype == "finish_cards":
            f[32] = 1.0 if (atk_ko >= 0.99 or (not bool(fight.get("isAttacker", False)) and def_surv >= 0.99)) else 0.3
            f[34] = atk_ko
            if bool(fight.get("isAttacker", False)) and (is_boss_target or opp_hp >= 35) and atk_ko < 0.99:
                boss_burst_bonus = -0.8
        elif atype in ("target_monster", "target_ally"):
            t_hp = max(1, a1)
            t_max = max(1, a2)
            t_atk = a3 & 0xFF
            t_def = (a3 >> 8) & 0xFF
            f[32] = 1.0 - min(1.0, t_hp / float(t_max))
            f[33] = min(2.0, t_atk / 10.0)
            f[34] = 1.0 if (atk + 4 - t_def >= t_hp) else min(1.0, (atk + 3.5) / float(t_hp))
            f[35] = 1.0 if (a3 & FLAG_TARGET_ALREADY_MARKED) else 0.0
            f[36] = 1.0 if (a3 & FLAG_TARGET_THREATENS_LOW_HP_ALLY) else 0.0
            f[37] = 1.0 if (item_id == 1067 or q == 2) else (0.6 if q == 3 else 0.1)
            if item_id == 1067:
                boss_intercept = 1.0 if boss_rev else 0.65
            if (a3 & FLAG_TARGET_IS_MISSION) != 0:
                mission_signal = 1.0
            if (a3 & FLAG_TARGET_CAN_COUNTER) != 0:
                counter_death_risk = 1.0 if (t_atk + 5 - defense >= hp) else 0.45
        elif atype in ("fork_landing", "dice"):
            tile_type = a2
            is_star_tile = 1.0 if tile_type in (1, 2) else 0.0
            is_shop_relic = 1.0 if tile_type in (22, 24) else 0.0
            has_mon = 1.0 if (a3 & (FLAG_TILE_HAS_MONSTER | FLAG_TILE_PASS_MONSTER)) else 0.0
            has_haz = 1.0 if (a3 & (FLAG_TILE_HAS_HAZARD | FLAG_TILE_PASS_HAZARD)) or tile_type == 17 else 0.0
            f[38] = is_star_tile * (1.0 if can_upgrade_now > 0.5 else 0.3)
            f[39] = is_shop_relic
            f[40] = min(1.5, has_mon * (f2 / 8.0 + 0.3) + has_haz * 0.7)
            f[41] = max(-1.0, min(1.0, f3 / 6.0))
            if (a3 & FLAG_TILE_PASS_BOSS) != 0:
                boss_intercept = 1.0
            elif tile_type == 21:  # MonsterPursuit portal -> direct Boss/Mission teleport!
                boss_intercept = 0.90 if boss_rev else 0.55
                mission_signal = max(mission_signal, 0.70)
            elif (a3 & FLAG_TILE_CLOSER_BOSS) != 0:
                boss_intercept = 0.55
            if (a3 & FLAG_TILE_PASS_MISSION) != 0:
                mission_signal = 1.0
            elif (a3 & FLAG_TILE_CLOSER_MISSION) != 0:
                mission_signal = 0.5
            if tile_type == 20:  # Heal tile!
                role_aff = 1.0 if hp <= max_hp * 0.68 else 0.25
            elif (a3 & FLAG_TILE_PASS_SHOP) != 0 and is_support > 0.5 and dps_max_shortfall > 0.0:
                role_aff = 0.9
        elif atype == "stop_upgrade":
            late_boss_abort = (boss_rev and rounds_left <= 2.0 and (boss_hp_ratio <= 0.30 or boss_dist <= 6.0))
            f[38] = 0.1 if late_boss_abort else (1.0 if can_upgrade_now > 0.5 else 0.0)
            f[32] = 0.1 if late_boss_abort else (1.0 if can_upgrade_now > 0.5 else 0.2)
            star_delay_pen = 1.0 if late_boss_abort else 0.0
        elif atype == "continue_move":
            late_boss_abort = (boss_rev and rounds_left <= 2.0 and (boss_hp_ratio <= 0.30 or boss_dist <= 6.0))
            f[38] = 0.9 if late_boss_abort else (0.0 if can_upgrade_now > 0.5 else 0.8)
            f[32] = 0.9 if late_boss_abort else (0.1 if can_upgrade_now > 0.5 else 0.8)
            boss_intercept = 0.8 if late_boss_abort else 0.0

        # 42..51: 10-bit archetype mask
        f[42:52] = _mask_to_bits10(cmask)
        # 52..57: 6-dim Role-Synergy & Stability features
        f[52] = role_aff
        f[53] = boss_intercept
        f[54] = mission_signal
        f[55] = counter_death_risk
        f[56] = star_delay_pen
        f[57] = boss_burst_bonus

    return state, act_feats, act_mask
