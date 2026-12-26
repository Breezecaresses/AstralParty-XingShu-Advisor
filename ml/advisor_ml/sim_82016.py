"""
High-speed, faithful Headless 82016 (异变图书馆) 4-Hero Co-op PVE Simulator.

Role-Ordered Architecture (Stability-First Crazy D3 Edition):
  - Seats 1 & 2 (index 0, 1): SUPPORT (Mark / Heal / Shield / Card-Draw / ATM Gold Feeder)
  - Seats 3 & 4 (index 2, 3): DPS / CARRY (Star-Up Rush / Mission Hunter / Boss Burst)

Loads authoritative static rules from `ml/data/map82016_rules.json` (ZigZag-verified) and
`ml/data/catalog_priors.json`. Emits exact v2 DecisionFrames across ALL 9 DecisionKinds:
  ChipSelect, ShopBuy, FightChallenge, FightCard, FightDefendDodge,
  MoveDice, TargetSelect, ForkRoute, FillingStation

100% Faithful 82016 Crazy D3 Rules (ZERO monster/boss nerfs):
  - Full 42-node Map_023 board topology, 4 branch junctions (8, 15, 27, 31), MoveAgain extra moves
  - Upgrade Plans 4 & 5 (15/20/25g -> Star 1/2/3 -> battle cost 3+star & star-up 3-choice chip)
  - 4 Fixed Waves (32121..32124 with +1/+1 buffs), 4 Kill Missions (321100..321130),
    5 Global Clues (1001..1005: 50097 -> Clue-3 Draft -> Boss 1067 Reveal with +256 HP on D3)
  - Exact 1d6 PK rules (Defend vs Dodge, Counter, Battle Cards, Moses 1250201 zero-dice & 1251201)
  - Authentic Hero Active/Passive Skills for Support & DPS pools + Double-System KeyWordLimit=2
  - Official PVE Shop ATM Transfer (5g/transfer) enabling Seat 1-2 Supports to fund Seat 3-4 DPS
"""

from __future__ import annotations

import json
import math
import random
from collections import deque
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import numpy as np

from .model import EntityPointerActorCriticV2, _softmax_last
from .schema import (
    DEFAULT_PRIORS_PATH,
    DPS_PREFERRED_CHIPS,
    FLAG_TARGET_ALREADY_MARKED,
    FLAG_TARGET_CAN_COUNTER,
    FLAG_TARGET_IS_MISSION,
    FLAG_TARGET_THREATENS_LOW_HP_ALLY,
    FLAG_TILE_CLOSER_BOSS,
    FLAG_TILE_CLOSER_MISSION,
    FLAG_TILE_HAS_HAZARD,
    FLAG_TILE_HAS_MONSTER,
    FLAG_TILE_PASS_BOSS,
    FLAG_TILE_PASS_MISSION,
    FLAG_TILE_PASS_MONSTER,
    FLAG_TILE_PASS_SHOP,
    FLAG_TILE_PASS_STOP,
    MAX_ACTIONS_V2,
    PriorCatalog,
    SUPPORT_PREFERRED_CHIPS,
    _exact_attack_ko,
    _exact_combat_stats,
    encode_decision_frame_v2,
    resolve_team_role,
)
from .ux_guard import apply_ux_guard

DEFAULT_RULES_PATH = Path(__file__).resolve().parent.parent / "data" / "map82016_rules.json"

# Canonical 2-Support (Seats 1-2) + 2-DPS (Seats 3-4) Crazy D3 Squads
DEFAULT_SQUADS: list[list[int]] = [
    [114, 107, 125, 120],  # 蓝海晴(辅·易伤) + 恋(辅·护盾回血赠牌) / 摩西(C·破绽) + 南希露(C·远程狙杀)
    [101, 112, 125, 122],  # 帕露南(辅·经济商店) + 璐璐(辅·治愈保排) / 摩西(C·破绽) + 梅加斯(C·轨道爆发)
    [127, 108, 120, 122],  # 邦妮(辅·标记产金) + 米米(辅·过牌补货) / 南希露(C·远程) + 梅加斯(C·爆发)
    [102, 103, 125, 307],  # 芬妮(辅·事件经济) + 阿兰娜(辅·铁处女坦辅) / 摩西(C·破绽) + 希罗(C·追击爆发)
    [126, 308, 115, 120],  # 真梦梓(辅·全队过牌) + 艾玛(辅·发现赠牌) / 美咲(C·剑气叠攻) + 南希露(C·远程)
    [114, 101, 122, 307],  # 蓝海晴(辅·易伤) + 帕露南(辅·经济转账) / 梅加斯(C·爆发) + 希罗(C·追击)
]

# Expanded role pools for out-of-distribution random 2-Support + 2-DPS stress testing
SUPPORT_ROSTER: list[int] = [101, 102, 103, 107, 108, 112, 114, 123, 124, 126, 127, 308]
DPS_ROSTER: list[int] = [125, 120, 122, 307, 115, 113, 116, 119, 106, 104]


def sample_random_2sup_2dps_squad(rng: random.Random) -> list[int]:
    sups = rng.sample(SUPPORT_ROSTER, 2)
    dpss = rng.sample(DPS_ROSTER, 2)
    return [sups[0], sups[1], dpss[0], dpss[1]]


class Map82016Rules:
    def __init__(self, data: dict[str, Any]):
        self.raw = data
        self.nodes: dict[int, dict[str, Any]] = {int(n["id"]): n for n in data["boardNodes"]}
        self.adj: dict[int, list[int]] = {int(n["id"]): [int(x) for x in n["neighbors"]] for n in data["boardNodes"]}
        self.born_by_slot: list[int] = [int(x) for x in data["bornBySlot"]]
        self.init_dir_by_slot: list[int] = [int(x) for x in data["initDirBySlot"]]
        self.difficulties: list[dict[str, Any]] = list(data["difficulties"])
        self.upgrade_plans: dict[int, list[dict[str, Any]]] = {
            int(k): v for k, v in data["upgradePlans"].items()
        }
        self.fixed_waves: list[dict[str, Any]] = list(data["fixedWaves"])
        self.missions: list[dict[str, Any]] = list(data["missions"])
        self.monsters: dict[int, dict[str, Any]] = {int(k): v for k, v in data["monsters"].items()}
        self.cards: dict[int, dict[str, Any]] = {int(k): v for k, v in data["cards"].items()}
        self.battle_pool: list[int] = [int(x) for x in data["battleCardPool"]]
        self.effect_pool: list[int] = [int(x) for x in data["effectCardPool"]]
        self.relics: dict[int, dict[str, Any]] = {int(k): v for k, v in data["relics"].items()}
        self.relic_pool: list[int] = [int(x) for x in data["relicPool"]]
        self.heroes: dict[int, dict[str, Any]] = {int(k): v for k, v in data["heroes"].items()}
        self.land_type_names: dict[int, str] = {int(k): v for k, v in data["landTypeNames"].items()}

        # Precompute all-pairs BFS shortest-path distance table (42x42 -> O(1) lookups)
        self.dist: dict[tuple[int, int], int] = {}
        for src in self.adj:
            q = deque([(src, 0)])
            seen = {src: 0}
            while q:
                u, d = q.popleft()
                for v in self.adj[u]:
                    if v not in seen:
                        seen[v] = d + 1
                        q.append((v, d + 1))
            for dst, d in seen.items():
                self.dist[(src, dst)] = d

    @classmethod
    def load(cls, path: Path | str | None = None) -> "Map82016Rules":
        p = Path(path) if path else DEFAULT_RULES_PATH
        return cls(json.loads(p.read_text(encoding="utf-8")))

    def distance(self, a: int, b: int) -> int:
        return self.dist.get((a, b), 99)


@dataclass
class SimHero:
    seat: int
    role: str                      # "support" (Seats 0,1) or "dps" (Seats 2,3)
    hero_id: int
    name: str
    hp: int
    max_hp: int
    atk: int
    defense: int
    gold: int
    node_id: int
    from_node: int
    level: int = 0
    skill_cd: int = 0
    skill_max_cd: int = 3
    reroll_left: int = 1
    hand: list[int] = field(default_factory=list)
    relics: list[int] = field(default_factory=list)
    relic_keywords: set[int] = field(default_factory=set)
    shop_buy_count: int = 0
    crime: int = 0
    deaths: int = 0
    moses_stacks: int = 0          # 1251201: +2 ATK & +1 min dodge die (max 3)
    misaki_stacks: int = 0         # 1150101: sword aura stacks
    unsolved_active: bool = False  # 50097 (+1 move until Clue 3)
    true_culprit: bool = False     # 1067 reveal buff (+2 ATK, +2 Move, +2 dmg taken)
    extra_move_temp: int = 0
    bird_stacks: int = 0           # 50099 (+1 ATK per own challenge)
    sword_stacks: int = 0          # 50100 (+1 dmg per death / burst)
    effect_cards_used: int = 0     # 50035 (+3g per 2 effect cards)
    move_points_accum: int = 0     # 50036/50084
    energy: int = 0                # energy system
    dodge_stacks: int = 0          # 50065 (max 4)
    transfer_count: int = 0        # 50098
    temp_atk_bonus: int = 0
    temp_def_bonus: int = 0
    iron_maiden_round: int = -1    # 10301 1-round shield
    shield_block: int = 0          # 10702 mouse shield (next hit damage reduction)
    extra_event_round: int = -1    # 10201 extra event trigger
    double_card_round: int = -1    # 10401 extra card play
    unstoppable_round: int = -1    # 11902 2d6 unstoppable move
    delayed_chip_rounds: list[int] = field(default_factory=list)  # 50083 循环往复 (+3 rounds chip offer)
    knife_atk_stacks: int = 0      # 50010/50011 美工刀 heal->ATK stacks (capped realistically)
    damaged_last_round: bool = False  # 10311 鼓起勇气 (Alana +3 ATK if undamaged last round)
    courage_active: bool = False      # 1031101 active +3 ATK flag
    hiro_revive_stacks: int = 0       # 30713 + 30813 Emma/Hiro bond revive stack


@dataclass
class SimMonster:
    uid: int
    monster_id: int
    name: str
    hp: int
    max_hp: int
    atk: int
    defense: int
    gold: int
    can_counter: bool
    action_weight: int
    monster_type: int  # 1=Normal, 2=Boss, 3=Elite
    node_id: int
    from_node: int
    crime: int = 0
    moses_marked: bool = False     # 1250201: ATK/DEF dice fixed to 0 vs Moses!
    other_marked: bool = False     # 11402 / 12702 vulnerability mark (+2 dmg taken, +3g on kill)
    is_boss_revealed: bool = False
    damage_taken: int = 0          # 106812 unlocks aggro after taking >= 5 damage
    alive: bool = True


# ==============================================================================
# Policies (RandomLegal, Phase1Heuristic, NeuralV2Policy)
# ==============================================================================
class BaseSimPolicy:
    name: str = "base"

    def select_action(
        self,
        frame: dict[str, Any],
        rng: random.Random,
        explore: bool = False,
    ) -> tuple[int, list[float], float]:
        """Returns (chosen_action_index, probs_list, estimated_win_prob)."""
        raise NotImplementedError


class RandomLegalPolicy(BaseSimPolicy):
    name = "random"

    def select_action(self, frame: dict[str, Any], rng: random.Random, explore: bool = False) -> tuple[int, list[float], float]:
        actions = frame.get("actions") or []
        legal = [i for i, a in enumerate(actions) if bool(a.get("enabled", True))]
        if not legal:
            return 0, [1.0] + [0.0] * max(0, len(actions) - 1), 0.5
        probs = [1.0 / len(legal) if i in legal else 0.0 for i in range(len(actions))]
        return rng.choice(legal), probs, 0.5


