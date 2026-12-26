"""
High-speed, faithful Headless 82016 (异变图书馆) 4-Hero Co-op PVE Simulator.

Loads authoritative static rules from `ml/data/map82016_rules.json` (ZigZag-verified) and
`ml/data/catalog_priors.json`. Emits exact v2 DecisionFrames across ALL 9 DecisionKinds:
  ChipSelect, ShopBuy, FightChallenge, FightCard, FightDefendDodge,
  MoveDice, TargetSelect, ForkRoute, FillingStation

Includes:
  - Full 42-node Map_023 board topology, 4 branch junctions (8, 15, 27, 31), MoveAgain extra moves
  - Upgrade Plans 4 & 5 (15/20/25g -> Star 1/2/3 -> battle cost 3+star & star-up 3-choice chip)
  - 4 Fixed Waves (32121..32124 with +1/+1 buffs), 4 Kill Missions (321100..321130),
    5 Global Clues (1001..1005: 50097 -> no-1068-revive -> Clue-3 Draft -> Boss 1067 Reveal)
  - Exact 1d6 PK rules (Defend vs Dodge, Counter, Battle Cards, Moses 1250201 zero-dice & 1251201)
  - Top 10 PVE Hero Active/Passive Skills + Top 25+ Relic Effects + Double-System KeyWordLimit=2
  - Pluggable policies: RandomLegalPolicy, Phase1HeuristicPolicy, NeuralV2Policy (+ optional UXGuard)
"""

from __future__ import annotations

import json
import math
import random
from collections import deque
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

import numpy as np

from .model import EntityPointerActorCriticV2, _softmax_last
from .schema import (
    DEFAULT_PRIORS_PATH,
    FLAG_TARGET_ALREADY_MARKED,
    FLAG_TARGET_CAN_COUNTER,
    FLAG_TARGET_THREATENS_LOW_HP_ALLY,
    FLAG_TILE_HAS_ALLY,
    FLAG_TILE_HAS_HAZARD,
    FLAG_TILE_HAS_MONSTER,
    FLAG_TILE_PASS_MONSTER,
    FLAG_TILE_PASS_STOP,
    FLAG_TILE_STOPPABLE,
    MAX_ACTIONS_V2,
    PriorCatalog,
    _exact_attack_ko,
    _exact_combat_stats,
    encode_decision_frame_v2,
)
from .ux_guard import apply_ux_guard

DEFAULT_RULES_PATH = Path(__file__).resolve().parent.parent / "data" / "map82016_rules.json"