class Phase1HeuristicPolicy(BaseSimPolicy):
    """
    Role-Aware Stability-First Expert Policy:
      - Seats 1-2 (Support): 0-death discipline, sustain/econ/mark chips, ATM funding, Boss marking.
      - Seats 3-4 (DPS): rapid 1★->2★->3★ rush, burst/energy chips, mission hunting, full Boss unload.
    """

    name = "phase1_role_heuristic"

    def __init__(self, catalog: PriorCatalog, epsilon: float = 0.0):
        self.catalog = catalog
        self.epsilon = epsilon

    def score_actions(self, frame: dict[str, Any]) -> list[float]:
        kind = str(frame.get("kind") or "")
        actions = frame.get("actions") or []
        self_d = frame.get("self") or {}
        fight = frame.get("fight") or {}
        pve_d = frame.get("pve") or {}

        team_role = resolve_team_role(self_d)
        is_support = (team_role == "support")

        hero_id = int(self_d.get("heroId") or 0)
        hp = int(self_d.get("hp") or 1)
        max_hp = max(1, int(self_d.get("maxHp") or 10))
        atk = int(self_d.get("atk") or 1)
        defense = int(self_d.get("def") or 0)
        gold = int(self_d.get("gold") or 0)
        level = int(self_d.get("level") or 0)
        next_star = int(self_d.get("nextStarGold") or 0)
        can_star = level < 3 and next_star > 0 and gold >= next_star
        dps_shortfall = float(self_d.get("dpsMaxStarShortfall") or 0.0)
        moses_stacks = int(self_d.get("mosesPassiveStacks") or 0)
        owned_chips = set(int(x) for x in (self_d.get("ownedChips") or []) if int(x) > 0)
        hero_meta = self.catalog.heroes.get(hero_id, {})
        hero_mask = int(hero_meta.get("archetypeMask") or 5)

        prog = int(pve_d.get("progress") or frame.get("round") or 1)
        prog_lim = max(1, int(pve_d.get("progressLimit") or 17))
        rounds_left = max(0, prog_lim - prog)
        boss_rev = bool(pve_d.get("bossRevealed", False))
        boss_hp_ratio = float(pve_d.get("bossHpRatio", 1.0))
        boss_dist = float(pve_d.get("selfBossDist", 12.0))
        urgent_boss = boss_rev and (rounds_left <= 4 or boss_hp_ratio <= 0.35)

        scores: list[float] = []
        for act in actions:
            if not bool(act.get("enabled", True)):
                scores.append(-1e4)
                continue
            atype = str(act.get("type") or "")
            item_id = int(act.get("itemId") or 0)
            cost = int(act.get("cost") or 0)
            qual = int(act.get("quality") or 0)
            a1 = int(act.get("a1") or 0)
            a2 = int(act.get("a2") or 0)
            a3 = int(act.get("a3") or 0)
            f2 = float(act.get("f2") or 0.0)
            f3 = float(act.get("f3") or 0.0)

            s = 0.0
            if kind == "ChipSelect":
                if atype == "reroll":
                    s = 1.05
                else:
                    cmeta = self.catalog.chips.get(item_id, {})
                    q = qual if qual > 0 else int(cmeta.get("quality") or 1)
                    cmask = int(cmeta.get("archetypeMask") or 0)
                    aff = self.catalog.hero_chips.get((hero_id, item_id))
                    g_pr = float(cmeta.get("globalPickRate") or 0.02)
                    overlap = bin((cmask & hero_mask) & 0x3FF).count("1")
                    s = 0.72 * q + g_pr * 4.0 + overlap * 0.45
                    if aff:
                        s += float(aff.get("pickRate", 0.0)) * 3.0 + math.log1p(max(0.0, float(aff.get("lift", 1.0)))) * 0.6
                    # Role-specific chip affinity (Supports = unkillable tank/sustain/econ/CD; DPS = burst/ATK/energy/mark)
                    if is_support:
                        if item_id in (50020, 50019, 50086, 50040, 50022, 50034, 50009, 50008, 50082, 50017, 50016, 50025, 50041, 50042, 50093, 50083, 50098, 50101):
                            s += 1.85
                        elif item_id in SUPPORT_PREFERRED_CHIPS:
                            s += 1.0
                        # Supports don't want glass-cannon pure-offense chips over armor/sustain/econ
                        if item_id in (50001, 50030, 50032, 50046, 50065, 50066, 50004):
                            s -= 0.7
                    else:
                        if item_id in (50003, 50011, 50044, 50045, 50090, 50091, 50085, 50043, 50099, 50100, 50052, 50047, 50048, 50002, 50089, 50092, 50025, 50083):
                            s += 1.95
                        elif item_id in DPS_PREFERRED_CHIPS:
                            s += 1.05
                        if item_id in (50004, 50007, 50028, 50066, 50069):
                            s -= 0.8
                    if item_id in (50017, 50026, 50083, 50092, 50093):
                        s += 0.55
                    if item_id in owned_chips:
                        s -= 2.5

            elif kind == "ShopBuy":
                if atype == "skip_shop":
                    if level >= 3 and gold >= 6:
                        s = -0.8  # Never hoard gold at max star!
                    elif can_star or (is_support and dps_shortfall > 0 and gold <= 10):
                        s = 0.85
                    else:
                        s = 0.25
                else:
                    cmeta = self.catalog.cards.get(item_id, {})
                    bv = float(cmeta.get("baseValue") or 0.60)
                    role = int(cmeta.get("role") or 5)
                    s = bv * 1.55 - cost * 0.10
                    if is_support:
                        if item_id in (10006, 10004, 10014, 21005, 21033, 20014, 21006, 20005, 21002, 21032):
                            s += 1.35
                        elif item_id in (21001, 21013, 21007, 21012) and (boss_rev or hp >= max_hp * 0.72):
                            # Healthy/late-game Support buys zero-risk direct-damage effect cards to chip Boss!
                            s += 1.45
                        elif role in (2, 3, 6):  # Defend / Heal / Mobility
                            s += 0.65
                        elif role == 1:          # Support rarely needs pure attack cards
                            s -= 0.45
                    else:
                        if item_id in (10007, 10005, 10003, 10008, 20005, 21034, 21008, 20011):
                            s += 1.35
                        elif role in (1, 4, 6):  # Attack / DirectDmg / Mobility
                            s += 0.75
                        elif role == 2:          # Defend safety buffer
                            s += 0.50
                    if cost == 0:
                        s += 3.0
                    if level >= 3 and gold >= cost:
                        s += 1.10  # Spend surplus gold at ★3!
                    elif can_star and cost > 0 and (gold - cost) < next_star:
                        if hp <= max(4, int(max_hp * 0.50)) and role in (2, 3):
                            s += 0.55
                        else:
                            s -= 3.5
                    elif is_support and dps_shortfall > 0 and cost > 0 and (gold - cost) < 5:
                        # Keep 5g for DPS ATM ONLY if Support is healthy & has decent defense; injured/squishy Support buys Defend/Heal first!
                        if (hp <= max(6, int(max_hp * 0.62)) or defense <= 2) and role in (2, 3):
                            s += 1.25
                        else:
                            s -= 2.2
                    elif gold - cost >= next_star + 4:
                        s += 0.55

            elif kind == "FillingStation":
                late_boss_abort = boss_rev and rounds_left <= 2 and (boss_hp_ratio <= 0.30 or boss_dist <= 6.0)
                if late_boss_abort:
                    s = -3.0 if atype == "stop_upgrade" else 4.5
                elif atype == "stop_upgrade":
                    s = 5.0 if can_star else -0.5
                else:
                    s = -2.5 if can_star else 1.8

            elif kind == "FightChallenge":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                can_counter = bool(fight.get("canCounter", True))
                is_boss_tgt = bool(fight.get("isBossTarget", False)) or item_id == 1067
                opp_hp = max(1, int(fight.get("oppHp") or 10))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                opp_def = int(fight.get("oppDefMax") or 0)
                bonus_dmg = int(fight.get("bonusDmg") or 0)
                flat_red = int(fight.get("flatRed") or 0)
                eff_hp = max(1, hp + flat_red - bonus_dmg)
                ko, dmg = _exact_attack_ko(atk, opp_def, opp_hp, moses_zero)
                def_surv, def_dmg, ddg_surv, _ = _exact_combat_stats(
                    eff_hp, defense, opp_atk, 0, moses_zero, moses_stacks, True
                )
                best_surv = 1.0 if (not can_counter or moses_zero) else max(def_surv, ddg_surv)
                if is_support:
                    min_safe = 0.97
                else:
                    min_safe = 0.76 if (is_boss_tgt and boss_rev) else (0.84 if not (is_boss_tgt and urgent_boss) else 0.55)
                if atype == "challenge":
                    s = 0.95 + ko * 4.5 + (dmg / opp_hp) * 1.2
                    if is_boss_tgt and boss_rev:
                        if not is_support and (best_surv >= min_safe or (hp >= 5 and defense >= 5)):
                            s += 3.8
                        elif is_support and best_surv >= 0.98 and (hp - def_dmg >= 5 or not can_counter):
                            s += 2.0
                        else:
                            s -= 4.5
                    if (a3 & FLAG_TARGET_IS_MISSION) != 0 and best_surv >= min_safe:
                        s += 1.4 if not is_support else (0.6 if not can_counter else -0.5)
                    if not can_counter or moses_zero:
                        s += 2.2
                    else:
                        if best_surv < min_safe and ko < 0.75:
                            s -= 8.5 * (1.0 - best_surv) + 1.8
                        elif is_support and (hp - def_dmg <= 4 and def_dmg >= 2.5) and ko < 0.95:
                            s -= 4.8
                        elif def_dmg >= hp * 0.65 and ko < 0.55 and not (is_boss_tgt and urgent_boss):
                            s -= 2.4
                else:
                    s = 1.15 if is_support else 0.85

            elif kind == "FightDefendDodge":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                rev_die = int(fight.get("revealedDie") or 0)
                dodge_avail = bool(fight.get("dodgeAvail", True))
                bonus_dmg = int(fight.get("bonusDmg") or 0)
                flat_red = int(fight.get("flatRed") or 0)
                eff_hp = max(1, hp + flat_red - bonus_dmg)
                def_surv, def_dmg, ddg_surv, ddg_dmg = _exact_combat_stats(
                    eff_hp, defense, opp_atk, rev_die, moses_zero, moses_stacks, dodge_avail
                )
                if atype == "defend":
                    s = def_surv * 13.0 - (def_dmg + bonus_dmg) * 0.45
                else:
                    moses_b = 2.0 if (hero_id == 125 and moses_stacks < 3 and ddg_surv >= 0.999 and rev_die <= 3) else 0.0
                    s = (ddg_surv * 13.0 - ddg_dmg * 0.45 + moses_b) if dodge_avail else -1e4
                    if moses_zero and dodge_avail:
                        s += 3.5

            elif kind == "FightCard":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                is_atk = bool(fight.get("isAttacker", True))
                opp_hp = max(1, int(fight.get("oppHp") or 10))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                opp_def = int(fight.get("oppDefMax") or 0)
                self_atk = int(fight.get("selfAtkMax") or atk)
                self_def = int(fight.get("selfDefMin") or defense)
                bonus_dmg = int(fight.get("bonusDmg") or 0)
                flat_red = int(fight.get("flatRed") or 0)
                is_boss_tgt = bool(fight.get("isBossTarget", False)) or opp_hp >= 40
                if is_atk:
                    ko0, dmg0 = _exact_attack_ko(self_atk, opp_def, opp_hp, moses_zero)
                    if atype == "finish_cards":
                        if ko0 >= 0.99:
                            s = 5.0
                        elif is_boss_tgt and boss_rev:
                            s = -2.5  # Unload attack cards on Revealed Boss!
                        else:
                            s = 0.35
                    else:
                        avg_b = 0.5 * (a1 + a2)
                        ko1, dmg1 = _exact_attack_ko(int(self_atk + avg_b), opp_def, opp_hp, moses_zero)
                        s = (ko1 - ko0) * 5.2 + (dmg1 - dmg0) * 0.50 - cost * 0.14
                        if item_id == 10008 and bool(fight.get("canCounter", True)) and not moses_zero:
                            s += 2.6  # 暗影突袭 suppresses counterattack!
                        if item_id == 10009:
                            s -= 1.0  # 5-cost 蓄力 is less battle-point efficient than two 2-3 cost cards
                        if is_boss_tgt and boss_rev:
                            s += 1.8 + avg_b / (0.7 + 0.3 * max(1, cost)) * 0.45
                else:
                    rev_die = int(fight.get("revealedDie") or 0)
                    eff_hp = max(1, hp + flat_red - bonus_dmg)
                    s0, d0, _, _ = _exact_combat_stats(eff_hp, self_def, opp_atk, rev_die, moses_zero, moses_stacks, True)
                    need_buffer = (hp - (d0 + bonus_dmg) <= max(5, int(max_hp * 0.48))) or (d0 + bonus_dmg >= 4.0)
                    if atype == "finish_cards":
                        s = 3.8 if (s0 >= 0.995 and not need_buffer) else (0.15 if need_buffer else 0.75)
                    else:
                        avg_b = 0.5 * (a1 + a2)
                        s1, d1, _, _ = _exact_combat_stats(eff_hp, int(self_def + avg_b), opp_atk, rev_die, moses_zero, moses_stacks, True)
                        s = (s1 - s0) * 14.0 + (d0 - d1) * (0.95 if need_buffer else 0.50) - cost * 0.08

            elif kind == "TargetSelect":
                t_hp = max(1, a1)
                t_atk = a3 & 0xFF
                already_marked = (a3 & FLAG_TARGET_ALREADY_MARKED) != 0
                can_ctr = (a3 & FLAG_TARGET_CAN_COUNTER) != 0
                threat_ally = (a3 & FLAG_TARGET_THREATENS_LOW_HP_ALLY) != 0
                is_mis = (a3 & FLAG_TARGET_IS_MISSION) != 0
                has_zero_ctr = any(
                    bool(a.get("enabled", True)) and a.get("type") == "target_monster" and (int(a.get("a3") or 0) & FLAG_TARGET_CAN_COUNTER) == 0
                    for a in actions
                )
                dps_safe_boss = (hp >= 7) or (hp >= 5 and defense >= 5) or (boss_rev and boss_hp_ratio <= 0.10)
                sup_safe_boss = (hp >= max(10, int(max_hp * 0.72)) and defense >= 3)
                if atype == "skip_challenge":
                    # MonsterPursuit exit option: NEVER exit when a risk-free 0-counter teapot/thief/wizard exists!
                    if has_zero_ctr:
                        s = -1.5
                    elif is_support and not sup_safe_boss:
                        s = 4.5
                    elif not is_support and not dps_safe_boss:
                        s = 4.2
                    else:
                        s = 0.45 if is_support else -0.8
                elif atype == "target_monster":
                    # Detect MonsterPursuit teleport context (actions contains skip_challenge)
                    is_pursuit = any((a.get("type") == "skip_challenge") for a in actions)
                    s = 1.0
                    if is_pursuit:
                        if item_id == 1067 and boss_rev:
                            if not is_support and dps_safe_boss:
                                s += 8.8
                            elif is_support and sup_safe_boss:
                                s += 4.5
                            else:
                                s -= 5.0
                        elif item_id == 1067 and not boss_rev and not is_support and (hp >= 6 or defense >= 4):
                            s += 4.2  # Clue 1001 hit!
                        elif not can_ctr:
                            # 1023 teapot heals +2 HP! 1001/1022/1024 give zero-risk gold/mission!
                            s += 4.5 + (2.0 if item_id == 1023 and hp < max_hp else 0.0) + (2.0 if is_mis else 0.0)
                        elif is_mis and not is_support and dps_safe_boss:
                            s += 4.2
                        elif is_support or not dps_safe_boss:
                            s -= 4.5  # Avoid pursuit into countering elites when fragile!
                    else:
                        if item_id == 1067:
                            s += 4.2 if boss_rev else 1.8
                        elif qual == 3:  # Elite
                            s += 1.0
                        if is_mis:
                            s += 1.4
                        if t_hp <= atk + 5:
                            s += 1.2
                        if threat_ally:
                            s += 1.0
                        s += t_atk * 0.10
                        if already_marked:
                            s -= 6.5
                else:
                    t_max = max(1, a2)
                    s = (1.0 - t_hp / float(t_max)) * 3.5 + 0.5

            elif kind in ("ForkRoute", "MoveDice"):
                tile_type = a2
                has_mon = (a3 & (FLAG_TILE_HAS_MONSTER | FLAG_TILE_PASS_MONSTER)) != 0
                has_haz = (a3 & FLAG_TILE_HAS_HAZARD) != 0 or tile_type == 17
                pass_boss = (a3 & FLAG_TILE_PASS_BOSS) != 0
                closer_boss = (a3 & FLAG_TILE_CLOSER_BOSS) != 0
                pass_mis = (a3 & FLAG_TILE_PASS_MISSION) != 0
                closer_mis = (a3 & FLAG_TILE_CLOSER_MISSION) != 0
                pass_shop = (a3 & FLAG_TILE_PASS_SHOP) != 0
                late_boss_abort = boss_rev and rounds_left <= 2 and (boss_hp_ratio <= 0.30 or boss_dist <= 6.0)
                sup_healthy = (hp >= max(10, int(max_hp * 0.72)) and defense >= 3)
                dps_healthy = (hp >= 7) or (hp >= 5 and defense >= 5) or (boss_rev and boss_hp_ratio <= 0.12)

                if tile_type in (1, 2):  # Born / FillingStation (heals +2 HP on stop!)
                    s = (6.0 if (can_star and not late_boss_abort) else (3.6 if hp <= max_hp * 0.65 else 0.7))
                elif tile_type == 21:    # MonsterPursuit portal! (Teleport to Boss/Mission/0-counter heal!)
                    if not is_support and boss_rev and dps_healthy:
                        s = 7.4
                    elif not is_support and not boss_rev and hp >= 6:
                        s = 3.8
                    elif is_support and sup_healthy and boss_rev:
                        s = 2.8
                    else:
                        s = 1.2
                elif tile_type == 24:    # Relic shop
                    if is_support and dps_shortfall > 0 and gold < 15:
                        s = 0.5
                    else:
                        s = 2.8 if (gold >= 10 and not can_star) else 0.4
                elif tile_type == 22:    # Pveshop (+ free draw on stop + ATM transfer!)
                    if is_support and dps_shortfall > 0 and gold >= 5:
                        s = 3.8  # Support visits shop to ATM-fund DPS star-up!
                    else:
                        s = 2.4 if ((gold >= 6 and not can_star) or level >= 3) else 0.9
                elif tile_type == 12:    # MoveAgain
                    s = 2.0
                elif tile_type in (14, 15):  # DrawCard (2 cards!) / RollGold
                    s = 2.2 if tile_type == 14 else (1.7 if is_support else 1.5)
                elif tile_type == 20:    # Heal (+3 HP)
                    s = 7.2 if hp <= max(6, int(max_hp * 0.62)) else (4.2 if hp <= max_hp * 0.78 else 0.5)
                elif tile_type == 8:     # Event
                    s = 1.6 if hero_id == 102 else 0.8
                elif tile_type == 19:    # Monster
                    s = 1.0 if (not is_support and hp >= max_hp * 0.65) else -1.8
                else:
                    s = 0.2

                if pass_shop and is_support and dps_shortfall > 0 and gold >= 5:
                    s += 1.8
                if pass_boss and boss_rev:
                    if not is_support and dps_healthy:
                        s += 7.8
                    elif is_support and sup_healthy:
                        s += 3.0
                    elif is_support:
                        s -= 3.2  # Injured Support avoids Boss melee!
                elif closer_boss and boss_rev:
                    if not is_support and dps_healthy:
                        s += 4.2
                    elif is_support and sup_healthy:
                        s += 1.0
                    elif is_support and hp <= max_hp * 0.65:
                        s -= 2.4
                elif pass_boss and not boss_rev and hp >= max(6, int(max_hp * 0.55)):
                    s += 2.8 if not is_support else 0.7  # Clue 1001 progress!

                if pass_mis and not boss_rev and hp >= max(7, int(max_hp * 0.60)):
                    s += 3.0 if not is_support else 0.4
                elif closer_mis and not boss_rev and not is_support and hp >= max_hp * 0.55:
                    s += 1.6

                if has_haz:
                    s -= 5.0 if hp <= max_hp * 0.60 else 1.5
                if has_mon and ((is_support and hp <= max_hp * 0.68) or hp <= max(5, int(max_hp * 0.45))):
                    if not (not is_support and urgent_boss and pass_boss):
                        s -= f2 * 0.75 + 2.5
                s += f3 * 0.75

            scores.append(s)
        return scores

    def select_action(self, frame: dict[str, Any], rng: random.Random, explore: bool = False) -> tuple[int, list[float], float]:
        actions = frame.get("actions") or []
        scores = self.score_actions(frame)
        legal = [i for i, a in enumerate(actions) if bool(a.get("enabled", True))]
        if not legal:
            return 0, [1.0] + [0.0] * max(0, len(actions) - 1), 0.5
        arr = np.array(scores, dtype=np.float64)
        mask = np.array([1.0 if i in legal else 0.0 for i in range(len(actions))], dtype=np.float64)
        logits = np.where(mask > 0.5, arr / 0.8, -1e4)
        probs = _softmax_last(logits).tolist()

        if explore and self.epsilon > 0.0 and len(legal) > 1 and rng.random() < self.epsilon:
            r = rng.random()
            acc = 0.0
            for i in legal:
                acc += probs[i]
                if r <= acc:
                    return i, probs, 0.5
            return rng.choice(legal), probs, 0.5

        best = max(legal, key=lambda i: (scores[i], -i))
        return best, probs, 0.5


class NeuralV2Policy(BaseSimPolicy):
    """Evaluates EntityPointerActorCriticV2 directly in NumPy (fast!) with optional UXGuard."""

    def __init__(
        self,
        net: EntityPointerActorCriticV2,
        catalog: PriorCatalog,
        use_ux_guard: bool = False,
        temperature: float = 1.0,
        name: str = "rl_v2",
    ):
        self.net = net
        self.catalog = catalog
        self.use_ux_guard = use_ux_guard
        self.temperature = temperature
        self.name = name

    def select_action(self, frame: dict[str, Any], rng: random.Random, explore: bool = False) -> tuple[int, list[float], float]:
        actions = frame.get("actions") or []
        n = len(actions)
        if n == 0:
            return 0, [], 0.5
        k = min(n, MAX_ACTIONS_V2)
        state, act_feats, act_mask = encode_decision_frame_v2(frame, self.catalog, max_actions=k)
        logits, win_prob = self.net.forward(state, act_feats, act_mask)
        raw_logits = logits[0, :k].astype(np.float64)
        wp = float(win_prob[0, 0])

        if self.use_ux_guard:
            ranked, _, _, _ = apply_ux_guard(frame, raw_logits.tolist())
            probs = [0.0] * n
            for item in ranked:
                idx = int(item["index"])
                if 0 <= idx < n:
                    probs[idx] = float(item["prob"])
            if not explore:
                return int(ranked[0]["index"]), probs, wp
            legal = [i for i in range(k) if act_mask[0, i] > 0.5]
            if not legal:
                return int(ranked[0]["index"]), probs, wp
            r = rng.random()
            acc = 0.0
            for i in legal:
                acc += probs[i]
                if r <= acc:
                    return i, probs, wp
            return legal[-1], probs, wp

        temp = max(0.1, self.temperature) if explore else 1.0
        scaled = np.where(act_mask[0, :k] > 0.5, raw_logits / temp, -1e4)
        probs_k = _softmax_last(scaled)
        probs = probs_k.tolist() + [0.0] * max(0, n - k)
        legal = [i for i in range(k) if act_mask[0, i] > 0.5]
        if not legal:
            return 0, probs, wp

        if explore:
            r = rng.random()
            acc = 0.0
            for i in legal:
                acc += float(probs_k[i])
                if r <= acc:
                    return i, probs, wp
            return legal[-1], probs, wp

        best = max(legal, key=lambda i: (float(raw_logits[i]), -i))
        return best, probs, wp