DEFAULT_SQUADS = [
    [125, 120, 122, 107],  # Crazy Moses Meta: 摩西 / 南希露 / 梅加斯 / 恋
    [122, 127, 108, 101],  # Magic Core: 梅加斯 / 艾玛 / 希罗 / 帕露南
    [125, 104, 107, 101],  # Mark & Economy: 摩西 / 蓝海晴 / 恋 / 帕露南
    [102, 103, 120, 108],  # Classic Co-op: 米米 / 芬妮 / 南希露 / 希罗
]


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

        # Precompute all-pairs BFS shortest-path distance table (42x42 -> instant O(1) lookups!)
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
    unsolved_active: bool = False  # 50097 (+1 move until Clue 3)
    true_culprit: bool = False     # 1067 reveal buff (+2 ATK, +2 Move, +2 dmg taken)
    extra_move_temp: int = 0
    bird_stacks: int = 0           # 50099 (+1 ATK per own challenge)
    sword_stacks: int = 0          # 50100 (+1 dmg per death)
    effect_cards_used: int = 0     # 50035 (+3g per 2 effect cards)
    move_points_accum: int = 0     # 50036/50084
    energy: int = 0                # energy system
    dodge_stacks: int = 0          # 50065 (max 4)
    transfer_count: int = 0        # 50098
    temp_atk_bonus: int = 0
    temp_def_bonus: int = 0
    iron_maiden_round: int = -1    # 10301 shield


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
    monster_type: int  # 1=Boss, 2=Elite, 0=Normal
    node_id: int
    from_node: int
    crime: int = 0
    moses_marked: bool = False     # 1250201: ATK/DEF dice fixed to 0 vs Moses!
    other_marked: bool = False     # 104/108/etc. mark (+2 dmg)
    is_boss_revealed: bool = False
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
    """Strong deterministic/stochastic Phase 1 expert mirroring XingShu.Advisor v0.5 rules."""

    name = "phase1_heuristic"

    def __init__(self, catalog: PriorCatalog, epsilon: float = 0.0):
        self.catalog = catalog
        self.epsilon = epsilon

    def score_actions(self, frame: dict[str, Any]) -> list[float]:
        kind = str(frame.get("kind") or "")
        actions = frame.get("actions") or []
        self_d = frame.get("self") or {}
        fight = frame.get("fight") or {}

        hero_id = int(self_d.get("heroId") or 0)
        hp = int(self_d.get("hp") or 1)
        max_hp = max(1, int(self_d.get("maxHp") or 10))
        atk = int(self_d.get("atk") or 1)
        defense = int(self_d.get("def") or 0)
        gold = int(self_d.get("gold") or 0)
        level = int(self_d.get("level") or 0)
        next_star = int(self_d.get("nextStarGold") or 0)
        can_star = level < 3 and next_star > 0 and gold >= next_star
        moses_stacks = int(self_d.get("mosesPassiveStacks") or 0)
        owned_chips = set(int(x) for x in (self_d.get("ownedChips") or []) if int(x) > 0)
        hero_meta = self.catalog.heroes.get(hero_id, {})
        hero_mask = int(hero_meta.get("archetypeMask") or 5)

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
                    s = 0.95
                else:
                    cmeta = self.catalog.chips.get(item_id, {})
                    q = qual if qual > 0 else int(cmeta.get("quality") or 1)
                    cmask = int(cmeta.get("archetypeMask") or 0)
                    aff = self.catalog.hero_chips.get((hero_id, item_id))
                    g_pr = float(cmeta.get("globalPickRate") or 0.02)
                    overlap = bin((cmask & hero_mask) & 0x3FF).count("1")
                    s = 0.65 * q + g_pr * 4.0 + overlap * 0.45
                    if aff:
                        s += float(aff.get("pickRate", 0.0)) * 3.0 + math.log1p(max(0.0, float(aff.get("lift", 1.0)))) * 0.6
                    if item_id in (50098, 50099, 50100, 50101):
                        s += 1.0
                    if item_id in (50017, 50026, 50083, 50092, 50093):
                        s += 0.6
                    if item_id in owned_chips:
                        s -= 2.5

            elif kind == "ShopBuy":
                if atype == "skip_shop":
                    s = 0.55 if can_star else 0.35
                else:
                    cmeta = self.catalog.cards.get(item_id, {})
                    bv = float(cmeta.get("baseValue") or 0.55)
                    role = int(cmeta.get("role") or 5)
                    s = bv * 1.4 - cost * 0.14
                    if cost == 0:
                        s += 2.2
                    if can_star and cost > 0 and (gold - cost) < next_star:
                        # Protect star-up gold unless critically low HP & heal/defend
                        if hp <= max(3, int(max_hp * 0.4)) and role in (2, 3):
                            s += 0.4
                        else:
                            s -= 2.8
                    elif gold - cost >= next_star + 4:
                        s += 0.35

            elif kind == "FillingStation":
                if atype == "stop_upgrade":
                    s = 4.0 if can_star else -0.5
                else:
                    s = -2.0 if can_star else 1.5

            elif kind == "FightChallenge":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                can_counter = bool(fight.get("canCounter", True))
                opp_hp = max(1, int(fight.get("oppHp") or 10))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                opp_def = int(fight.get("oppDefMax") or 0)
                ko, dmg = _exact_attack_ko(atk, opp_def, opp_hp, moses_zero)
                def_surv, def_dmg, ddg_surv, _ = _exact_combat_stats(
                    hp, defense, opp_atk, 0, moses_zero, moses_stacks, True
                )
                best_surv = max(def_surv, ddg_surv)
                if atype == "challenge":
                    s = 0.8 + ko * 3.2 + (dmg / opp_hp) * 1.1
                    if not can_counter or moses_zero:
                        s += 1.4
                    else:
                        if best_surv < 0.65 and ko < 0.5:
                            s -= 3.2 * (1.0 - best_surv)
                        elif def_dmg >= hp * 0.7 and ko < 0.3:
                            s -= 1.2
                else:
                    s = 0.75

            elif kind == "FightDefendDodge":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                rev_die = int(fight.get("revealedDie") or 0)
                dodge_avail = bool(fight.get("dodgeAvail", True))
                def_surv, def_dmg, ddg_surv, ddg_dmg = _exact_combat_stats(
                    hp, defense, opp_atk, rev_die, moses_zero, moses_stacks, dodge_avail
                )
                if atype == "defend":
                    s = def_surv * 10.0 - def_dmg * 0.45
                else:
                    s = (ddg_surv * 10.0 - ddg_dmg * 0.45) if dodge_avail else -1e4
                    if moses_zero and dodge_avail:
                        s += 2.0

            elif kind == "FightCard":
                moses_zero = bool(fight.get("mosesZeroMark", False))
                is_atk = bool(fight.get("isAttacker", True))
                opp_hp = max(1, int(fight.get("oppHp") or 10))
                opp_atk = int(fight.get("oppAtkMax") or 3)
                opp_def = int(fight.get("oppDefMax") or 0)
                self_atk = int(fight.get("selfAtkMax") or atk)
                self_def = int(fight.get("selfDefMin") or defense)
                if is_atk:
                    ko0, dmg0 = _exact_attack_ko(self_atk, opp_def, opp_hp, moses_zero)
                    if atype == "finish_cards":
                        s = 3.0 if ko0 >= 0.98 else 0.4
                    else:
                        avg_b = 0.5 * (a1 + a2)
                        ko1, dmg1 = _exact_attack_ko(int(self_atk + avg_b), opp_def, opp_hp, moses_zero)
                        s = (ko1 - ko0) * 4.5 + (dmg1 - dmg0) * 0.35 - cost * 0.12
                        if opp_hp >= 50:  # Boss burst!
                            s += avg_b * 0.28
                else:
                    rev_die = int(fight.get("revealedDie") or 0)
                    s0, d0, _, _ = _exact_combat_stats(hp, self_def, opp_atk, rev_die, moses_zero, moses_stacks, True)
                    if atype == "finish_cards":
                        s = 2.8 if (s0 >= 0.98 and d0 <= 1.5) else 0.5
                    else:
                        avg_b = 0.5 * (a1 + a2)
                        s1, d1, _, _ = _exact_combat_stats(hp, int(self_def + avg_b), opp_atk, rev_die, moses_zero, moses_stacks, True)
                        s = (s1 - s0) * 7.5 + (d0 - d1) * 0.45 - cost * 0.12

            elif kind == "TargetSelect":
                t_hp = max(1, a1)
                t_atk = a3 & 0xFF
                already_marked = (a3 & FLAG_TARGET_ALREADY_MARKED) != 0
                threat_ally = (a3 & FLAG_TARGET_THREATENS_LOW_HP_ALLY) != 0
                if atype == "target_monster":
                    s = 1.0
                    if qual == 1:  # Boss
                        s += 1.6
                    elif qual == 2:  # Elite
                        s += 0.9
                    if t_hp <= atk + 4:
                        s += 1.1  # killable
                    if threat_ally:
                        s += 0.9
                    s += t_atk * 0.12
                    if already_marked:
                        s -= 4.5  # never waste mark on already-marked target!
                else:
                    # Ally target (heal / buff): prioritize low HP ally
                    t_max = max(1, a2)
                    s = (1.0 - t_hp / float(t_max)) * 3.0 + 0.5

            elif kind in ("ForkRoute", "MoveDice"):
                tile_type = a2
                has_mon = (a3 & (FLAG_TILE_HAS_MONSTER | FLAG_TILE_PASS_MONSTER)) != 0
                has_haz = (a3 & FLAG_TILE_HAS_HAZARD) != 0 or tile_type == 17
                pve_d = frame.get("pve") or {}
                boss_rev = bool(pve_d.get("bossRevealed", False))
                if tile_type in (1, 2):  # Born / FillingStation
                    s = 5.5 if can_star else 0.6
                elif tile_type == 24:  # Relic shop
                    s = 2.4 if (gold >= 10 and not can_star) else 0.4
                elif tile_type == 22:  # Pveshop
                    s = 1.6 if (gold >= 6 and not can_star) else 0.4
                elif tile_type == 12:  # MoveAgain
                    s = 1.7
                elif tile_type in (14, 15):  # DrawCard / RollGold
                    s = 1.4
                elif tile_type == 20:  # Heal
                    s = 2.5 if hp <= max_hp * 0.55 else 0.3
                elif tile_type == 8:  # Event
                    s = 0.8
                elif tile_type == 19:  # Monster
                    s = 1.2 if hp >= max_hp * 0.55 else -0.8
                else:
                    s = 0.2
                if has_haz:
                    s -= 2.2 if hp <= 4 else 0.8
                if has_mon:
                    if boss_rev and hp >= max_hp * 0.45:
                        s += 2.8  # Aggressively engage revealed Boss / monsters!
                    elif hp <= 4:
                        s -= f2 * 0.45
                s += f3 * 0.55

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
# Core Headless 82016 Simulator Engine
# ==============================================================================
class Sim82016:
    """Faithful 4-hero local 82016 simulator producing complete RL trajectories."""

    def __init__(self, rules: Map82016Rules, catalog: PriorCatalog):
        self.rules = rules
        self.catalog = catalog

    def run_episode(
        self,
        policy: BaseSimPolicy,
        difficulty: int = 0,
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

        # Initialize 4 heroes
        heroes: list[SimHero] = []
        for slot in range(4):
            hid = hero_ids[slot]
            hcfg = self.rules.heroes.get(hid, {"name": f"角色#{hid}", "hp": 10, "atk": 2, "def": 1, "pveSkillCd": 3})
            born = self.rules.born_by_slot[slot]
            init_dir = self.rules.init_dir_by_slot[slot]
            # Back-neighbor opposite to init_dir
            nbrs = self.rules.adj[born]
            from_node = next((x for x in nbrs if x != init_dir), born)
            # Account PVE Lv6 nurture baseline (mirrors PveNurture.ApplyBattleStart)
            start_gold = 12 if hid in (101, 107, 123, 127) else 8
            nurture_hp = 2
            nurture_atk = 1
            nurture_def = 1
            hand = [rng.choice(self.rules.battle_pool) for _ in range(diff_cfg["startCombatCards"])]
            hand += [rng.choice(self.rules.effect_pool) for _ in range(diff_cfg["startEffectCards"])]
            heroes.append(
                SimHero(
                    seat=slot,
                    hero_id=hid,
                    name=str(hcfg.get("name") or f"角色#{hid}"),
                    hp=int(hcfg.get("hp", 10)) + nurture_hp,
                    max_hp=int(hcfg.get("hp", 10)) + nurture_hp,
                    atk=int(hcfg.get("atk", 2)) + nurture_atk,
                    defense=int(hcfg.get("def", 1)) + nurture_def,
                    gold=start_gold,
                    node_id=born,
                    from_node=from_node,
                    skill_cd=0,
                    skill_max_cd=max(1, int(hcfg.get("pveSkillCd", 3))),
                    reroll_left=3 if diff_idx == 0 else 2,
                    hand=hand,
                )
            )

        # Match state
        monsters: list[SimMonster] = []
        next_mon_uid = 1000
        round_num = 0
        progress_penalty = 0
        death_progress = 0
        events_fired: set[int] = set()
        mission_kills: dict[int, int] = {m["id"]: 0 for m in self.rules.missions}
        mission_done: set[int] = set()
        clues_done: set[int] = set()  # 1001..1005
        clue_1067_hits = 0
        clue_1068_kills = 0
        clue1_granted = False
        clue3_drafted = False
        boss_revealed = False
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

        def next_star_gold(lv: int) -> int:
            if lv >= 3:
                return 0
            return int(upgrade_tiers[lv]["gold"]) if lv < len(upgrade_tiers) else (15 + 5 * lv)

        def pve_snapshot() -> dict[str, Any]:
            bm = boss_monster()
            b_ratio = (bm.hp / float(max(1, bm.max_hp))) if (bm and bm.alive) else 0.0
            alive_m = sum(1 for m in monsters if m.alive)
            return {
                "progress": current_progress(),
                "progressLimit": progress_limit,
                "clues": len(clues_done),
                "bossRevealed": boss_revealed,
                "bossHpRatio": round(b_ratio, 4),
                "missionsDone": len(mission_done),
                "aliveMonsters": alive_m,
            }

        def make_frame(hero: SimHero, kind: str, actions: list[dict[str, Any]], fight: dict[str, Any] | None = None) -> dict[str, Any]:
            avg_lv = sum(h.level for h in heroes) / 4.0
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
                    "teamLowHpCount": low_hp_cnt,
                    "teamStarShortfallCount": shortfall_cnt,
                    "mosesPassiveStacks": hero.moses_stacks,
                    "extraMove": (1 if hero.unsolved_active else 0) + (2 if hero.true_culprit else 0) + (2 if 50098 in hero.relics else 0) + (1 if 50004 in hero.relics else 0),
                    "skillCd": hero.skill_cd,
                    "rerollLeft": hero.reroll_left,
                    "handCount": len(hero.hand),
                    "handLimit": 8,
                    "ownedChips": list(hero.relics),
                },
                "pve": pve_snapshot(),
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

        def grant_relic(hero: SimHero, rid: int) -> None:
            if rid in hero.relics:
                return
            hero.relics.append(rid)
            rcfg = self.rules.relics.get(rid, {})
            kw = int(rcfg.get("keywordType") or 0)
            if kw > 0:
                hero.relic_keywords.add(kw)
            qual = int(rcfg.get("quality") or 1)
            cmask = int(rcfg.get("archetypeMask") or 0)
            hmask = int(self.catalog.heroes.get(hero.hero_id, {}).get("archetypeMask") or 5)
            # Synergy multiplier when chip matches hero's core archetype / empirical affinity!
            aff = self.catalog.hero_chips.get((hero.hero_id, rid))
            synergy = 1 if ((cmask & hmask) != 0 or (aff and float(aff.get("lift", 1.0)) >= 1.15)) else 0

            # Exact flagship chips + authentic archetype/quality scaling for all 60 pool chips
            if rid == 50097:
                hero.unsolved_active = True
            elif rid == 50098:
                hero.atk += 2
            elif rid == 50099:
                hero.atk += 2
            elif rid == 50100:
                hero.atk += 2
                hero.sword_stacks += 2
            elif rid == 50101:
                hero.max_hp += 3
                hero.hp += 3
                hero.atk += 2
            elif rid in (50085, 50086, 50087, 50084, 50088, 50089):  # Energy / Charge chips
                hero.energy = min(15, hero.energy + 3 + qual)
                hero.atk += qual + synergy
                if qual >= 3:
                    hero.atk += 2
            elif rid in (50030, 50045, 50047, 50048, 50091):  # Mark / Burst chips
                hero.atk += qual + 1 + synergy
                hero.sword_stacks += 1 + synergy
            elif rid in (50017, 50026, 50035, 50093):  # Economy chips
                hero.gold += 3 + qual * 2
                hero.atk += max(1, qual - 1)
            elif rid in (50002, 50007, 50018, 50019, 50020):  # Defense / Tank chips
                hero.defense += qual + synergy
                hero.max_hp += qual + 1
                hero.hp += qual + 1
            elif rid in (50066, 50028, 50029, 50033):  # Spell / Card-cycle chips
                hero.atk += qual + synergy
                hero.sword_stacks += qual + synergy
            else:
                # General attack/stat scaling proportional to quality + hero archetype match!
                hero.atk += max(1, qual - 1) + synergy
                if qual >= 2:
                    hero.defense += 1
                if qual >= 3:
                    hero.max_hp += 2
                    hero.hp += 2
                    hero.sword_stacks += 1 + synergy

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
                # Filter pool: unowned, not already in picked, double-system KeyWordLimit=2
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
                # Reroll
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
            nonlocal clue1_granted, boss_revealed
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
                    bm.max_hp += hp_bonus
                    bm.hp = max(1, bm.max_hp - 20 * clue_n)
                    bm.atk += 3
                    bm.defense = max(0, bm.defense + 10 - 2 * clue_n)
                    # TrueCulprit to max-crime hero
                    culprit = max(heroes, key=lambda h: (h.crime, -h.seat))
                    culprit.true_culprit = True
                    culprit.atk += 2

        def on_monster_killed(killer: SimHero, m: SimMonster) -> None:
            nonlocal progress_penalty, clue_1068_kills, won, clue_1067_hits
            m.alive = False
            killer.gold += m.gold
            if m.crime > 0:
                killer.crime += m.crime
                if 50092 in killer.relics:
                    killer.atk += 1
                    killer.defense += 1
            if m.monster_id == 1068:
                clue_1068_kills += 1
            if m.monster_id == 1067:
                clue_1067_hits += 1
                if boss_revealed:
                    won = True
                    return
                else:
                    # Pre-reveal 1067 respawns next turn with full HP
                    m.alive = True
                    m.hp = m.max_hp

            # Update missions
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

            if attacker_is_hero:
                # Step 1: Hero plays Attack Battle Cards (up to 4 cards within 3+star battle points!)
                atk_bonus = 0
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
                        "canCounter": mon.can_counter,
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

                # Roll dice
                a_die = rng.randint(1, 6)
                d_die = 0 if moses_zero else rng.randint(1, 6)
                energy_burst = (3 + hero.energy // 3) if (hero.energy >= 5 and any(r in hero.relics for r in (50085, 50086, 50087))) else 0
                extra_dmg = hero.sword_stacks + (3 if mon.other_marked else 0) + (2 if moses_zero else 0) + energy_burst
                dmg = max(1, (hero.atk + hero.temp_atk_bonus + atk_bonus + a_die) - (mon.defense + d_die)) + extra_dmg
                mon.hp -= dmg
                if moses_zero and hero.hero_id == 125 and hero.moses_stacks < 3:
                    hero.moses_stacks += 1
                    hero.atk += 2
                if 50085 in hero.relics:
                    hero.energy = min(15, hero.energy + 2)
                if 50099 in hero.relics:
                    hero.bird_stacks += 1
                    hero.atk += 1
                if mon.monster_id == 1067 and not boss_revealed:
                    clue_1067_hits += 1
                    check_clues()

                if mon.hp <= 0:
                    on_monster_killed(hero, mon)
                    return

                # Monster counterattack if alive & CanCounter
                if allow_counter and mon.can_counter and mon.alive and hero.hp > 0:
                    resolve_pk_attack(False, hero, mon, allow_counter=False)
            else:
                # Monster attacks hero!
                if hero.iron_maiden_round == round_num:
                    return
                a_die = 0 if moses_zero else rng.randint(1, 6)
                # Step 1: Hero optional Defend battle card
                def_bonus = 0
                residue = battle_cost_max
                def_cards = [
                    (idx, cid) for idx, cid in enumerate(hero.hand)
                    if self.rules.cards.get(cid, {}).get("cardType") == 2
                    and self.rules.cards[cid]["cost"] <= residue
                ]
                if def_cards:
                    actions = []
                    for slot_i, (h_idx, cid) in enumerate(def_cards[:5]):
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
                        {"index": len(actions), "type": "finish_cards", "itemId": 0, "label": "结束出牌", "cost": 0, "enabled": True}
                    )
                    ft = {
                        "isAttacker": False,
                        "isMonster": True,
                        "canCounter": False,
                        "dodgeAvail": True,
                        "mosesZeroMark": moses_zero,
                        "oppHp": mon.hp,
                        "oppMaxHp": mon.max_hp,
                        "oppAtkMin": mon.atk,
                        "oppAtkMax": mon.atk,
                        "selfDefMin": hero.defense + hero.temp_def_bonus,
                        "selfDefMax": hero.defense + hero.temp_def_bonus,
                        "revealedDie": a_die,
                        "residueCost": residue,
                    }
                    pick = decide(hero, "FightCard", actions, ft)
                    if pick < len(def_cards[:5]):
                        h_idx, cid = def_cards[pick]
                        ccfg = self.rules.cards[cid]
                        ps = ccfg.get("params") or [1, 3]
                        lo = ps[0] if len(ps) > 0 else 1
                        hi = ps[1] if len(ps) > 1 else lo + 2
                        def_bonus += rng.randint(min(lo, hi), max(lo, hi))
                        hero.hand.pop(h_idx)

                # Step 2: Defend vs Dodge decision
                ft_dd = {
                    "isAttacker": False,
                    "isMonster": True,
                    "canCounter": False,
                    "dodgeAvail": True,
                    "mosesZeroMark": moses_zero,
                    "oppHp": mon.hp,
                    "oppMaxHp": mon.max_hp,
                    "oppAtkMin": mon.atk,
                    "oppAtkMax": mon.atk,
                    "selfDefMin": hero.defense + hero.temp_def_bonus + def_bonus,
                    "selfDefMax": hero.defense + hero.temp_def_bonus + def_bonus,
                    "revealedDie": a_die,
                }
                actions_dd = [
                    {"index": 0, "type": "defend", "itemId": 0, "label": "防御", "enabled": True},
                    {"index": 1, "type": "dodge", "itemId": 0, "label": "闪避", "enabled": True},
                ]
                pick_dd = decide(hero, "FightDefendDodge", actions_dd, ft_dd)
                d_die = rng.randint(1, 6)
                if pick_dd == 1:
                    eff_d = max(d_die, min(6, 1 + hero.moses_stacks))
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

                hero.hp -= dmg
                if hero.hp <= 0:
                    on_hero_down(hero)
                elif allow_counter and hero.hp > 0:
                    # Hero counterattack on monster!
                    resolve_pk_attack(True, hero, mon, allow_counter=False)

        def maybe_hero_active_skill(hero: SimHero) -> None:
            if hero.skill_cd > 0 or hero.hp <= 0:
                return
            alive_mons = [m for m in monsters if m.alive]
            if not alive_mons:
                return

            hid = hero.hero_id
            # Target-select active skills (125 Moses, 120 Nancy, 122 Megas, 108 Shiro, 104 Haiqing)
            if hid in (125, 120, 122, 108, 104):
                low_hp_ally_nodes = [h.node_id for h in heroes if h.seat != hero.seat and h.hp <= max(3, int(h.max_hp * 0.45))]
                actions = []
                cand_mons = alive_mons[:8]
                for idx, m in enumerate(cand_mons):
                    already = m.moses_marked if hid == 125 else m.other_marked
                    threat = any(self.rules.distance(m.node_id, an) <= 4 for an in low_hp_ally_nodes)
                    packed = (
                        min(255, max(0, m.atk))
                        | (min(255, max(0, m.defense)) << 8)
                        | (FLAG_TARGET_CAN_COUNTER if m.can_counter else 0)
                        | (FLAG_TARGET_ALREADY_MARKED if already else 0)
                        | (FLAG_TARGET_THREATENS_LOW_HP_ALLY if threat else 0)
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
                # Moses skips if all monsters already marked
                if hid == 125 and all(m.moses_marked for m in cand_mons):
                    return
                pick = decide(hero, "TargetSelect", actions)
                tgt = cand_mons[min(pick, len(cand_mons) - 1)]
                hero.skill_cd = hero.skill_max_cd
                if hid == 125:
                    tgt.moses_marked = True
                    # 12502 破绽 also deals chip pressure & boosts Moses if already stacked
                    if hero.moses_stacks >= 2:
                        tgt.hp -= 2 + hero.level
                        if tgt.hp <= 0:
                            on_monster_killed(hero, tgt)
                elif hid == 120:
                    # Nancy remote free attack (no monster counter!)
                    resolve_pk_attack(True, hero, tgt, allow_counter=False)
                elif hid == 122:
                    # Megas direct magic burst scaling with star & spell chips
                    dmg = 5 + hero.level * 3 + hero.sword_stacks
                    tgt.hp -= dmg
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
                else:
                    tgt.other_marked = True
                    tgt.hp -= 4 + hero.level * 2
                    if tgt.hp <= 0:
                        on_monster_killed(hero, tgt)
            elif hid == 107:
                # Lian team heal + atk buff
                if any(h.hp < h.max_hp for h in heroes):
                    hero.skill_cd = hero.skill_max_cd
                    for h in heroes:
                        if h.hp > 0:
                            h.hp = min(h.max_hp, h.hp + 3)
            elif hid == 101:
                # Parunan gold + card
                hero.skill_cd = hero.skill_max_cd
                hero.gold += 3
                if len(hero.hand) < 8:
                    hero.hand.append(rng.choice(self.rules.battle_pool))
            elif hid == 103:
                hero.skill_cd = hero.skill_max_cd
                hero.iron_maiden_round = round_num
            else:
                # Generic buff/heal
                hero.skill_cd = hero.skill_max_cd
                hero.temp_atk_bonus += 2

        def maybe_play_effect_card(hero: SimHero) -> int:
            """Optionally plays a remote dice card (returns 1..6) or damage/heal effect card."""
            if hero.hp <= 0 or not hero.hand:
                return 0
            # Check remote dice cards (21011 / 20006)
            for idx, cid in enumerate(hero.hand):
                if cid in (21011, 20006):
                    # Build MoveDice 1..6 landing options!
                    actions = []
                    for pt in range(1, 7):
                        land_id = simulate_straight_land(hero.node_id, hero.from_node, pt)
                        lt = int(self.rules.nodes[land_id]["type"])
                        has_m = any(m.alive and m.node_id == land_id for m in monsters)
                        flags = (FLAG_TILE_HAS_MONSTER if has_m else 0) | (FLAG_TILE_HAS_HAZARD if lt == 17 else 0)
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
                                "f3": quick_tile_lookahead(land_id, hero),
                                "enabled": True,
                            }
                        )
                    pick = decide(hero, "MoveDice", actions)
                    hero.hand.pop(idx)
                    hero.effect_cards_used += 1
                    if 50035 in hero.relics and hero.effect_cards_used % 2 == 0:
                        hero.gold += 3
                    return max(1, min(6, pick + 1))

            # Heal card when hurt
            if hero.hp <= hero.max_hp - 3:
                for idx, cid in enumerate(hero.hand):
                    cmeta = self.catalog.cards.get(cid, {})
                    if int(cmeta.get("role") or 0) == 3:
                        hero.hand.pop(idx)
                        hero.hp = min(hero.max_hp, hero.hp + 3)
                        hero.effect_cards_used += 1
                        if 50035 in hero.relics and hero.effect_cards_used % 2 == 0:
                            hero.gold += 3
                        return 0

            # Direct damage effect card against a monster within 6 tiles
            alive_mons = [m for m in monsters if m.alive and self.rules.distance(hero.node_id, m.node_id) <= 6]
            if alive_mons:
                for idx, cid in enumerate(hero.hand):
                    cmeta = self.catalog.cards.get(cid, {})
                    if int(cmeta.get("role") or 0) == 4:
                        hero.hand.pop(idx)
                        tgt = min(alive_mons, key=lambda m: (0 if m.monster_id == 1067 else 1, m.hp))
                        tgt.hp -= 4
                        hero.effect_cards_used += 1
                        if 50035 in hero.relics and hero.effect_cards_used % 2 == 0:
                            hero.gold += 3
                        if tgt.hp <= 0:
                            on_monster_killed(hero, tgt)
                        return 0
            return 0

        def simulate_straight_land(start: int, prev: int, steps_cnt: int) -> int:
            cur, frm = start, prev
            for _ in range(steps_cnt):
                opts = [x for x in self.rules.adj[cur] if x != frm]
                if not opts:
                    break
                nxt = opts[0]
                frm, cur = cur, nxt
            return cur

        def quick_tile_lookahead(land_id: int, hero: SimHero) -> float:
            best = 0.0
            can_star = hero.level < 3 and hero.gold >= next_star_gold(hero.level)
            bm = boss_monster()
            if boss_revealed and bm is not None and bm.alive:
                db = self.rules.distance(land_id, bm.node_id)
                if db <= 8:
                    # Strong incentive to converge on the revealed Boss!
                    best = max(best, 6.0 / (1.0 + 0.35 * db))
            for nid, nd in self.rules.nodes.items():
                d = self.rules.distance(land_id, nid)
                if 1 <= d <= 5:
                    lt = int(nd["type"])
                    v = 0.0
                    if lt in (1, 2):
                        v = 4.5 if can_star else 0.5
                    elif lt == 24 and hero.gold >= 10:
                        v = 2.2
                    elif lt == 22 and hero.gold >= 6:
                        v = 1.3
                    elif lt in (12, 14, 15):
                        v = 1.0
                    best = max(best, v / (1.0 + 0.25 * d))
            return round(best, 3)

        def open_pve_shop(hero: SimHero) -> None:
            if hero.hp <= 0:
                return
            if hero.hero_id == 101:
                hero.gold += 1
            # 2 effect + 1 battle (+1 battle if 101)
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

            # Co-op ATM transfer: if star-3 or surplus gold and a teammate is within 5g of upgrading!
            if hero.gold >= 10 and (hero.level >= 3 or hero.gold - 5 >= next_star_gold(hero.level)):
                needy = [h for h in heroes if h.seat != hero.seat and h.level < 3 and 0 < (next_star_gold(h.level) - h.gold) <= 8]
                if needy:
                    tgt = min(needy, key=lambda h: next_star_gold(h.level) - h.gold)
                    hero.gold -= 5
                    tgt.gold += 5
                    hero.transfer_count += 1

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
            # Perform upgrade if affordable (with PVE Lv6 star-up stat bursts!)
            if hero.level < 3 and hero.gold >= need:
                hero.gold -= need
                hero.level += 1
                hero.max_hp += 2
                hero.hp = min(hero.max_hp, hero.hp + 3)
                hero.atk += 2
                hero.defense += 1
                if hero.level >= 2:
                    hero.reroll_left = min(3, hero.reroll_left + 1)
                offer_chips(hero, hero.level, hero.level)
                check_clues()
            return True

        def move_hero(hero: SimHero, roll_pts: int) -> None:
            extra = (1 if hero.unsolved_active else 0) + (2 if hero.true_culprit else 0) + (2 if 50098 in hero.relics else 0) + (1 if 50004 in hero.relics else 0)
            steps_left = max(1, roll_pts + extra)
            hero.move_points_accum += steps_left
            if 50036 in hero.relics and hero.move_points_accum >= 8:
                hero.move_points_accum -= 8
                hero.gold += 3

            extra_moves_gained = 0
            while steps_left > 0 and hero.hp > 0 and not won:
                opts = [x for x in self.rules.adj[hero.node_id] if x != hero.from_node]
                if not opts:
                    opts = list(self.rules.adj[hero.node_id])
                if len(opts) > 1:
                    # ForkRoute decision!
                    actions = []
                    for idx, nxt in enumerate(opts):
                        # Preview landing down this branch
                        land_id = simulate_straight_land(nxt, hero.node_id, max(0, steps_left - 1))
                        lt = int(self.rules.nodes[land_id]["type"])
                        # Also check if branch passes a star tile
                        pass_star = False
                        c_n, c_f = nxt, hero.node_id
                        for _s in range(steps_left):
                            if self.rules.nodes[c_n]["type"] in (1, 2):
                                pass_star = True
                                break
                            o2 = [x for x in self.rules.adj[c_n] if x != c_f]
                            if not o2:
                                break
                            c_f, c_n = c_n, o2[0]
                        if pass_star and hero.level < 3 and hero.gold >= next_star_gold(hero.level):
                            lt = 2
                        m_here = next((m for m in monsters if m.alive and m.node_id == land_id), None)
                        flags = (
                            (FLAG_TILE_HAS_MONSTER if m_here else 0)
                            | (FLAG_TILE_PASS_STOP if pass_star else 0)
                            | (FLAG_TILE_HAS_HAZARD if lt == 17 else 0)
                        )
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
                                "f3": quick_tile_lookahead(land_id, hero),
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

                # Pass-through checks
                lt = int(self.rules.nodes[hero.node_id]["type"])
                # Pass monster encounter (optional FightChallenge)
                m_on = next((m for m in monsters if m.alive and m.node_id == hero.node_id), None)
                if m_on is not None and steps_left > 0:
                    ft = {
                        "isAttacker": True,
                        "isMonster": True,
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
                    }
                    actions_ch = [
                        {"index": 0, "type": "challenge", "itemId": m_on.monster_id, "label": "攻击!", "enabled": True},
                        {"index": 1, "type": "skip_challenge", "itemId": 0, "label": "放过", "enabled": True},
                    ]
                    if decide(hero, "FightChallenge", actions_ch, ft) == 0:
                        resolve_pk_attack(True, hero, m_on, allow_counter=True)
                        if hero.hp <= 0 or won:
                            return

                if steps_left > 0:
                    if lt in (1, 2):  # Born / FillingStation pass-through
                        if handle_filling_upgrade(hero, is_pass=True):
                            return
                    elif lt == 22:  # Pveshop pass-through
                        open_pve_shop(hero)

            # Stop tile settlement
            if hero.hp <= 0 or won:
                return
            lt = int(self.rules.nodes[hero.node_id]["type"])
            m_on = next((m for m in monsters if m.alive and m.node_id == hero.node_id), None)

            if lt == 19 and m_on is None:
                # Monster tile random weighted spawn
                mw = diff_cfg["monsterTileWeights"]
                mids = list(mw.keys())
                ws = [mw[k] for k in mids]
                mid = int(rng.choices(mids, weights=ws, k=1)[0])
                m_on = spawn_monster(mid, hero.node_id, self.rules.adj[hero.node_id][0])

            if m_on is not None and m_on.alive:
                # Stopping on monster tile triggers mandatory/optional fight
                ft = {
                    "isAttacker": True,
                    "isMonster": True,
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
                }
                actions_ch = [
                    {"index": 0, "type": "challenge", "itemId": m_on.monster_id, "label": "攻击!", "enabled": True},
                    {"index": 1, "type": "skip_challenge", "itemId": 0, "label": "放过", "enabled": True},
                ]
                if decide(hero, "FightChallenge", actions_ch, ft) == 0:
                    resolve_pk_attack(True, hero, m_on, allow_counter=True)
                return

            if lt in (1, 2):
                handle_filling_upgrade(hero, is_pass=False)
            elif lt == 22:
                open_pve_shop(hero)
            elif lt == 24:  # Relic Shop (10 + 5*bought)
                price = 10 + 5 * hero.shop_buy_count
                need = next_star_gold(hero.level)
                if hero.gold >= price and (hero.level >= 3 or hero.gold - price >= need or (price <= 10 and hero.gold >= 12)):
                    picked = offer_chips(hero, max(1, hero.level), hero.level)
                    if picked > 0:
                        hero.gold -= price
                        hero.shop_buy_count += 1
            elif lt == 14:  # DrawCard
                if len(hero.hand) < 8:
                    pool = self.rules.battle_pool if rng.random() < 0.5 else self.rules.effect_pool
                    hero.hand.append(rng.choice(pool))
            elif lt == 15:  # RollGold
                hero.gold += rng.randint(2, 6)
            elif lt == 20:  # Heal
                hero.hp = min(hero.max_hp, hero.hp + 3)
            elif lt == 17:  # BloodLoss
                hero.hp -= 2
                if hero.hp <= 0:
                    on_hero_down(hero)
            elif lt == 12:  # MoveAgain (Bug #2 fixed!)
                extra_moves_gained += 1
            elif lt == 8:  # Event
                ev = rng.randrange(3)
                if ev == 0:
                    hero.gold += 3
                elif ev == 1:
                    hero.hp = min(hero.max_hp, hero.hp + 2)
                else:
                    hero.crime += 1
                    check_clues()
            elif lt == 21:  # MonsterPursuit -> pulls hero near nearest monster or gold
                hero.gold += 2

            if extra_moves_gained > 0 and hero.hp > 0 and not won:
                move_hero(hero, rng.randint(1, 6))

        def monster_turn(mon: SimMonster) -> None:
            if not mon.alive or won:
                return
            alive_heroes = [h for h in heroes if h.hp > 0]
            if not alive_heroes:
                return
            # Move 1..4 steps toward closest hero (Boss 1067 revealed moves faster!)
            steps_cnt = rng.randint(1, 4) + (max(0, 5 - len(clues_done)) if mon.is_boss_revealed else 0)
            for _ in range(steps_cnt):
                opts = [x for x in self.rules.adj[mon.node_id] if x != mon.from_node]
                if not opts:
                    opts = list(self.rules.adj[mon.node_id])
                best_n = min(opts, key=lambda n: min(self.rules.distance(n, h.node_id) for h in alive_heroes))
                mon.from_node = mon.node_id
                mon.node_id = best_n
                target_h = next((h for h in alive_heroes if h.node_id == mon.node_id and h.hp > 0), None)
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

            # Fire due fixed waves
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

            # Every 3 rounds award
            if r % 3 == 0:
                bonus_g = 3 if any(50017 in h.relics for h in heroes) else 0
                g_amt = int(diff_cfg["round3Gold"]) + bonus_g
                for h in heroes:
                    h.gold += g_amt
                    if len(h.hand) < 8:
                        pool = self.rules.battle_pool if rng.random() < 0.5 else self.rules.effect_pool
                        h.hand.append(rng.choice(pool))

            check_clues()

            # 1) Heroes act in ChangeSlot order (P1..P4)
            for h in heroes:
                if won:
                    break
                h.temp_atk_bonus = 0
                h.temp_def_bonus = 0
                if h.skill_cd > 0:
                    h.skill_cd -= 1
                if h.hp <= 0:
                    # Revive at turn start and skip turn (matches tutorial engine)
                    h.hp = h.max_hp
                    continue
                maybe_hero_active_skill(h)
                if won:
                    break
                fixed_die = maybe_play_effect_card(h)
                if won:
                    break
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
            "teamDeaths": death_progress,
        }
        return {
            "schemaVersion": 2,
            "source": "sim_82016",
            "episodeId": f"sim_d{diff_idx}_s{seed}",
            "mapId": 82016,
            "difficulty": diff_idx,
            "heroes": hero_ids,
            "outcome": outcome,
            "steps": steps,
        }