# ==============================================================================
# Core Headless 82016 Simulator Engine (Role-Aware 2-Support + 2-DPS)
# ==============================================================================
class Sim82016:
    """Faithful 4-hero local 82016 simulator producing complete RL trajectories."""

    def __init__(self, rules: Map82016Rules, catalog: PriorCatalog):
        self.rules = rules
        self.catalog = catalog

    def run_episode(
        self,
        policy: BaseSimPolicy,
        difficulty: int = 3,
        squad: list[int] | None = None,
        seed: int | None = None,
        explore: bool = False,
        record_steps: bool = True,
        expert_labeler: Phase1HeuristicPolicy | None = None,
    ) -> dict[str, Any]:
        rng = random.Random(seed)
        diff_idx = max(0, min(3, int(difficulty)))
        diff_cfg = self.rules.difficulties[diff_idx]
        upgrade_plan_id = int(diff_cfg["upgradePlan"])
        upgrade_tiers = self.rules.upgrade_plans[upgrade_plan_id]
        progress_limit = int(diff_cfg["progressLimit"])

        hero_ids = list(squad) if (squad and len(squad) == 4) else list(rng.choice(DEFAULT_SQUADS))

        # Initialize 4 heroes: Seats 0-1 = Support, Seats 2-3 = DPS
        heroes: list[SimHero] = []
        for slot in range(4):
            hid = hero_ids[slot]
            role = "support" if slot < 2 else "dps"
            hcfg = self.rules.heroes.get(hid, {"name": f"角色#{hid}", "hp": 10, "atk": 1, "def": 1, "pveSkillCd": 3})
            born = self.rules.born_by_slot[slot]
            init_dir = self.rules.init_dir_by_slot[slot]
            nbrs = self.rules.adj[born]
            from_node = next((x for x in nbrs if x != init_dir), born)
            # Authentic PVE Lv6 nurture baseline (PveNurture.cs: base 6g, Support lv3 +6g = 12g, NO fake Round-1 stat inflation!)
            is_sup_template = (role == "support") or (hid in (101, 102, 107, 112, 114, 123, 127))
            start_gold = 12 if is_sup_template else 6
            hand = [rng.choice(self.rules.battle_pool) for _ in range(diff_cfg["startCombatCards"])]
            hand += [rng.choice(self.rules.effect_pool) for _ in range(diff_cfg["startEffectCards"])]
            heroes.append(
                SimHero(
                    seat=slot,
                    role=role,
                    hero_id=hid,
                    name=str(hcfg.get("name") or f"角色#{hid}"),
                    hp=int(hcfg.get("hp", 10)),
                    max_hp=int(hcfg.get("hp", 10)),
                    atk=int(hcfg.get("atk", 1)),
                    defense=int(hcfg.get("def", 1)),
                    gold=start_gold,
                    node_id=born,
                    from_node=from_node,
                    skill_cd=0,
                    skill_max_cd=max(1, int(hcfg.get("pveSkillCd", 3))),
                    reroll_left=3 if diff_idx == 0 else 2,
                    hand=hand,
                    hiro_revive_stacks=(1 if (hid == 307 and 308 in hero_ids) else 0),
                )
            )

        # Match state
        monsters: list[SimMonster] = []
        next_mon_uid = 1000
        round_num = 0
        progress_penalty = 0
        death_progress = 0
        total_transfers = 0
        events_fired: set[int] = set()
        mission_kills: dict[int, int] = {m["id"]: 0 for m in self.rules.missions}
        mission_done: set[int] = set()
        clues_done: set[int] = set()
        clue_1067_hits = 0
        clue_1068_kills = 0
        clue1_granted = False
        clue3_drafted = False
        boss_revealed = False
        clues_applied_to_boss = 0
        boss_uid: int | None = None
        won = False
        steps: list[dict[str, Any]] = []

        def current_progress() -> int:
            return max(0, round_num - progress_penalty + death_progress)

        def boss_monster() -> SimMonster | None:
            if boss_uid is None:
                return None
            for m in monsters:
                if m.uid == boss_uid:
                    return m
            return None

        def active_mission_monster_ids() -> set[int]:
            prog = current_progress()
            ids: set[int] = set()
            for mis in self.rules.missions:
                if mis["id"] not in mission_done and prog >= mis["triggerProgress"]:
                    for mid in mis["targetMonsterIds"]:
                        ids.add(int(mid))
            return ids

        def next_star_gold(lv: int) -> int:
            if lv >= 3:
                return 0
            return int(upgrade_tiers[lv]["gold"]) if lv < len(upgrade_tiers) else (15 + 5 * lv)

        def pve_snapshot(hero: SimHero | None = None) -> dict[str, Any]:
            bm = boss_monster()
            b_ratio = (bm.hp / float(max(1, bm.max_hp))) if (bm and bm.alive) else 0.0
            alive_m = sum(1 for m in monsters if m.alive)
            b_dist = self.rules.distance(hero.node_id, bm.node_id) if (hero is not None and bm is not None and bm.alive) else 12
            return {
                "progress": current_progress(),
                "progressLimit": progress_limit,
                "clues": len(clues_done),
                "bossRevealed": boss_revealed,
                "bossHpRatio": round(b_ratio, 4),
                "missionsDone": len(mission_done),
                "aliveMonsters": alive_m,
                "selfBossDist": int(b_dist),
                "teamDeaths": int(death_progress),
            }

        def make_frame(hero: SimHero, kind: str, actions: list[dict[str, Any]], fight: dict[str, Any] | None = None) -> dict[str, Any]:
            avg_lv = sum(h.level for h in heroes) / 4.0
            dps_heroes = [h for h in heroes if h.role == "dps"]
            dps_avg_lv = sum(h.level for h in dps_heroes) / max(1, len(dps_heroes))
            dps_shortfalls = [max(0, next_star_gold(h.level) - h.gold) for h in dps_heroes if h.level < 3]
            dps_max_shortfall = max(dps_shortfalls) if dps_shortfalls else 0

            low_hp_cnt = sum(1 for h in heroes if h.seat != hero.seat and h.hp <= max(3, int(h.max_hp * 0.4)))
            shortfall_cnt = sum(
                1 for h in heroes
                if h.seat != hero.seat and h.level < 3 and 0 < (next_star_gold(h.level) - h.gold) <= 12
            )
            f: dict[str, Any] = {
                "schemaVersion": 2,
                "kind": kind,
                "modeId": 10,
                "arenaId": 82016,
                "difficulty": diff_idx,
                "round": round_num,
                "self": {
                    "seatIndex": hero.seat,
                    "teamRole": hero.role,
                    "heroId": hero.hero_id,
                    "hp": hero.hp,
                    "maxHp": hero.max_hp,
                    "atk": hero.atk + hero.temp_atk_bonus,
                    "def": hero.defense + hero.temp_def_bonus,
                    "gold": hero.gold,
                    "level": hero.level,
                    "nextStarGold": next_star_gold(hero.level),
                    "isPveMode": True,
                    "teamAvgLevel": round(avg_lv, 3),
                    "dpsAvgLevel": round(dps_avg_lv, 3),
                    "dpsMaxStarShortfall": int(dps_max_shortfall),
                    "teamLowHpCount": low_hp_cnt,
                    "teamStarShortfallCount": shortfall_cnt,
                    "mosesPassiveStacks": hero.moses_stacks,
                    "extraMove": (
                        (1 if hero.unsolved_active else 0)
                        + (2 if hero.true_culprit else 0)
                        + (2 + hero.transfer_count // 2 if 50098 in hero.relics else 0)
                        + (1 if 50004 in hero.relics else 0)
                        + (2 if 50005 in hero.relics else 0)
                        + (3 if 50006 in hero.relics else 0)
                    ),
                    "skillCd": hero.skill_cd,
                    "rerollLeft": hero.reroll_left,
                    "handCount": len(hero.hand),
                    "handLimit": 8,
                    "ownedChips": list(hero.relics),
                },
                "pve": pve_snapshot(hero),
                "actions": actions,
            }
            if fight is not None:
                f["fight"] = fight
            return f

        def decide(hero: SimHero, kind: str, actions: list[dict[str, Any]], fight: dict[str, Any] | None = None) -> int:
            frame = make_frame(hero, kind, actions, fight)
            chosen, probs, wp = policy.select_action(frame, rng, explore=explore)
            if record_steps:
                bc_target = -1
                if expert_labeler is not None:
                    bc_target, _, _ = expert_labeler.select_action(frame, rng, explore=False)
                bm = boss_monster()
                steps.append(
                    {
                        "seat": hero.seat,
                        "role": hero.role,
                        "round": round_num,
                        "kind": kind,
                        "policySource": policy.name,
                        "chosenIndex": int(chosen),
                        "probs": [round(float(p), 5) for p in probs],
                        "oldLogProb": round(math.log(max(1e-7, float(probs[chosen]))), 5) if 0 <= chosen < len(probs) else -2.0,
                        "valuePred": round(float(wp), 5),
                        "bcTarget": int(bc_target),
                        "snapshot": {
                            "clues": len(clues_done),
                            "missions": len(mission_done),
                            "teamStars": sum(h.level for h in heroes),
                            "dpsStars": sum(h.level for h in heroes if h.role == "dps"),
                            "transfers": total_transfers,
                            "deaths": death_progress,
                            "bossHp": bm.hp if (bm and bm.alive) else 0,
                            "bossMaxHp": bm.max_hp if bm else 1,
                            "bossRevealed": boss_revealed,
                        },
                        "frame": frame,
                    }
                )
            return chosen

        def spawn_monster(mid: int, land_id: int, front_id: int) -> SimMonster:
            nonlocal next_mon_uid, boss_uid
            mcfg = self.rules.monsters[mid]
            dstat = mcfg["byDifficulty"][diff_idx]
            nbrs = self.rules.adj[land_id]
            from_n = next((x for x in nbrs if x != front_id), land_id)
            m = SimMonster(
                uid=next_mon_uid,
                monster_id=mid,
                name=str(mcfg["name"]),
                hp=int(dstat["hp"]),
                max_hp=int(dstat["hp"]),
                atk=int(dstat["atk"]),
                defense=int(dstat["def"]),
                gold=int(mcfg["gold"]),
                can_counter=bool(mcfg["canCounter"]),
                action_weight=int(mcfg["actionWeight"]),
                monster_type=int(mcfg["monsterType"]),
                node_id=land_id,
                from_node=from_n,
                crime=1 if 106911 in dstat.get("passives", []) else 0,
            )
            next_mon_uid += 1
            monsters.append(m)
            if mid == 1067 and boss_uid is None:
                boss_uid = m.uid
            return m

        def heal_hero(hero: SimHero, amt: int) -> None:
            """Applies authentic healing + 50010/50011 美工刀 heal-triggered ATK scaling."""
            if hero.hp <= 0 or amt <= 0:
                return
            hero.hp = min(hero.max_hp, hero.hp + amt)
            if 50011 in hero.relics and hero.knife_atk_stacks < 6:
                hero.knife_atk_stacks += 1
                hero.atk += 2
            elif 50010 in hero.relics and hero.knife_atk_stacks < 4:
                hero.knife_atk_stacks += 1
                hero.atk += 1

        def grant_relic(hero: SimHero, rid: int) -> None:
            """Exact authentic effects for all 60 pool chips + 5 clue chips (NO fake +ATK on cookies/skates/helmets!)."""
            if rid in hero.relics:
                return
            hero.relics.append(rid)
            rcfg = self.rules.relics.get(rid, {})
            kw = int(rcfg.get("keywordType") or 0)
            if kw > 0:
                hero.relic_keywords.add(kw)

            # Clue-exclusive chips (50097..50101)
            if rid == 50097:
                hero.unsolved_active = True
            elif rid == 50098:  # 魔法扫帚: Move +2 (+1 per 2 transfers)
                pass
            elif rid == 50099:  # 小白鸟: +1 ATK per own challenge
                hero.atk += 1
            elif rid == 50100:  # 仪礼剑: bonus damage per death + base burst
                hero.sword_stacks += 2
            elif rid == 50101:  # 花型头饰: draw 1 card per round
                if len(hero.hand) < 8:
                    hero.hand.append(rng.choice(self.rules.battle_pool if hero.role == "dps" else self.rules.effect_pool))

            # Direct stat chips (exact official effects!)
            elif rid == 50001:  # 拳击手套-初级
                hero.atk += 1
            elif rid == 50002:  # 拳击手套-中级
                hero.atk += 2
            elif rid == 50003:  # 拳击手套-高级
                hero.atk += 3
            elif rid in (50004, 50005, 50006):  # 速度轮滑-初/中/高 (Move only, 0 ATK!)
                pass
            elif rid == 50007:  # 夹心饼干-一般 (MaxHP +2, 0 ATK)
                hero.max_hp += 2; hero.hp += 2
            elif rid == 50008:  # 夹心饼干-可口 (MaxHP +4, 0 ATK)
                hero.max_hp += 4; hero.hp += 4
            elif rid == 50009:  # 夹心饼干-美味 (MaxHP +6, 0 ATK)
                hero.max_hp += 6; hero.hp += 6
            elif rid == 50018:  # 摩托头盔-一般 (DEF +1)
                hero.defense += 1
            elif rid == 50019:  # 摩托头盔-中级 (DEF +2)
                hero.defense += 2
            elif rid == 50020:  # 摩托头盔-高级 (DEF +3)
                hero.defense += 3

            # Cure system (kw=1)
            elif rid == 50010:  # 美工刀-初级: +1 ATK & heal synergy
                hero.atk += 1
            elif rid == 50011:  # 美工刀-锋利: +3 ATK & heal synergy
                hero.atk += 3
            elif rid == 50021:  # 医疗箱-紧急治疗: heal +3
                hero.hp = min(hero.max_hp, hero.hp + 3)
            elif rid == 50022:  # 医疗箱-完备治疗: maxHP+2 & full sustain
                hero.max_hp += 2; hero.hp = min(hero.max_hp, hero.hp + 5)
            elif rid == 50027:  # 维生素药丸: maxHP+2 & heal+2
                hero.max_hp += 2; hero.hp = min(hero.max_hp, hero.hp + 2)
            elif rid == 50033:  # 可口糖果: heal+2 on battle card
                hero.hp = min(hero.max_hp, hero.hp + 2)
            elif rid == 50034:  # 大碗炖肉: maxHP+4 & heal+4
                hero.max_hp += 4; hero.hp = min(hero.max_hp, hero.hp + 4)
            elif rid == 50040:  # 缓冲盾牌: DEF+1, maxHP+2
                hero.defense += 1; hero.max_hp += 2; hero.hp += 2
            elif rid == 50041:  # 友情徽章: team sustain + transfer bonus
                hero.max_hp += 2; hero.hp += 2

            # Salary / Economy system (kw=2)
            elif rid == 50015:  # 银行卡-余额少
                hero.gold += 4
            elif rid == 50016:  # 银行卡-余额多
                hero.gold += 7
            elif rid == 50017:  # 银行卡-用不完
                hero.gold += 10
            elif rid in (50013, 50036, 50042, 50078, 50079):  # 手电筒/8面骰/ATM/飞星
                hero.gold += 3
            elif rid == 50043:  # 星币锤: ATK scales with gold (computed dynamically in combat!)
                hero.atk += 2

            # Mark system (kw=3)
            elif rid == 50030:  # 手持风扇-小
                hero.sword_stacks += 1
            elif rid == 50032:  # 标记喷罐
                hero.sword_stacks += 1
            elif rid == 50046:  # 标靶
                hero.sword_stacks += 1
            elif rid == 50047:  # 魔法箭袋
                hero.atk += 1; hero.sword_stacks += 2
            elif rid == 50048:  # 手持风扇-大
                hero.atk += 1; hero.sword_stacks += 2
            elif rid == 50052:  # 普通瞄具
                hero.atk += 2; hero.sword_stacks += 1
            elif rid == 50044:  # 鹰眼瞄具 (Gold T0!)
                hero.atk += 3; hero.sword_stacks += 2
            elif rid == 50045:  # 忍术飞镖 (Gold T0!)
                hero.atk += 2; hero.sword_stacks += 3

            # Energy system (kw=4)
            elif rid == 50084:  # 能量回收
                hero.energy = min(15, hero.energy + 3)
            elif rid == 50085:  # 电流剑 (ATK+2 when energy>=7!)
                hero.energy = min(15, hero.energy + 4)
            elif rid == 50086:  # 安全气囊 (Defense/Shield)
                hero.defense += 2; hero.energy = min(15, hero.energy + 2)
            elif rid == 50087:  # 电击手套
                hero.energy = min(15, hero.energy + 4); hero.atk += 1
            elif rid == 50088:  # 跃迁引擎
                hero.energy = min(15, hero.energy + 3)
            elif rid == 50089:  # 电流核心
                hero.energy = min(15, hero.energy + 6); hero.atk += 1
            elif rid == 50090:  # 永动机 (Gold T0: +3 energy every round!)
                hero.energy = min(15, hero.energy + 6); hero.atk += 2
            elif rid == 50091:  # 电磁炮 (Gold T0: +burst dmg on challenge!)
                hero.energy = min(15, hero.energy + 4); hero.atk += 2; hero.sword_stacks += 3

            # General utility chips
            elif rid == 50024:  # 肾上腺素-高效
                hero.atk += 2
            elif rid == 50025:  # 额外电池: skill CD -1!
                hero.skill_max_cd = max(1, hero.skill_max_cd - 1)
            elif rid == 50026:  # 会员推荐信
                hero.gold += 4
            elif rid == 50029:  # 魔法秘典
                hero.sword_stacks += 1
            elif rid == 50081:  # 书签 (+2 effect card dmg)
                pass
            elif rid == 50082:  # 磨刀石 (-1 incoming dmg at <=50% HP)
                pass
            elif rid == 50083:  # 循环往复: 3 rounds later grants an official 3-choice chip offer!
                hero.delayed_chip_rounds.append(round_num + 3)
            elif rid == 50092:  # 放大镜 (+1/+1 per crime stack)
                hero.atk += min(3, hero.crime); hero.defense += min(2, hero.crime)
            elif rid == 50093:  # 汉娜人偶 (+gold per round / transfer)
                hero.gold += 3

        def roll_chip_candidates(hero: SimHero, tier: int, sup_lv: int) -> list[int]:
            t_idx = max(0, min(len(upgrade_tiers) - 1, tier - 1))
            weights = upgrade_tiers[t_idx]["relicWeights"]
            total_w = sum(weights) or 100
            picked: list[int] = []
            for slot in range(3):
                if slot == 0 and sup_lv > 0:
                    q = sup_lv
                else:
                    r = rng.randrange(total_w)
                    acc = 0
                    q = 1
                    for qi, wv in enumerate(weights):
                        acc += wv
                        if r < acc:
                            q = qi + 1
                            break
                chosen_id = 0
                for try_q in [q, 1, 2, 3]:
                    cands = [
                        rid for rid in self.rules.relic_pool
                        if rid not in hero.relics and rid not in picked
                        and self.rules.relics[rid]["quality"] == try_q
                        and (
                            self.rules.relics[rid]["keywordType"] == 0
                            or len(hero.relic_keywords) < 2
                            or self.rules.relics[rid]["keywordType"] in hero.relic_keywords
                        )
                    ]
                    if cands:
                        chosen_id = rng.choice(cands)
                        break
                if chosen_id > 0:
                    picked.append(chosen_id)
            return picked

        def offer_chips(hero: SimHero, tier: int, sup_lv: int, fixed_cands: list[int] | None = None, allow_reroll: bool = True) -> int:
            cands = list(fixed_cands) if fixed_cands is not None else roll_chip_candidates(hero, tier, sup_lv)
            if not cands:
                return 0
            for _reroll_try in range(2):
                actions = []
                for idx, rid in enumerate(cands):
                    rcfg = self.rules.relics.get(rid, {})
                    actions.append(
                        {
                            "index": idx,
                            "type": "chip",
                            "itemId": rid,
                            "label": str(rcfg.get("name", f"筹码#{rid}")),
                            "quality": int(rcfg.get("quality", 1)),
                            "cost": 0,
                            "enabled": True,
                        }
                    )
                if allow_reroll and hero.reroll_left > 0 and fixed_cands is None:
                    actions.append(
                        {
                            "index": len(actions),
                            "type": "reroll",
                            "itemId": 0,
                            "label": "刷新筹码",
                            "quality": 0,
                            "cost": 0,
                            "enabled": True,
                        }
                    )
                pick = decide(hero, "ChipSelect", actions)
                if pick < len(cands):
                    rid = cands[pick]
                    grant_relic(hero, rid)
                    return rid
                if allow_reroll and hero.reroll_left > 0 and fixed_cands is None:
                    hero.reroll_left -= 1
                    cands = roll_chip_candidates(hero, tier, sup_lv)
                    if not cands:
                        return 0
                else:
                    rid = cands[0]
                    grant_relic(hero, rid)
                    return rid
            rid = cands[0]
            grant_relic(hero, rid)
            return rid

        def check_clues() -> None:
            nonlocal clue1_granted, boss_revealed, clues_applied_to_boss
            if clue_1067_hits >= 3:
                clues_done.add(1001)
            if clue_1068_kills >= 1:
                clues_done.add(1002)
            if len(mission_done) >= 3:
                clues_done.add(1003)
            if sum(h.level for h in heroes) >= 7:
                clues_done.add(1004)
            if any(h.crime >= 4 for h in heroes):
                clues_done.add(1005)

            if len(clues_done) >= 1 and not clue1_granted:
                clue1_granted = True
                for h in heroes:
                    grant_relic(h, 50097)

            if (len(clues_done) >= 4 or round_num >= 8) and not boss_revealed:
                bm = boss_monster()
                if bm is not None and bm.alive:
                    boss_revealed = True
                    bm.is_boss_revealed = True
                    hp_bonus = int(diff_cfg["bossRevealHpBonus"])
                    clue_n = len(clues_done)
                    clues_applied_to_boss = clue_n
                    bm.max_hp += hp_bonus
                    bm.hp = max(1, bm.max_hp - 20 * clue_n)
                    bm.atk += 3
                    bm.defense = max(0, bm.defense + 10 - 2 * clue_n)
                    culprit = max(heroes, key=lambda h: (h.crime, -h.seat))
                    culprit.true_culprit = True
                    culprit.atk += 2
            elif boss_revealed and len(clues_done) > clues_applied_to_boss:
                # Official 106713/106714: every new clue collected AFTER reveal also deals 20 dmg & -2 DEF!
                bm = boss_monster()
                delta_c = len(clues_done) - clues_applied_to_boss
                clues_applied_to_boss = len(clues_done)
                if bm is not None and bm.alive and delta_c > 0:
                    bm.hp = max(1, bm.hp - 20 * delta_c)
                    bm.defense = max(0, bm.defense - 2 * delta_c)

        def on_monster_killed(killer: SimHero, m: SimMonster) -> None:
            nonlocal progress_penalty, clue_1068_kills, won, clue_1067_hits
            m.alive = False
            killer.gold += m.gold + (3 if m.other_marked else 0)  # 11402 kill bonus +3g!
            if m.monster_id == 1023 and killer.hp > 0:
                killer.hp = min(killer.max_hp, killer.hp + 2)  # 102311 热茶饮品!
            if m.crime > 0:
                killer.crime += m.crime
                if 50092 in killer.relics:
                    killer.atk += 1
                    killer.defense += 1
            if m.monster_id == 1068:
                clue_1068_kills += 1
                killer.crime += 1  # 106811
            if m.monster_id == 1067:
                clue_1067_hits += 1
                killer.crime += 1  # 106711
                if boss_revealed:
                    won = True
                    return
                else:
                    m.alive = True
                    m.hp = m.max_hp

            for mis in self.rules.missions:
                mid = mis["id"]
                if mid in mission_done:
                    continue
                if current_progress() < mis["triggerProgress"]:
                    continue
                if m.monster_id in mis["targetMonsterIds"]:
                    mission_kills[mid] += 1
                    if mission_kills[mid] >= mis["targetCount"]:
                        mission_done.add(mid)
                        if mis["rewardProgressDelta"] < 0:
                            progress_penalty += -mis["rewardProgressDelta"]
                        for h in heroes:
                            offer_chips(h, mis["rewardChipTier"], 0)
            check_clues()

        def on_hero_down(hero: SimHero) -> None:
            nonlocal death_progress
            hero.hp = 0
            hero.deaths += 1
            death_progress += 1
            if hero.true_culprit:
                hero.true_culprit = False
                hero.atk = max(1, hero.atk - 2)
            if 50100 in hero.relics:
                hero.sword_stacks += 1

        def resolve_pk_attack(
            attacker_is_hero: bool,
            hero: SimHero,
            mon: SimMonster,
            allow_counter: bool = True,
        ) -> None:
            nonlocal clue_1067_hits
            if not mon.alive or hero.hp <= 0 or won:
                return

            moses_zero = (hero.hero_id == 125 and mon.moses_marked)
            battle_cost_max = 3 + hero.level
            is_boss_tgt = (mon.monster_id == 1067)

            if attacker_is_hero:
                atk_bonus = 0
                no_counter_card = False
                residue = battle_cost_max
                for _play_iter in range(4):
                    atk_cards = [
                        (idx, cid) for idx, cid in enumerate(hero.hand)
                        if self.rules.cards.get(cid, {}).get("cardType") == 1
                        and self.rules.cards[cid]["cost"] <= residue
                    ]
                    if not atk_cards:
                        break
                    actions = []
                    for slot_i, (h_idx, cid) in enumerate(atk_cards[:6]):
                        ccfg = self.rules.cards[cid]
                        ps = ccfg.get("params") or [1, 3]
                        lo = ps[0] if len(ps) > 0 else 1
                        hi = ps[1] if len(ps) > 1 else lo + 2
                        actions.append(
                            {
                                "index": slot_i,
                                "type": "play_card",
                                "itemId": cid,
                                "label": str(ccfg["name"]),
                                "cost": int(ccfg["cost"]),
                                "a1": lo,
                                "a2": hi,
                                "enabled": True,
                            }
                        )
                    actions.append(
                        {
                            "index": len(actions),
                            "type": "finish_cards",
                            "itemId": 0,
                            "label": "结束出牌",
                            "cost": 0,
                            "enabled": True,
                        }
                    )
                    ft = {
                        "isAttacker": True,
                        "isMonster": True,
                        "isBossTarget": is_boss_tgt,
                        "canCounter": mon.can_counter and not no_counter_card,
                        "mosesZeroMark": moses_zero,
                        "oppHp": mon.hp,
                        "oppMaxHp": mon.max_hp,
                        "oppAtkMax": mon.atk,
                        "oppDefMin": mon.defense,
                        "oppDefMax": mon.defense,
                        "selfAtkMin": hero.atk + hero.temp_atk_bonus + atk_bonus,
                        "selfAtkMax": hero.atk + hero.temp_atk_bonus + atk_bonus,
                        "selfDefMin": hero.defense + hero.temp_def_bonus,
                        "selfDefMax": hero.defense + hero.temp_def_bonus,
                        "residueCost": residue,
                    }
                    pick = decide(hero, "FightCard", actions, ft)
                    if pick >= len(atk_cards[:6]):
                        break
                    h_idx, cid = atk_cards[pick]
                    ccfg = self.rules.cards[cid]
                    ps = ccfg.get("params") or [1, 3]
                    lo = ps[0] if len(ps) > 0 else 1
                    hi = ps[1] if len(ps) > 1 else lo + 2
                    atk_bonus += rng.randint(min(lo, hi), max(lo, hi))
                    residue -= int(ccfg["cost"])
                    hero.hand.pop(h_idx)
                    if cid == 10008:  # 暗影突袭: suppresses counterattack!
                        no_counter_card = True
                    elif cid == 10009 and len(hero.hand) < 8:  # 蓄力 -> adds 10010 全力攻击!
                        hero.hand.append(10010)

                a_die = rng.randint(1, 6)
                d_die = 0 if moses_zero else rng.randint(1, 6)
                # Dynamic authentic chip & hero passive triggers
                dyn_atk = (
                    (2 if (50085 in hero.relics and hero.energy >= 7) else 0)
                    + (min(4, hero.gold // 15) if 50043 in hero.relics else 0)
                    + (3 if (hero.hero_id == 106 and hero.hp * 2 <= hero.max_hp) else 0)  # 10611 可爱即正义!
                    + (min(4, len(hero.hand)) if hero.hero_id == 116 else 0)              # 11611 手牌差加攻!
                )
                energy_burst = (3 if (50091 in hero.relics and hero.energy >= 5) else (2 if (50087 in hero.relics and hero.energy >= 6) else 0))
                culprit_bonus = 2 if hero.true_culprit else 0
                hiro_mark_bonus = 2 if (hero.hero_id == 307 and mon.other_marked) else 0
                extra_dmg = hero.sword_stacks + (3 if mon.other_marked else 0) + (2 if moses_zero else 0) + energy_burst + culprit_bonus + hiro_mark_bonus
                dmg = max(1, (hero.atk + hero.temp_atk_bonus + dyn_atk + atk_bonus + a_die) - (mon.defense + d_die)) + extra_dmg
                mon.hp -= dmg
                mon.damage_taken += dmg
                if hero.hero_id == 307:
                    mon.other_marked = True  # 30714 Hiro PK mark passive!
                if hero.hero_id == 106 and hero.hp < hero.max_hp:
                    heal_hero(hero, max(1, dmg // 2))  # 10601 50% lifesteal!
                if moses_zero and hero.hero_id == 125 and hero.moses_stacks < 3:
                    hero.moses_stacks += 1
                    hero.atk += 2
                if 50085 in hero.relics:
                    hero.energy = min(15, hero.energy + 2)
                if 50099 in hero.relics and hero.bird_stacks < 6:
                    hero.bird_stacks += 1
                    hero.atk += 1
                if mon.monster_id == 1067 and not boss_revealed:
                    clue_1067_hits += 1
                    check_clues()

                if mon.hp <= 0:
                    on_monster_killed(hero, mon)
                    return

                if allow_counter and not no_counter_card and mon.can_counter and mon.alive and hero.hp > 0:
                    resolve_pk_attack(False, hero, mon, allow_counter=False)
            else:
                if hero.iron_maiden_round == round_num:
                    return
                a_die = 0 if moses_zero else rng.randint(1, 6)
                def_bonus = 0
                dodge_card_bonus = 0
                residue = battle_cost_max
                # Authentic multi-card defense phase up to 3+star battle points (mirrors Attack phase!)
                for _def_iter in range(3):
                    def_cards = [
                        (idx, cid) for idx, cid in enumerate(hero.hand)
                        if self.rules.cards.get(cid, {}).get("cardType") == 2
                        and self.rules.cards[cid]["cost"] <= residue
                    ]
                    if not def_cards:
                        break
                    actions = []
                    for slot_i, (h_idx, cid) in enumerate(def_cards[:5]):
                        ccfg = self.rules.cards[cid]
                        ps = ccfg.get("params") or [1, 3]
                        lo = ps[0] if len(ps) > 0 else 1
                        hi = ps[1] if len(ps) > 1 else lo + 2
                        if cid == 10014:
                            lo, hi = 2, 4
                        actions.append(
                            {
                                "index": slot_i,
                                "type": "play_card",
                                "itemId": cid,
                                "label": str(ccfg["name"]),
                                "cost": int(ccfg["cost"]),
                                "a1": lo,
                                "a2": hi,
                                "enabled": True,
                            }
                        )
                    actions.append(
                        {"index": len(actions), "type": "finish_cards", "itemId": 0, "label": "结束出牌", "cost": 0, "enabled": True}
                    )
                    ft = {
                        "isAttacker": False,
                        "isMonster": True,
                        "isBossTarget": is_boss_tgt,
                        "canCounter": False,
                        "dodgeAvail": True,
                        "mosesZeroMark": moses_zero,
                        "oppHp": mon.hp,
                        "oppMaxHp": mon.max_hp,
                        "oppAtkMin": mon.atk,
                        "oppAtkMax": mon.atk,
                        "selfDefMin": hero.defense + hero.temp_def_bonus + def_bonus,
                        "selfDefMax": hero.defense + hero.temp_def_bonus + def_bonus,
                        "bonusDmg": 2 if hero.true_culprit else 0,
                        "flatRed": 1 if (50082 in hero.relics and hero.hp * 2 <= hero.max_hp) else 0,
                        "revealedDie": a_die,
                        "residueCost": residue,
                    }
                    pick = decide(hero, "FightCard", actions, ft)
                    if pick >= len(def_cards[:5]):
                        break
                    h_idx, cid = def_cards[pick]
                    ccfg = self.rules.cards[cid]
                    if cid == 10014:  # 闪避反击
                        dodge_card_bonus += 2
                        def_bonus += 2
                    else:
                        ps = ccfg.get("params") or [1, 3]
                        lo = ps[0] if len(ps) > 0 else 1
                        hi = ps[1] if len(ps) > 1 else lo + 2
                        def_bonus += rng.randint(min(lo, hi), max(lo, hi))
                    residue -= int(ccfg["cost"])
                    hero.hand.pop(h_idx)

                ft_dd = {
                    "isAttacker": False,
                    "isMonster": True,
                    "isBossTarget": is_boss_tgt,
                    "canCounter": False,
                    "dodgeAvail": True,
                    "mosesZeroMark": moses_zero,
                    "oppHp": mon.hp,
                    "oppMaxHp": mon.max_hp,
                    "oppAtkMin": mon.atk,
                    "oppAtkMax": mon.atk,
                    "selfDefMin": hero.defense + hero.temp_def_bonus + def_bonus,
                    "selfDefMax": hero.defense + hero.temp_def_bonus + def_bonus,
                    "bonusDmg": 2 if hero.true_culprit else 0,
                    "flatRed": 1 if (50082 in hero.relics and hero.hp * 2 <= hero.max_hp) else 0,
                    "revealedDie": a_die,
                }
                actions_dd = [
                    {"index": 0, "type": "defend", "itemId": 0, "label": "防御", "enabled": True},
                    {"index": 1, "type": "dodge", "itemId": 0, "label": "闪避", "enabled": True},
                ]
                pick_dd = decide(hero, "FightDefendDodge", actions_dd, ft_dd)
                d_die = rng.randint(1, 6)
                if pick_dd == 1:
                    eff_d = max(d_die, min(6, 1 + hero.moses_stacks + dodge_card_bonus))
                    if eff_d > a_die or eff_d == 6:
                        dmg = 0
                        if hero.hero_id == 125 and hero.moses_stacks < 3:
                            hero.moses_stacks += 1
                            hero.atk += 2
                        if 50065 in hero.relics and hero.dodge_stacks < 4:
                            hero.dodge_stacks += 1
                            hero.atk += 1
                    else:
                        dmg = max(1, mon.atk + a_die) + (2 if hero.true_culprit else 0)
                else:
                    dmg = max(1, (mon.atk + a_die) - (hero.defense + hero.temp_def_bonus + def_bonus + d_die)) + (2 if hero.true_culprit else 0)

                if dmg > 0 and 50082 in hero.relics and hero.hp * 2 <= hero.max_hp:
                    dmg = max(1, dmg - 1)
                if dmg > 0 and hero.shield_block > 0:
                    dmg = 0
                    hero.shield_block = 0

                if dmg > 0:
                    hero.damaged_last_round = True
                    # 10311 鼓起勇气: taking damage immediately clears +3 ATK!
                    if hero.hero_id == 103 and hero.courage_active:
                        hero.courage_active = False
                        hero.atk = max(1, hero.atk - 3)
                    # 11212 璐璐 passive: taking damage -> CD -1 & cure +1!
                    if hero.hero_id == 112:
                        hero.skill_cd = max(0, hero.skill_cd - 1)
                if hero.hero_id == 307:
                    mon.other_marked = True  # 30714 Hiro defend-mark passive!

                hero.hp -= dmg
                if hero.hp <= 0:
                    on_hero_down(hero)
                else:
                    if dmg > 0 and hero.hero_id == 112:
                        heal_hero(hero, 1)
                    if allow_counter and hero.hp > 0:
                        resolve_pk_attack(True, hero, mon, allow_counter=False)

        def maybe_hero_active_skill(hero: SimHero) -> None:
            if hero.skill_cd > 0 or hero.hp <= 0:
                return
            alive_mons = [m for m in monsters if m.alive]
            hid = hero.hero_id

            # ---- Monster-Targeting Skills (verified against PvePlayerSkills.cs!) ----
            # Supports: 114 蓝海晴 (易伤印记), 127 邦妮 (标记产金)
            # DPS:      125 摩西 (破绽零骰), 120 南希露 (远程狙杀), 122 梅加斯 (轨道轰炸),
            #           307 希罗 (正义审判), 115 美咲 (樱花剑气)
            if hid in (114, 127, 125, 120, 122, 307, 115):
                if not alive_mons:
                    return
                mis_ids = active_mission_monster_ids()
                low_hp_ally_nodes = [h.node_id for h in heroes if h.seat != hero.seat and h.hp <= max(3, int(h.max_hp * 0.45))]
                cand_mons = alive_mons[:8]
                if hid == 125 and all(m.moses_marked for m in cand_mons):
                    return
                if hid in (114, 127) and all(m.other_marked for m in cand_mons):
                    return
                actions = []
                for idx, m in enumerate(cand_mons):
                    already = m.moses_marked if hid == 125 else (m.other_marked if hid in (114, 127) else False)
                    threat = any(self.rules.distance(m.node_id, an) <= 4 for an in low_hp_ally_nodes)
                    is_mis = m.monster_id in mis_ids
                    packed = (
                        min(255, max(0, m.atk))
                        | (min(255, max(0, m.defense)) << 8)
                        | (FLAG_TARGET_CAN_COUNTER if m.can_counter else 0)
                        | (FLAG_TARGET_ALREADY_MARKED if already else 0)
                        | (FLAG_TARGET_THREATENS_LOW_HP_ALLY if threat else 0)
                        | (FLAG_TARGET_IS_MISSION if is_mis else 0)
                    )
                    actions.append(
                        {
                            "index": idx,
                            "type": "target_monster",
                            "itemId": m.monster_id,
                            "label": m.name,
                            "quality": m.monster_type,
                            "cost": self.rules.distance(hero.node_id, m.node_id),
                            "a1": m.hp,
                            "a2": m.max_hp,
                            "a3": packed,
                            "enabled": True,
                        }
                    )
                pick = decide(hero, "TargetSelect", actions)
                tgt = cand_mons[min(pick, len(cand_mons) - 1)]
                hero.skill_cd = hero.skill_max_cd

                if hid == 125:
                    tgt.moses_marked = True
                    if hero.moses_stacks >= 2:
                        tgt.hp -= 2 + hero.level
                        if tgt.hp <= 0:
                            on_monster_killed(hero, tgt)
                elif hid == 120:
                    resolve_pk_attack(True, hero, tgt, allow_counter=False)
                elif hid == 122:
                    # 12202 轨道轰炸: scales with star, spell chips & hand size
                    dmg = 5 + hero.level * 3 + hero.sword_stacks + min(4, len(hero.hand) // 2)
                    tgt.hp -= dmg
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
                elif hid == 307:
                    # 30702 正义审判: 3 direct hits + remote follow-up if marked
                    dmg = 3 + hero.level * 2 + (3 if tgt.other_marked else 0)
                    tgt.hp -= dmg
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
                    elif self.rules.distance(hero.node_id, tgt.node_id) <= 8:
                        resolve_pk_attack(True, hero, tgt, allow_counter=False)
                elif hid == 115:
                    # 11502 樱花裂空斩: direct dmg + stacking sword aura (+1 ATK up to 4)
                    if hero.misaki_stacks < 4:
                        hero.misaki_stacks += 1
                        hero.atk += 1
                    dmg = 3 + hero.level * 2 + hero.misaki_stacks
                    tgt.hp -= dmg
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
                elif hid == 114:
                    # 11402 蓝海晴 虚弱印记: +dmg taken & +3g on kill
                    tgt.other_marked = True
                    tgt.hp -= 2 + hero.level
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
                elif hid == 127:
                    # 12702 邦妮 隐匿行动: mark + gold income (fuels ATM!)
                    tgt.other_marked = True
                    marked_cnt = sum(1 for m in alive_mons if m.other_marked)
                    hero.gold += min(6, 2 * max(1, marked_cnt))
                return

            # ---- Support Ally / Utility Skills ----
            if hid == 107:
                # 10702 恋: shield lowest-HP DPS/ally + grant battle card!
                alive_allies = [h for h in heroes if h.hp > 0]
                if alive_allies:
                    hero.skill_cd = hero.skill_max_cd
                    # Prioritize injured or DPS seat for shield + card
                    tgt_h = min(alive_allies, key=lambda h: (h.hp / float(max(1, h.max_hp)), 0 if h.role == "dps" else 1))
                    tgt_h.shield_block = 1
                    heal_hero(tgt_h, 2)
                    dps_need_card = [h for h in alive_allies if h.role == "dps" and len(h.hand) < 8]
                    card_tgt = min(dps_need_card, key=lambda h: len(h.hand)) if dps_need_card else tgt_h
                    if len(card_tgt.hand) < 8:
                        card_tgt.hand.append(rng.choice(self.rules.battle_pool))
            elif hid == 112:
                # 11202 璐璐: heal lowest-HP ally (+4 HP, prioritizing injured ally/DPS)
                injured = [h for h in heroes if h.hp > 0 and h.hp < h.max_hp]
                if injured:
                    hero.skill_cd = hero.skill_max_cd
                    tgt_h = min(injured, key=lambda h: (h.hp / float(max(1, h.max_hp)), 0 if h.role == "dps" else 1))
                    heal_hero(tgt_h, 4)
            elif hid == 101:
                # 10101 帕露南: remote shop + gold + ATM opportunity!
                hero.skill_cd = hero.skill_max_cd
                hero.gold += 3
                open_pve_shop(hero)
            elif hid == 102:
                # 10201 芬妮: event income + extra event
                hero.skill_cd = hero.skill_max_cd
                hero.extra_event_round = round_num
                hero.gold += 3
            elif hid == 103:
                # 10301 阿兰娜: Iron Maiden shield (1 round invulnerable)
                hero.skill_cd = hero.skill_max_cd
                hero.iron_maiden_round = round_num
            elif hid == 108:
                # 10801 米米: restock hand (+1 battle card + gold)
                hero.skill_cd = hero.skill_max_cd
                if len(hero.hand) < 8:
                    hero.hand.append(rng.choice(self.rules.battle_pool))
                hero.gold += 2
            elif hid == 126:
                # 12602 真梦梓: team card draw (DPS gets battle cards; Supports get defense/heal cards to survive!)
                hero.skill_cd = hero.skill_max_cd
                sup_safe_cards = [10002, 10004, 10006, 20014, 21033, 21005, 20005, 21002]
                for h in heroes:
                    if h.hp > 0 and len(h.hand) < 8:
                        if h.role == "dps":
                            h.hand.append(rng.choice(self.rules.battle_pool))
                        else:
                            h.hand.append(rng.choice(sup_safe_cards if rng.random() < 0.65 else self.rules.effect_pool))
            elif hid == 308:
                # 30802 樱羽艾玛: discover card (heals/defends injured ally, else grants battle card + +2 temp ATK to DPS!)
                hero.skill_cd = hero.skill_max_cd
                injured = [h for h in heroes if h.hp > 0 and h.hp <= max(6, int(h.max_hp * 0.55))]
                if injured:
                    tgt_inj = min(injured, key=lambda h: h.hp / float(max(1, h.max_hp)))
                    if len(tgt_inj.hand) < 8:
                        tgt_inj.hand.append(rng.choice([10004, 10006, 20014, 21033]))  # Discover defend/heal card!
                    tgt_inj.temp_def_bonus += 2
                else:
                    dps_alive = [h for h in heroes if h.hp > 0 and h.role == "dps"]
                    tgt_h = max(dps_alive, key=lambda h: h.atk) if dps_alive else hero
                    tgt_h.temp_atk_bonus += 2
                    if len(tgt_h.hand) < 8:
                        tgt_h.hand.append(rng.choice(self.rules.battle_pool))
            elif hid == 123:
                # 12302 姬梦朝: heal + overflow ATK buff to DPS
                hero.skill_cd = hero.skill_max_cd
                dps_alive = [h for h in heroes if h.hp > 0 and h.role == "dps"]
                tgt_h = min(dps_alive, key=lambda h: h.hp) if dps_alive else hero
                tgt_h.hp = min(tgt_h.max_hp, tgt_h.hp + 3)
                tgt_h.temp_atk_bonus += 2
            elif hid == 124:
                # 12402 照: copy 50% of strongest ally's ATK/DEF
                hero.skill_cd = hero.skill_max_cd
                best_ally = max(heroes, key=lambda h: h.atk)
                hero.temp_atk_bonus += max(2, best_ally.atk // 2)
                hero.temp_def_bonus += max(1, best_ally.defense // 2)
            # ---- Self-Buff DPS Skills ----
            elif hid == 113:
                hero.skill_cd = hero.skill_max_cd
                heal_hero(hero, 2)
                hero.temp_atk_bonus += 4
            elif hid == 116:
                hero.skill_cd = hero.skill_max_cd
                for _ in range(3):
                    if len(hero.hand) < 8:
                        hero.hand.append(rng.choice(self.rules.battle_pool))
            elif hid == 119:
                hero.skill_cd = hero.skill_max_cd
                hero.unstoppable_round = round_num
            elif hid == 104:
                hero.skill_cd = hero.skill_max_cd
                hero.double_card_round = round_num
                hero.temp_atk_bonus += 2
                if len(hero.hand) < 8:
                    hero.hand.append(rng.choice(self.rules.effect_pool))
            else:
                hero.skill_cd = hero.skill_max_cd
                hero.temp_atk_bonus += 2

        def maybe_play_effect_card(hero: SimHero) -> int:
            """
            Plays real 82016 effect cards using exact map82016_rules.json IDs:
              - 20005 遥控骰子 -> MoveDice 1..6
              - 20014 汉堡(+4), 21033 甜甜圈(+5), 21006 奢华大餐(+3hp/+3g), 20002 巧克力蛋糕(+2)
              - 21001 轨道炮(6dmg/5r), 21013 对怪板砖(5dmg/3r), 21007 定向爆破(4dmg x2/6r), 21012 对怪激光(3dmg/6r)
              - 21034 突击挑战 (teleport & strike Boss/Mission monster within 6 tiles!)
              - 21008 支援 (teleport to ally near Revealed Boss!)
              - 21004 王之力(+5 ATK), 20008 狂暴(+3 ATK), 21032 鼓舞(+2 ATK), 21005 岿然不动(+6 DEF), 21003 加急加快(+1d6 move)
            """
            if hero.hp <= 0 or not hero.hand:
                return 0
            plays_allowed = 2 if hero.double_card_round == round_num else 1
            fixed_roll = 0
            bm = boss_monster()

            def _after_effect_card() -> None:
                hero.effect_cards_used += 1
                if 50035 in hero.relics and hero.effect_cards_used % 2 == 0:
                    hero.gold += 3

            for _ in range(plays_allowed):
                if hero.hp <= 0 or not hero.hand or won:
                    break

                # 1) Heal cards proactively (Supports/low-HP heroes never sit hurt!)
                if hero.hp <= hero.max_hp - 2 or (len(hero.hand) >= 7 and 21006 in hero.hand):
                    heal_map = {21033: 5, 20014: 4, 21006: 3, 20002: 2}
                    h_idx = next((i for i, cid in enumerate(hero.hand) if cid in heal_map), -1)
                    if h_idx >= 0:
                        cid = hero.hand.pop(h_idx)
                        heal_hero(hero, heal_map[cid])
                        if cid == 21006:
                            hero.gold += 3
                        _after_effect_card()
                        continue

                # 1b) 20011 方向抉择: reverse direction when facing away from Revealed Boss (DPS) or FillingStation (can_star)!
                dir_idx = next((i for i, cid in enumerate(hero.hand) if cid == 20011), -1)
                if dir_idx >= 0:
                    target_node = None
                    if boss_revealed and bm is not None and bm.alive and hero.role == "dps":
                        target_node = bm.node_id
                    elif hero.level < 3 and hero.gold >= next_star_gold(hero.level):
                        star_nodes = [nid for nid, nd in self.rules.nodes.items() if int(nd["type"]) in (1, 2)]
                        if star_nodes:
                            target_node = min(star_nodes, key=lambda nid: self.rules.distance(hero.node_id, nid))
                    if target_node is not None:
                        fwd_opts = [x for x in self.rules.adj[hero.node_id] if x != hero.from_node]
                        fwd_best = min((self.rules.distance(x, target_node) for x in fwd_opts), default=99)
                        back_d = self.rules.distance(hero.from_node, target_node)
                        if back_d + 1 < fwd_best:
                            hero.hand.pop(dir_idx)
                            # Flip facing so next move heads directly back through from_node!
                            hero.from_node = fwd_opts[0] if fwd_opts else hero.node_id
                            _after_effect_card()
                            continue

                # 1c) 21002 你有我有: draw cards for self & teammate to clear effect slot and fuel battle cards!
                share_idx = next((i for i, cid in enumerate(hero.hand) if cid == 21002), -1)
                if share_idx >= 0:
                    hero.hand.pop(share_idx)
                    if len(hero.hand) < 8:
                        hero.hand.append(rng.choice(self.rules.battle_pool))
                    ally_low = min([h for h in heroes if h.seat != hero.seat and h.hp > 0] or [hero], key=lambda h: (0 if h.role == "dps" else 1, len(h.hand)))
                    if len(ally_low.hand) < 8:
                        ally_low.hand.append(rng.choice(self.rules.battle_pool))
                    _after_effect_card()
                    continue

                # 2) Remote dice (20005 遥控骰子 -> exact MoveDice decision!)
                dice_idx = next((i for i, cid in enumerate(hero.hand) if cid == 20005), -1)
                if dice_idx >= 0 and fixed_roll == 0:
                    actions = []
                    for pt in range(1, 7):
                        land_id, flags, m_here = preview_branch_path(hero.node_id, hero.from_node, pt, hero)
                        lt = int(self.rules.nodes[land_id]["type"])
                        actions.append(
                            {
                                "index": pt - 1,
                                "type": "dice",
                                "itemId": pt,
                                "label": f"{pt}点·{self.rules.land_type_names.get(lt, '格')}",
                                "cost": pt,
                                "a1": land_id,
                                "a2": lt,
                                "a3": flags,
                                "f1": float(m_here.hp) if m_here else 0.0,
                                "f2": float(m_here.atk) if m_here else 0.0,
                                "f3": quick_tile_lookahead(land_id, hero),
                                "enabled": True,
                            }
                        )
                    pick = decide(hero, "MoveDice", actions)
                    hero.hand.pop(dice_idx)
                    _after_effect_card()
                    fixed_roll = max(1, min(6, pick + 1))
                    continue

                # 3) 21034 突击挑战: jump & strike Revealed Boss or active Mission monster within 6 tiles (when safe!)
                rush_idx = next((i for i, cid in enumerate(hero.hand) if cid == 21034), -1)
                if rush_idx >= 0 and hero.hp >= max(6, int(hero.max_hp * 0.55)):
                    mis_ids = active_mission_monster_ids()
                    rush_cands = [
                        m for m in monsters
                        if m.alive and self.rules.distance(hero.node_id, m.node_id) <= 6
                        and ((m.monster_id == 1067 and boss_revealed) or (m.monster_id in mis_ids and hero.role == "dps"))
                    ]
                    if rush_cands:
                        tgt = min(rush_cands, key=lambda m: (0 if m.monster_id == 1067 else 1, m.hp))
                        hero.hand.pop(rush_idx)
                        hero.from_node = hero.node_id
                        hero.node_id = tgt.node_id
                        _after_effect_card()
                        resolve_pk_attack(True, hero, tgt, allow_counter=True)
                        continue

                # 4) Direct damage effect cards with exact ranges & damage (21001/21013/21007/21012)
                dmg_specs = [(21001, 5, 6, 1), (21013, 3, 5, 1), (21007, 6, 4, 2), (21012, 6, 3, 1)]
                played_dmg = False
                mis_ids = active_mission_monster_ids()
                for card_id, rng_lim, base_dmg, max_tgts in dmg_specs:
                    c_idx = next((i for i, cid in enumerate(hero.hand) if cid == card_id), -1)
                    if c_idx < 0:
                        continue
                    in_rng = [m for m in monsters if m.alive and self.rules.distance(hero.node_id, m.node_id) <= rng_lim]
                    if not in_rng:
                        continue
                    hero.hand.pop(c_idx)
                    in_rng.sort(key=lambda m: (0 if (m.monster_id == 1067 and boss_revealed) else (1 if m.monster_id in mis_ids else 2), m.hp))
                    eff_dmg = base_dmg + (2 if 50081 in hero.relics else 0)
                    for tgt in in_rng[:max_tgts]:
                        tgt.hp -= eff_dmg
                        tgt.damage_taken += eff_dmg
                        if tgt.hp <= 0:
                            on_monster_killed(hero, tgt)
                            if won:
                                break
                    _after_effect_card()
                    played_dmg = True
                    break
                if played_dmg:
                    continue

                # 5) Combat buff / Mobility cards when Boss is revealed or near monster
                if boss_revealed and bm is not None and bm.alive:
                    db = self.rules.distance(hero.node_id, bm.node_id)
                    # 21008 支援: teleport to an ally closer to Revealed Boss!
                    sup_idx = next((i for i, cid in enumerate(hero.hand) if cid == 21008), -1)
                    if sup_idx >= 0 and db > 4:
                        closer_allies = [h for h in heroes if h.seat != hero.seat and h.hp > 0 and self.rules.distance(h.node_id, bm.node_id) + 2 < db]
                        if closer_allies:
                            ally = min(closer_allies, key=lambda h: self.rules.distance(h.node_id, bm.node_id))
                            hero.hand.pop(sup_idx)
                            hero.from_node = hero.node_id
                            hero.node_id = ally.node_id
                            _after_effect_card()
                            continue
                    # 21004 王之力 (-4 HP, +5 ATK — only when HP >= 9!), 20008 狂暴 (+3 ATK), 21032 鼓舞 (+2 ATK to strongest DPS)
                    if db <= 7:
                        for buff_id, atk_add, is_team in [(21004, 5, False), (20008, 3, False), (21032, 2, True)]:
                            b_idx = next((i for i, cid in enumerate(hero.hand) if cid == buff_id), -1)
                            if b_idx >= 0:
                                if buff_id == 21004 and hero.hp < 9:
                                    continue
                                hero.hand.pop(b_idx)
                                if buff_id == 21004:
                                    hero.hp -= 4
                                if is_team:
                                    dps_t = max([h for h in heroes if h.hp > 0], key=lambda h: (1 if h.role == "dps" else 0, h.atk))
                                    dps_t.temp_atk_bonus += atk_add
                                else:
                                    hero.temp_atk_bonus += atk_add
                                _after_effect_card()
                                played_dmg = True
                                break
                        if played_dmg:
                            continue
                # 21005 岿然不动 (+6 DEF when low HP or Support) / 20006 以毒攻毒 / 21003 加急加快 / 21032 鼓舞
                if hero.hp <= hero.max_hp * 0.75 or hero.role == "support":
                    def_idx = next((i for i, cid in enumerate(hero.hand) if cid == 21005), -1)
                    if def_idx >= 0:
                        hero.hand.pop(def_idx)
                        hero.temp_def_bonus += 6
                        _after_effect_card()
                        continue
                if hero.hp >= 9 and boss_revealed and bm is not None and bm.alive and self.rules.distance(hero.node_id, bm.node_id) <= 6:
                    poi_idx = next((i for i, cid in enumerate(hero.hand) if cid == 20006), -1)
                    if poi_idx >= 0:
                        hero.hand.pop(poi_idx)
                        hero.hp -= 2
                        bm.hp -= 3 + (2 if 50081 in hero.relics else 0)
                        bm.damage_taken += 3
                        if bm.hp <= 0:
                            on_monster_killed(hero, bm)
                        _after_effect_card()
                        continue
                # Prevent 8/8 hand clog: unload 鼓舞/狂暴/路障 when hand >= 6 (never suicide 王之力)
                if len(hero.hand) >= 6:
                    for clog_id in (21032, 20008, 20010):
                        ci = next((i for i, cid in enumerate(hero.hand) if cid == clog_id), -1)
                        if ci >= 0:
                            hero.hand.pop(ci)
                            if clog_id == 21032:
                                dps_t = max([h for h in heroes if h.hp > 0], key=lambda h: (1 if h.role == "dps" else 0, h.atk))
                                dps_t.temp_atk_bonus += 2
                            elif clog_id == 20008:
                                hero.temp_atk_bonus += 3
                            _after_effect_card()
                            played_dmg = True
                            break
                    if played_dmg:
                        continue
                spd_idx = next((i for i, cid in enumerate(hero.hand) if cid == 21003), -1)
                if spd_idx >= 0 and fixed_roll == 0:
                    hero.hand.pop(spd_idx)
                    _after_effect_card()
                    fixed_roll = rng.randint(1, 6) + rng.randint(1, 6)
                    continue
                break
            return fixed_roll

        def simulate_straight_land(start: int, prev: int, steps_cnt: int) -> int:
            cur, frm = start, prev
            for _ in range(steps_cnt):
                opts = [x for x in self.rules.adj[cur] if x != frm]
                if not opts:
                    break
                nxt = opts[0]
                frm, cur = cur, nxt
            return cur

        def preview_branch_path(start_node: int, prev_node: int, steps_cnt: int, hero: SimHero) -> tuple[int, int, SimMonster | None]:
            """
            Traces a branch forward up to `steps_cnt` tiles and returns:
              (landing_node_id, packed_tile_flags, monster_encountered_on_branch)
            """
            bm = boss_monster()
            mis_ids = active_mission_monster_ids()
            cur, frm = start_node, prev_node
            start_boss_dist = self.rules.distance(prev_node, bm.node_id) if (bm is not None and bm.alive) else 99
            mis_mons = [m for m in monsters if m.alive and m.monster_id in mis_ids]
            start_mis_dist = min((self.rules.distance(prev_node, m.node_id) for m in mis_mons), default=99)

            pass_star = False
            pass_shop = False
            pass_boss = False
            pass_mis = False
            pass_mon = False
            best_mon: SimMonster | None = None

            # Inspect tiles traversed (including start_node if steps_cnt==0)
            n_check = max(1, steps_cnt)
            for s_i in range(n_check):
                if s_i > 0:
                    opts = [x for x in self.rules.adj[cur] if x != frm]
                    if not opts:
                        break
                    frm, cur = cur, opts[0]
                lt = int(self.rules.nodes[cur]["type"])
                if lt in (1, 2):
                    pass_star = True
                elif lt == 22:
                    pass_shop = True
                m_here = next((m for m in monsters if m.alive and m.node_id == cur), None)
                if m_here is not None:
                    pass_mon = True
                    if m_here.monster_id == 1067:
                        pass_boss = True
                        best_mon = m_here
                    elif m_here.monster_id in mis_ids:
                        pass_mis = True
                        if best_mon is None:
                            best_mon = m_here
                    elif best_mon is None:
                        best_mon = m_here

            end_lt = int(self.rules.nodes[cur]["type"])
            end_boss_dist = self.rules.distance(cur, bm.node_id) if (bm is not None and bm.alive) else 99
            end_mis_dist = min((self.rules.distance(cur, m.node_id) for m in mis_mons), default=99)

            flags = 0
            if best_mon is not None:
                flags |= FLAG_TILE_HAS_MONSTER
            if pass_mon:
                flags |= FLAG_TILE_PASS_MONSTER
            if pass_star:
                flags |= FLAG_TILE_PASS_STOP
            if pass_shop:
                flags |= FLAG_TILE_PASS_SHOP
            if end_lt == 17:
                flags |= FLAG_TILE_HAS_HAZARD
            if pass_boss:
                flags |= FLAG_TILE_PASS_BOSS
            if pass_mis:
                flags |= FLAG_TILE_PASS_MISSION
            if end_boss_dist < start_boss_dist:
                flags |= FLAG_TILE_CLOSER_BOSS
            if end_mis_dist < start_mis_dist:
                flags |= FLAG_TILE_CLOSER_MISSION
            return cur, flags, best_mon

        def quick_tile_lookahead(land_id: int, hero: SimHero, first_step_node: int | None = None) -> float:
            best = 0.0
            can_star = hero.level < 3 and hero.gold >= next_star_gold(hero.level)
            dps_needy = any(h.role == "dps" and h.level < 3 and next_star_gold(h.level) > h.gold for h in heroes)
            bm = boss_monster()
            is_sup = (hero.role == "support")
            sup_low = is_sup and hero.hp <= max(8, int(hero.max_hp * 0.68))
            hero_low = hero.hp <= max(6, int(hero.max_hp * 0.50))

            if boss_revealed and bm is not None and bm.alive:
                db = self.rules.distance(land_id, bm.node_id)
                if first_step_node is not None:
                    db = min(db, self.rules.distance(first_step_node, bm.node_id))
                if not is_sup and not hero_low:
                    best = max(best, 9.0 / (1.0 + 0.28 * db))
                elif is_sup and not sup_low:
                    best = max(best, 4.5 / (1.0 + 0.35 * db))
            else:
                mis_ids = active_mission_monster_ids()
                for m in monsters:
                    if m.alive and (m.monster_id in mis_ids or (m.monster_id == 1067 and clue_1067_hits < 3)):
                        dm = self.rules.distance(land_id, m.node_id)
                        if dm <= 7:
                            best = max(best, (4.0 if not is_sup else 1.4) / (1.0 + 0.35 * dm))

            for nid, nd in self.rules.nodes.items():
                d = self.rules.distance(land_id, nid)
                if 1 <= d <= 5:
                    lt = int(nd["type"])
                    v = 0.0
                    if lt in (1, 2):
                        v = 5.8 if can_star else (3.0 if (sup_low or hero_low) else 0.5)
                    elif lt == 20 and (sup_low or hero_low):
                        v = 6.2  # Injured hero routes toward Heal tile!
                    elif lt == 21 and not is_sup and not hero_low:
                        v = 7.2 if boss_revealed else 3.6  # DPS routes toward MonsterPursuit Boss teleport!
                    elif lt == 22 and is_sup and dps_needy and hero.gold >= 5:
                        v = 4.5  # Support ATM route!
                    elif lt == 24 and hero.gold >= 10 and (not is_sup or not dps_needy):
                        v = 2.6
                    elif lt == 22 and hero.gold >= 6:
                        v = 1.7
                    elif lt in (12, 14, 15):
                        v = 1.4
                    best = max(best, v / (1.0 + 0.25 * d))

            # Stability-first threat radius check: injured Supports/heroes avoid ending within 1-4 tiles of lethal monsters!
            if sup_low or hero_low:
                danger = 0.0
                for m in monsters:
                    if not m.alive:
                        continue
                    if m.monster_id == 1067 and not boss_revealed and hero.crime == 0:
                        continue
                    if m.monster_id == 1068 and not boss_revealed and m.damage_taken < 5 and hero.crime == 0:
                        continue
                    dm = self.rules.distance(land_id, m.node_id)
                    threat_r = 5 if m.is_boss_revealed else 4
                    if dm <= threat_r:
                        max_in = m.atk + 6 - (hero.defense + 1) + (2 if hero.true_culprit else 0)
                        if max_in >= hero.hp:
                            danger = max(danger, (6.5 if m.is_boss_revealed else 4.2) / (1.0 + 0.35 * dm))
                best -= danger

            return round(best, 3)

        def open_pve_shop(hero: SimHero) -> None:
            nonlocal total_transfers
            if hero.hp <= 0:
                return
            if hero.hero_id == 101:
                hero.gold += 1
            goods = [rng.choice(self.rules.effect_pool), rng.choice(self.rules.effect_pool), rng.choice(self.rules.battle_pool)]
            if hero.hero_id == 101:
                goods.append(rng.choice(self.rules.battle_pool))
            prices = [1 if (hero.hero_id == 101 and rng.random() < 0.15) else (0 if rng.random() < 0.08 else 3) for _ in goods]
            sold = [False] * len(goods)
            for _buy_iter in range(2):
                actions = []
                for idx, cid in enumerate(goods):
                    can_b = (not sold[idx]) and hero.gold >= prices[idx] and len(hero.hand) < 8
                    actions.append(
                        {
                            "index": idx,
                            "type": "buy_card",
                            "itemId": cid,
                            "label": str(self.rules.cards.get(cid, {}).get("name", f"卡#{cid}")),
                            "cost": prices[idx],
                            "enabled": can_b,
                        }
                    )
                actions.append(
                    {"index": len(goods), "type": "skip_shop", "itemId": 0, "label": "留钱离开", "cost": 0, "enabled": True}
                )
                pick = decide(hero, "ShopBuy", actions)
                if pick >= len(goods) or sold[pick] or hero.gold < prices[pick] or len(hero.hand) >= 8:
                    break
                sold[pick] = True
                hero.gold -= prices[pick]
                hero.hand.append(goods[pick])

            # Role-Coordinated Official ATM Star-Coin Transfer (5g per transfer, PveB3Shop.cs)
            # Seats 1-2 Supports aggressively feed Seats 3-4 DPS Carries so Carries rush 2★/3★!
            if hero.role == "support":
                for _tx in range(2):
                    needy_dps = [
                        h for h in heroes
                        if h.role == "dps" and h.level < 3 and next_star_gold(h.level) > h.gold
                    ]
                    if not needy_dps:
                        break
                    # Support keeps star-up gold ONLY if about to star up to ★1, otherwise feeds DPS first!
                    min_reserve = next_star_gold(hero.level) if (hero.level == 0 and hero.gold >= next_star_gold(0)) else 3
                    if hero.gold - 5 >= min_reserve or (hero.level >= 1 and hero.gold >= 8):
                        tgt = min(needy_dps, key=lambda h: (h.level, next_star_gold(h.level) - h.gold))
                        hero.gold -= 5
                        tgt.gold += 5
                        hero.transfer_count += 1
                        total_transfers += 1
                        if 50098 in hero.relics and hero.transfer_count % 2 == 0:
                            hero.atk += 1
                        if 50041 in hero.relics:
                            hero.gold += 2
                    else:
                        break
            else:
                # DPS only transfers surplus gold when already ★3 or well above next star
                if hero.gold >= 10 and (hero.level >= 3 or hero.gold - 5 >= next_star_gold(hero.level) + 5):
                    needy = [h for h in heroes if h.seat != hero.seat and h.level < 3 and next_star_gold(h.level) > h.gold]
                    if needy:
                        # Prefer the other DPS carry first, then Supports
                        tgt = min(needy, key=lambda h: (0 if h.role == "dps" else 1, next_star_gold(h.level) - h.gold))
                        hero.gold -= 5
                        tgt.gold += 5
                        hero.transfer_count += 1
                        total_transfers += 1

        def handle_filling_upgrade(hero: SimHero, is_pass: bool) -> bool:
            """Returns True if hero stopped on the station."""
            need = next_star_gold(hero.level)
            can_up = hero.level < 3 and hero.gold >= need
            if is_pass:
                if not can_up:
                    return False
                actions = [
                    {"index": 0, "type": "stop_upgrade", "itemId": hero.node_id, "label": "停留升星", "enabled": True},
                    {"index": 1, "type": "continue_move", "itemId": hero.node_id, "label": "继续前进", "enabled": True},
                ]
                pick = decide(hero, "FillingStation", actions)
                if pick != 0:
                    return False
            # Authentic TutorialLandFillingStation.Stay: stopping on FillingStation/Born ALWAYS heals +2 HP!
            heal_hero(hero, 2)
            if hero.level < 3 and hero.gold >= need:
                hero.gold -= need
                hero.level += 1
                # Authentic PVE Lv6 star-up effects (Support gets star1 +10g refund; DPS gets ATK/HP scaling!)
                if hero.role == "support":
                    if hero.level == 1:
                        hero.gold += 10  # PveNurture star1 gold+10 maxhp+2 (verified in pve.log!)
                        hero.max_hp += 2
                    else:
                        hero.max_hp += 2
                        hero.atk += 1
                        hero.defense += 1
                else:
                    hero.max_hp += 2
                    hero.atk += 2
                    hero.defense += 1
                hero.reroll_left = min(4, hero.reroll_left + 1)
                offer_chips(hero, hero.level, hero.level)
                check_clues()
            return True

        def move_hero(hero: SimHero, roll_pts: int) -> None:
            extra = (
                (1 if hero.unsolved_active else 0)
                + (2 if hero.true_culprit else 0)
                + (2 + hero.transfer_count // 2 if 50098 in hero.relics else 0)
                + (1 if 50004 in hero.relics else 0)
                + (2 if 50005 in hero.relics else 0)
                + (3 if 50006 in hero.relics else 0)
            )
            steps_left = max(1, roll_pts + extra)
            hero.move_points_accum += steps_left
            if 50036 in hero.relics and hero.move_points_accum >= 8:
                hero.move_points_accum -= 8
                hero.gold += 3

            extra_moves_gained = 0
            mis_ids = active_mission_monster_ids()
            while steps_left > 0 and hero.hp > 0 and not won:
                opts = [x for x in self.rules.adj[hero.node_id] if x != hero.from_node]
                if not opts:
                    opts = list(self.rules.adj[hero.node_id])
                if len(opts) > 1:
                    actions = []
                    for idx, nxt in enumerate(opts):
                        land_id, flags, m_here = preview_branch_path(nxt, hero.node_id, steps_left, hero)
                        lt = int(self.rules.nodes[land_id]["type"])
                        if (flags & FLAG_TILE_PASS_STOP) != 0 and hero.level < 3 and hero.gold >= next_star_gold(hero.level):
                            lt = 2
                        actions.append(
                            {
                                "index": idx,
                                "type": "fork_landing",
                                "itemId": land_id,
                                "label": f"岔路{idx + 1}·{self.rules.land_type_names.get(lt, '格')}",
                                "cost": steps_left,
                                "a1": nxt,
                                "a2": lt,
                                "a3": flags,
                                "f1": float(m_here.hp) if m_here else 0.0,
                                "f2": float(m_here.atk) if m_here else 0.0,
                                "f3": quick_tile_lookahead(land_id, hero, first_step_node=nxt),
                                "enabled": True,
                            }
                        )
                    pick = decide(hero, "ForkRoute", actions)
                    nxt = opts[min(pick, len(opts) - 1)]
                else:
                    nxt = opts[0]

                hero.from_node = hero.node_id
                hero.node_id = nxt
                steps_left -= 1

                lt = int(self.rules.nodes[hero.node_id]["type"])
                m_on = next((m for m in monsters if m.alive and m.node_id == hero.node_id), None)

                # 11902 无可阻挡: damages traversed monsters with no counter encounter!
                if hero.unstoppable_round == round_num and m_on is not None:
                    m_on.hp -= 2 + hero.atk + hero.temp_atk_bonus
                    if m_on.hp <= 0:
                        on_monster_killed(hero, m_on)
                        if won:
                            return
                    continue

                if m_on is not None and steps_left > 0:
                    ft = {
                        "isAttacker": True,
                        "isMonster": True,
                        "isBossTarget": m_on.monster_id == 1067,
                        "canCounter": m_on.can_counter,
                        "canSkip": True,
                        "mosesZeroMark": hero.hero_id == 125 and m_on.moses_marked,
                        "oppHp": m_on.hp,
                        "oppMaxHp": m_on.max_hp,
                        "oppAtkMin": m_on.atk,
                        "oppAtkMax": m_on.atk,
                        "oppDefMin": m_on.defense,
                        "oppDefMax": m_on.defense,
                        "selfAtkMin": hero.atk + hero.temp_atk_bonus,
                        "selfAtkMax": hero.atk + hero.temp_atk_bonus,
                        "selfDefMin": hero.defense + hero.temp_def_bonus,
                        "selfDefMax": hero.defense + hero.temp_def_bonus,
                        "bonusDmg": 2 if hero.true_culprit else 0,
                        "flatRed": 1 if (50082 in hero.relics and hero.hp * 2 <= hero.max_hp) else 0,
                    }
                    ch_flags = FLAG_TARGET_IS_MISSION if m_on.monster_id in mis_ids else 0
                    actions_ch = [
                        {"index": 0, "type": "challenge", "itemId": m_on.monster_id, "label": "攻击!", "a3": ch_flags, "enabled": True},
                        {"index": 1, "type": "skip_challenge", "itemId": 0, "label": "放过", "enabled": True},
                    ]
                    if decide(hero, "FightChallenge", actions_ch, ft) == 0:
                        resolve_pk_attack(True, hero, m_on, allow_counter=True)
                        if hero.hp <= 0 or won:
                            return

                if steps_left > 0:
                    if lt in (1, 2):
                        if hero.hero_id == 119:
                            hero.skill_cd = max(0, hero.skill_cd - 2)  # 11912 蓄势待发!
                        if handle_filling_upgrade(hero, is_pass=True):
                            return
                    elif lt == 22:
                        open_pve_shop(hero)

            if hero.hp <= 0 or won:
                return
            lt = int(self.rules.nodes[hero.node_id]["type"])
            m_on = next((m for m in monsters if m.alive and m.node_id == hero.node_id), None)

            if lt == 19 and m_on is None:
                mw = diff_cfg["monsterTileWeights"]
                mids = list(mw.keys())
                ws = [mw[k] for k in mids]
                mid = int(rng.choices(mids, weights=ws, k=1)[0])
                m_on = spawn_monster(mid, hero.node_id, self.rules.adj[hero.node_id][0])

            if m_on is not None and m_on.alive:
                ft = {
                    "isAttacker": True,
                    "isMonster": True,
                    "isBossTarget": m_on.monster_id == 1067,
                    "canCounter": m_on.can_counter,
                    "canSkip": True,
                    "mosesZeroMark": hero.hero_id == 125 and m_on.moses_marked,
                    "oppHp": m_on.hp,
                    "oppMaxHp": m_on.max_hp,
                    "oppAtkMin": m_on.atk,
                    "oppAtkMax": m_on.atk,
                    "oppDefMin": m_on.defense,
                    "oppDefMax": m_on.defense,
                    "selfAtkMin": hero.atk + hero.temp_atk_bonus,
                    "selfAtkMax": hero.atk + hero.temp_atk_bonus,
                    "selfDefMin": hero.defense + hero.temp_def_bonus,
                    "selfDefMax": hero.defense + hero.temp_def_bonus,
                    "bonusDmg": 2 if hero.true_culprit else 0,
                    "flatRed": 1 if (50082 in hero.relics and hero.hp * 2 <= hero.max_hp) else 0,
                }
                ch_flags = FLAG_TARGET_IS_MISSION if m_on.monster_id in mis_ids else 0
                actions_ch = [
                    {"index": 0, "type": "challenge", "itemId": m_on.monster_id, "label": "攻击!", "a3": ch_flags, "enabled": True},
                    {"index": 1, "type": "skip_challenge", "itemId": 0, "label": "放过", "enabled": True},
                ]
                if decide(hero, "FightChallenge", actions_ch, ft) == 0:
                    resolve_pk_attack(True, hero, m_on, allow_counter=True)
                return

            if lt in (1, 2):
                if hero.hero_id == 119:
                    hero.skill_cd = max(0, hero.skill_cd - 2)  # 11912 蓄势待发!
                handle_filling_upgrade(hero, is_pass=False)
            elif lt == 22:
                # Authentic PveNurtureShop.Stay: stopping on Pveshop draws 1 free card before opening shop!
                if len(hero.hand) < 8:
                    pool = self.rules.battle_pool if (hero.role == "dps" or rng.random() < 0.55) else self.rules.effect_pool
                    hero.hand.append(rng.choice(pool))
                open_pve_shop(hero)
            elif lt == 24:
                price = 10 + 5 * hero.shop_buy_count
                need = next_star_gold(hero.level)
                dps_needy = any(h.role == "dps" and h.level < 3 and next_star_gold(h.level) > h.gold for h in heroes)
                # Role discipline: Supports skip pricey 15g+ relics while DPS carries still need ATM gold
                want_buy = hero.gold >= price and (
                    hero.level >= 3
                    or hero.gold - price >= need
                    or (price <= 10 and hero.gold >= 12 and (hero.role == "dps" or not dps_needy))
                )
                if want_buy:
                    picked = offer_chips(hero, max(1, hero.level), hero.level)
                    if picked > 0:
                        hero.gold -= price
                        hero.shop_buy_count += 1
            elif lt == 14:
                # Authentic TutorialLandDrawCard.Stay: TryGetCards(2)!
                for _dc in range(2):
                    if len(hero.hand) < 8:
                        pool = self.rules.battle_pool if (hero.role == "dps" or rng.random() < 0.55) else self.rules.effect_pool
                        hero.hand.append(rng.choice(pool))
            elif lt == 15:
                hero.gold += rng.randint(2, 6)
            elif lt == 20:
                heal_hero(hero, 3)
            elif lt == 17:
                hero.hp -= 2
                hero.damaged_last_round = True
                if hero.hp <= 0:
                    on_hero_down(hero)
            elif lt == 12:
                extra_moves_gained += 1
                if 50088 in hero.relics:
                    hero.energy = min(15, hero.energy + 3)
            elif lt == 8:
                times = 2 if hero.extra_event_round == round_num else 1
                for _ in range(times):
                    ev = rng.randrange(3)
                    if ev == 0:
                        hero.gold += 3
                    elif ev == 1:
                        heal_hero(hero, 2)
                    else:
                        hero.crime += 1
                        check_clues()
                    if hero.hero_id == 102:
                        hero.gold += 3  # 10211 Fenny passive
            elif lt == 21:
                # Authentic TutorialLandMonsterPursuit.Stay: teleport to ANY chosen alive monster & StartPK (or exit)!
                if 50088 in hero.relics:
                    hero.energy = min(15, hero.energy + 3)
                alive_p = [m for m in monsters if m.alive]
                if alive_p and hero.hp > 0:
                    # Sort Boss & Mission monsters first so they always fit within top-8 TargetSelect slots
                    alive_p.sort(key=lambda m: (0 if m.monster_id == 1067 else (1 if m.monster_id in mis_ids else 2), m.hp))
                    cand_p = alive_p[:8]
                    actions_p = []
                    for idx, m in enumerate(cand_p):
                        is_mis = m.monster_id in mis_ids
                        packed = (
                            min(255, max(0, m.atk))
                            | (min(255, max(0, m.defense)) << 8)
                            | (FLAG_TARGET_CAN_COUNTER if m.can_counter else 0)
                            | (FLAG_TARGET_IS_MISSION if is_mis else 0)
                        )
                        actions_p.append(
                            {
                                "index": idx,
                                "type": "target_monster",
                                "itemId": m.monster_id,
                                "label": f"突击·{m.name}",
                                "quality": m.monster_type,
                                "cost": self.rules.distance(hero.node_id, m.node_id),
                                "a1": m.hp,
                                "a2": m.max_hp,
                                "a3": packed,
                                "enabled": True,
                            }
                        )
                    actions_p.append(
                        {
                            "index": len(actions_p),
                            "type": "skip_challenge",
                            "itemId": 0,
                            "label": "退出突击门",
                            "cost": 0,
                            "enabled": True,
                        }
                    )
                    pick_p = decide(hero, "TargetSelect", actions_p)
                    if pick_p < len(cand_p):
                        tgt = cand_p[pick_p]
                        hero.from_node = tgt.from_node
                        hero.node_id = tgt.node_id
                        resolve_pk_attack(True, hero, tgt, allow_counter=True)

            if extra_moves_gained > 0 and hero.hp > 0 and not won:
                move_hero(hero, rng.randint(1, 6))

        def monster_turn(mon: SimMonster) -> None:
            if not mon.alive or won:
                return
            alive_heroes = [h for h in heroes if h.hp > 0]
            if not alive_heroes:
                return
            # Authentic PveMonsterHooks.cs passive target filters!
            # 106712 典狱长: pre-reveal only hunts/attacks crime holders!
            # 106812 看守: pre-reveal only hunts/attacks crime holders unless damage_taken >= 5!
            if mon.monster_id == 1067 and not boss_revealed:
                valid_targets = [h for h in alive_heroes if h.crime > 0]
            elif mon.monster_id == 1068 and not boss_revealed and mon.damage_taken < 5:
                valid_targets = [h for h in alive_heroes if h.crime > 0]
            else:
                valid_targets = alive_heroes

            steps_cnt = rng.randint(1, 4) + (max(0, 5 - len(clues_done)) if mon.is_boss_revealed else 0)
            for _ in range(steps_cnt):
                opts = [x for x in self.rules.adj[mon.node_id] if x != mon.from_node]
                if not opts:
                    opts = list(self.rules.adj[mon.node_id])
                if valid_targets:
                    best_n = min(opts, key=lambda n: min(self.rules.distance(n, h.node_id) for h in valid_targets))
                else:
                    best_n = rng.choice(opts)
                mon.from_node = mon.node_id
                mon.node_id = best_n
                target_h = next((h for h in valid_targets if h.node_id == mon.node_id and h.hp > 0), None)
                if target_h is not None:
                    resolve_pk_attack(False, target_h, mon, allow_counter=True)
                    return

        # ==================== MAIN 82016 ROUND LOOP ====================
        for r in range(1, 24):
            round_num = r
            prog = current_progress()
            if prog >= progress_limit:
                won = False
                break

            for wv in self.rules.fixed_waves:
                eid = int(wv["eventId"])
                if eid not in events_fired and prog >= int(wv["triggerProgress"]):
                    events_fired.add(eid)
                    ba, bd = wv["buffAllMonsters"]
                    if ba or bd:
                        for m in monsters:
                            if m.alive:
                                m.atk += ba
                                m.defense += bd
                    for sp in wv["spawns"]:
                        spawn_monster(int(sp["monsterId"]), int(sp["landId"]), int(sp["frontId"]))

            if r % 3 == 0:
                bonus_g = 3 if any(50017 in h.relics for h in heroes) else 0
                g_amt = int(diff_cfg["round3Gold"]) + bonus_g
                for h in heroes:
                    h.gold += g_amt
                    if len(h.hand) < 8:
                        pool = self.rules.battle_pool if (h.role == "dps" or rng.random() < 0.5) else self.rules.effect_pool
                        h.hand.append(rng.choice(pool))

            check_clues()

            # 1) Heroes act in ChangeSlot order: P1(Sup) -> P2(Sup) -> P3(DPS) -> P4(DPS)!
            for h in heroes:
                if won:
                    break
                h.temp_atk_bonus = 0
                h.temp_def_bonus = 0
                # Authentic per-round chip upkeep (50090 永动机 +3 energy, 50101 花型头饰 +1 card, 50093 汉娜人偶 +2g, 50022 医疗箱 +2hp)
                if 50090 in h.relics:
                    h.energy = min(15, h.energy + 3)
                if 50101 in h.relics and len(h.hand) < 8:
                    h.hand.append(rng.choice(self.rules.battle_pool if h.role == "dps" else self.rules.effect_pool))
                if 50093 in h.relics:
                    h.gold += 2
                if 50022 in h.relics and h.hp > 0:
                    heal_hero(h, 2)
                # 50083 循环往复: delayed chip offers due on this round!
                if h.delayed_chip_rounds:
                    due = [dr for dr in h.delayed_chip_rounds if dr <= round_num]
                    h.delayed_chip_rounds = [dr for dr in h.delayed_chip_rounds if dr > round_num]
                    for _ in due:
                        offer_chips(h, 2, 0)
                if h.skill_cd > 0:
                    h.skill_cd -= 1
                if h.hp <= 0:
                    # 30713 从头开始: Hiro with 308 Emma bond auto-revives with +1 ATK, +1 maxHP & progress-1!
                    if h.hero_id == 307 and h.hiro_revive_stacks > 0:
                        h.hiro_revive_stacks -= 1
                        h.max_hp += 1
                        h.hp = h.max_hp
                        h.atk += 1
                        progress_penalty += 1
                        for m_all in monsters:
                            if m_all.alive:
                                m_all.other_marked = True
                    else:
                        h.hp = h.max_hp
                        continue
                # Authentic Hero Round-Start Passives (verified in PvePlayerSkills.cs!)
                if h.hero_id == 103:
                    # 10311 鼓起勇气: undamaged last round -> +3 ATK
                    if not h.damaged_last_round and not h.courage_active:
                        h.courage_active = True
                        h.atk += 3
                h.damaged_last_round = False
                if h.hero_id == 122 and len(h.hand) < 6:
                    # 12211 物资补充: hand < 6 -> draw 1 card
                    h.hand.append(rng.choice(self.rules.battle_pool))
                if h.hero_id == 120:
                    # 12012 被动防火墙: no alive monster within 2 tiles -> +1 battle card + +2 ATK/+2 DEF this round
                    near_m = any(m.alive and self.rules.distance(h.node_id, m.node_id) <= 2 for m in monsters)
                    if not near_m:
                        if len(h.hand) < 8:
                            h.hand.append(rng.choice(self.rules.battle_pool))
                        h.temp_atk_bonus += 2
                        h.temp_def_bonus += 2
                maybe_hero_active_skill(h)
                if won:
                    break
                fixed_die = maybe_play_effect_card(h)
                if won:
                    break
                if h.unstoppable_round == round_num:
                    roll = rng.randint(1, 6) + rng.randint(1, 6)
                else:
                    roll = fixed_die if fixed_die > 0 else rng.randint(1, 6)
                move_hero(h, roll)
                if won:
                    break

            if won:
                break

            # 2) Monsters act in ascending ActionWeight order
            ordered_mons = sorted([m for m in monsters if m.alive], key=lambda m: (m.action_weight, m.uid))
            for m in ordered_mons:
                if won:
                    break
                monster_turn(m)

            if won:
                break

            # 3) Round-end Clue-3 Draft (50098..50101)
            if len(clues_done) >= 3 and not clue3_drafted:
                clue3_drafted = True
                rem = [50098, 50099, 50100, 50101]
                for h in heroes:
                    if not rem:
                        break
                    picked = offer_chips(h, 2, 0, fixed_cands=rem, allow_reroll=False)
                    if picked in rem:
                        rem.remove(picked)
                    h.unsolved_active = False

        bm = boss_monster()
        outcome = {
            "win": bool(won),
            "finalRound": round_num,
            "cluesCollected": len(clues_done),
            "missionsDone": len(mission_done),
            "bossRevealed": boss_revealed,
            "bossKilled": bool(won),
            "bossRemainingHp": 0 if won else (bm.hp if (bm and bm.alive) else 0),
            "teamAvgLevel": round(sum(h.level for h in heroes) / 4.0, 3),
            "dpsAvgLevel": round(sum(h.level for h in heroes if h.role == "dps") / 2.0, 3),
            "supportTransfers": int(total_transfers),
            "teamDeaths": death_progress,
        }
        return {
            "schemaVersion": 2,
            "source": "sim_82016",
            "episodeId": f"sim_d{diff_idx}_s{seed}",
            "mapId": 82016,
            "difficulty": diff_idx,
            "heroes": hero_ids,
            "roles": ["support", "support", "dps", "dps"],
            "outcome": outcome,
            "steps": steps,
        }
