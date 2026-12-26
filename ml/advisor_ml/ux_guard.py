"""
Deterministic Astral Party Stability-First UXGuard v3 post-processor.

Designed specifically for rock-solid Crazy D3 2-Support (Seats 1-2) + 2-DPS (Seats 3-4) clears:
  1. Masks disabled / sold-out / unaffordable shop & battle card actions to -1e4.
  2. FightDefendDodge: exact discrete 1..6 dice convolution (Moses 1250201 zero-dice & 1251201
     min-dodge stacks) — guarantees zero reckless dodge deaths and picks strict maximum survival.
  3. FightChallenge:
       - Locks 100% guaranteed KO -> challenge.
       - Anti-Suicide Stability Guard: when skip is legal and monster counters without Moses mark,
         blocks reckless challenges with high counter-death risk (tighter for P1/P2 Supports!).
       - Boss Focus Lock: locks challenge against Revealed Boss whenever safe or on final race.
  4. FightCard:
       - Locks finish_cards once 100% KO is achieved (save cards!).
       - Boss Burst Guard: NEVER ends attack early against Revealed Boss while affordable attack
         cards remain!
       - Defense Rescue Guard: locks a defense card whenever playing it raises survival to >=99%
         from a lethal state (prevents death +1 progress penalty!).
  5. FillingStation:
       - Locks Stop-to-Upgrade whenever gold >= nextStarGold and level < 3, EXCEPT final 1-2
         rounds when Boss is revealed & low HP/reachable (never throw a kill turn to upgrade!).
  6. ShopBuy:
       - Protects star-up gold (<3★), while preventing max-star (3★) or rich heroes from hoarding
         useless gold when useful attack/defense/utility cards are available.
  7. TargetSelect:
       - Suppresses already-marked monsters when unmarked targets exist; strongly prioritizes
         Revealed Boss and active Mission targets.
  8. ForkRoute / MoveDice:
       - Prevents suicidal low-HP walks into hazards/lethal counters; strongly locks direct
         Boss-intercept branches on final race rounds!
"""

from __future__ import annotations

import math
from typing import Any

from .schema import (
    FLAG_TARGET_ALREADY_MARKED,
    FLAG_TARGET_IS_MISSION,
    FLAG_TILE_PASS_BOSS,
    resolve_team_role,
)


def _convolve(a: dict[int, float], b: dict[int, float]) -> dict[int, float]:
    out: dict[int, float] = {}
    for ka, pa in a.items():
        if pa <= 0.0:
            continue
        for kb, pb in b.items():
            if pb <= 0.0:
                continue
            out[ka + kb] = out.get(ka + kb, 0.0) + pa * pb
    return out


def _uniform(lo: int, hi: int) -> dict[int, float]:
    if hi < lo:
        lo, hi = hi, lo
    n = hi - lo + 1
    w = 1.0 / n
    return {v: w for v in range(lo, hi + 1)}


def _eval_atk_vs_def(
    atk_dist: dict[int, float],
    def_dist: dict[int, float],
    eff_hp: int,
    bonus_dmg: int = 0,
) -> tuple[float, float]:
    ko = 0.0
    exp_dmg = 0.0
    hp = max(1, eff_hp)
    bonus = max(0, bonus_dmg)
    for a, pa in atk_dist.items():
        for d, pd in def_dist.items():
            p = pa * pd
            dmg = max(1, a - d) + bonus
            exp_dmg += p * dmg
            if dmg >= hp:
                ko += p
    return (min(1.0, max(0.0, ko)), exp_dmg)


def _eval_dodge(
    atk_base: dict[int, float],
    atk_die: dict[int, float],
    eff_hp: int,
    moses_stacks: int,
    dodge_avail: bool,
    bonus: int = 0,
) -> tuple[float, float, float]:
    if not dodge_avail:
        return (0.0, 0.0, 99.0)
    min_ddg = min(6, 1 + max(0, moses_stacks))
    ddg_ok = 0.0
    ddg_surv_sum = 0.0
    ddg_dmg_sum = 0.0
    for a_d, pa in atk_die.items():
        for d_d in range(1, 7):
            p = pa / 6.0
            eff_d = max(d_d, min_ddg)
            if eff_d > a_d or eff_d == 6:
                ddg_ok += p
                ddg_surv_sum += p
            else:
                fail_surv = sum(pb for ab, pb in atk_base.items() if max(1, ab + a_d) + bonus < eff_hp)
                fail_dmg = sum(pb * (max(1, ab + a_d) + bonus) for ab, pb in atk_base.items())
                ddg_surv_sum += p * fail_surv
                ddg_dmg_sum += p * fail_dmg
    return (ddg_ok, ddg_surv_sum, ddg_dmg_sum)


def _softmax(scores: list[float], temp: float = 0.65) -> list[float]:
    if not scores:
        return []
    m = max(scores)
    exps = [math.exp(max(-30.0, min(30.0, (s - m) / max(0.05, temp)))) for s in scores]
    total = sum(exps)
    if total <= 0.0:
        return [1.0 / len(scores)] * len(scores)
    return [e / total for e in exps]


def apply_ux_guard(
    frame: dict[str, Any],
    raw_logits: list[float],
) -> tuple[list[dict[str, Any]], bool, str, str]:
    """
    Returns (ranked_items, guard_triggered, headline, summary).
    Each item has: index, type, itemId, label, score, prob, badge, reason, guard.
    """
    kind = str(frame.get("kind") or "ChipSelect")
    actions = frame.get("actions") or []
    self_d = frame.get("self") or {}
    fight = frame.get("fight") or {}
    pve = frame.get("pve") or {}
    owned_chips = set(int(x) for x in (self_d.get("ownedChips") or self_d.get("relics") or []) if int(x) > 0)

    team_role = resolve_team_role(self_d)
    is_support = (team_role == "support")

    n = len(actions)
    raw_s = [float(raw_logits[i]) if i < len(raw_logits) else -5.0 for i in range(n)]
    valid_raw = [raw_s[i] for i in range(n) if bool(actions[i].get("enabled", actions[i].get("en", True)))]
    shift = max(valid_raw) if valid_raw else 0.0
    scores = [raw_s[i] - shift for i in range(n)]
    guards = [False] * n
    reasons = [""] * n
    guard_triggered = False

    gold = int(self_d.get("gold") or 0)
    level = int(self_d.get("level") or 0)
    next_star = int(self_d.get("nextStarGold") or (15 if level == 0 else (20 if level == 1 else (25 if level == 2 else 0))))
    hp = int(self_d.get("hp") or 1)
    max_hp = max(1, int(self_d.get("maxHp") or 10))
    hand_cnt = int(self_d.get("handCount") or 0)
    hand_lim = int(self_d.get("handLimit") or 8)
    moses_stacks = int(self_d.get("mosesPassiveStacks") or 0)
    residue_cost = int(fight.get("residueCost") or 3)

    prog = int(pve.get("progress") or frame.get("round") or 1)
    prog_lim = max(1, int(pve.get("progressLimit") or 17))
    rounds_left = max(0, prog_lim - prog)
    boss_rev = bool(pve.get("bossRevealed", False))
    boss_hp_ratio = float(pve.get("bossHpRatio", 1.0))
    boss_dist = float(pve.get("selfBossDist", 12.0))
    urgent_boss = boss_rev and (rounds_left <= 3 or boss_hp_ratio <= 0.30)

    # 1. Universal disabled / affordability / duplicate-chip mask
    for i, act in enumerate(actions):
        atype = str(act.get("type") or act.get("t") or "")
        if atype == "pick_chip":
            atype = "chip"
        cost = int(act.get("cost") or act.get("c") or 0)
        item_id = int(act.get("itemId") or act.get("id") or 0)
        enabled = bool(act.get("enabled", act.get("en", True)))
        if not enabled:
            scores[i] = -1e4
            guards[i] = True
            reasons[i] = "当前不可选"
            guard_triggered = True
        elif atype == "buy_card" and (cost > gold or hand_cnt >= hand_lim):
            scores[i] = -1e4
            guards[i] = True
            reasons[i] = "手牌已满" if hand_cnt >= hand_lim else f"星币不足（需{cost}）"
            guard_triggered = True
        elif atype == "play_card" and cost > residue_cost:
            scores[i] = -1e4
            guards[i] = True
            reasons[i] = "战斗费用不足"
            guard_triggered = True
        elif atype == "chip" and item_id in owned_chips:
            scores[i] -= 1.5
            reasons[i] = "已持有同类筹码，降低优先级"

    # 2. Exact Combat Arithmetic UXGuard
    moses_zero = bool(fight.get("mosesZeroMark", False))
    d6 = _uniform(1, 6)

    if kind == "FightDefendDodge" and fight:
        eff_hp = max(
            1,
            hp
            + max(0, int(fight.get("flatRed") or 0))
            - max(0, int(fight.get("poisonDmg") or 0)),
        )
        atk_base = _uniform(int(fight.get("oppAtkMin") or 0), int(fight.get("oppAtkMax") or 0))
        rev_die = int(fight.get("revealedDie") or fight.get("atkDie") or 0)
        if moses_zero:
            atk_die = {0: 1.0}
        elif 1 <= rev_die <= 6:
            atk_die = {rev_die: 1.0}
        else:
            atk_die = d6
        atk_tot = _convolve(atk_base, atk_die)
        def_tot = _convolve(_uniform(int(fight.get("selfDefMin") or 0), int(fight.get("selfDefMax") or 0)), d6)
        bonus = int(fight.get("bonusDmg") or 0)

        def_ko, def_dmg = _eval_atk_vs_def(atk_tot, def_tot, eff_hp, bonus)
        def_surv = 1.0 - def_ko
        dodge_avail = bool(fight.get("dodgeAvail", False))
        dodge_prob, dodge_surv, dodge_dmg = _eval_dodge(atk_base, atk_die, eff_hp, moses_stacks, dodge_avail, bonus)

        hero_id = int(self_d.get("heroId") or 0)
        for i, act in enumerate(actions):
            atype = str(act.get("type") or act.get("t") or "")
            if atype == "dodge":
                if not dodge_avail:
                    scores[i] = -1e4
                    guards[i] = True
                    reasons[i] = "本次不可闪避"
                    guard_triggered = True
                elif moses_zero and dodge_prob >= 0.999:
                    scores[i] = 52.0
                    guards[i] = True
                    reasons[i] = "UXGuard: 摩西破绽锁敌0骰，闪避100%无伤"
                    guard_triggered = True
                elif def_surv <= 0.001 and dodge_surv > 0.01:
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御必倒，闪避存活 {dodge_surv * 100:.1f}%"
                    guard_triggered = True
                elif dodge_surv > def_surv + 0.04:
                    scores[i] = 48.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 闪避存活更高({dodge_surv * 100:.1f}% > {def_surv * 100:.1f}%)"
                    guard_triggered = True
                else:
                    moses_stack_bonus = 2.0 if (hero_id == 125 and moses_stacks < 3 and dodge_surv >= 0.999 and dodge_prob >= 0.50) else 0.0
                    scores[i] = dodge_surv * 15.0 - dodge_dmg * 0.45 + moses_stack_bonus
                    reasons[i] = f"闪避成功率 {dodge_prob * 100:.1f}% · 总存活 {dodge_surv * 100:.1f}% · 均伤 {dodge_dmg:.1f}"
            elif atype == "defend":
                if not dodge_avail or (def_surv >= 0.999 and dodge_surv < 0.999 and not moses_zero):
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御100%存活（均伤 {def_dmg:.1f}），零暴毙风险"
                    guard_triggered = True
                elif def_surv > dodge_surv + 0.04 and not moses_zero:
                    scores[i] = 48.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御存活更高({def_surv * 100:.1f}% > {dodge_surv * 100:.1f}%)"
                    guard_triggered = True
                else:
                    scores[i] = def_surv * 15.0 - def_dmg * 0.45
                    reasons[i] = f"防御存活 {def_surv * 100:.1f}% · 均伤 {def_dmg:.1f}"

    elif kind == "FightChallenge" and fight:
        our_atk = _convolve(_uniform(int(fight.get("selfAtkMin") or 0), int(fight.get("selfAtkMax") or 0)), d6)
        opp_def_die = {0: 1.0} if moses_zero else d6
        opp_def = _convolve(_uniform(int(fight.get("oppDefMin") or 0), int(fight.get("oppDefMax") or 0)), opp_def_die)
        bonus = int(fight.get("bonusDmg") or 0)
        ko, dmg = _eval_atk_vs_def(our_atk, opp_def, max(1, int(fight.get("oppHp") or 1)), bonus)
        can_skip = bool(fight.get("canSkip", True))
        can_counter = bool(fight.get("canCounter", True))
        is_boss_tgt = bool(fight.get("isBossTarget", False)) or (
            actions and int(actions[0].get("itemId") or actions[0].get("id") or 0) == 1067
        )

        # Compute exact survival against counterattack (including true_culprit bonusDmg & flatRed)!
        c_bonus = int(fight.get("bonusDmg") or 0)
        c_eff_hp = max(1, hp + max(0, int(fight.get("flatRed") or 0)))
        if can_counter and not moses_zero:
            c_atk_base = _uniform(int(fight.get("oppAtkMin") or 0), int(fight.get("oppAtkMax") or 0))
            c_atk_tot = _convolve(c_atk_base, d6)
            c_def_tot = _convolve(_uniform(int(fight.get("selfDefMin") or 0), int(fight.get("selfDefMax") or 0)), d6)
            c_def_ko, c_def_dmg = _eval_atk_vs_def(c_atk_tot, c_def_tot, c_eff_hp, c_bonus)
            c_def_surv = 1.0 - c_def_ko
            _, c_ddg_surv, _ = _eval_dodge(c_atk_base, d6, c_eff_hp, moses_stacks, True, c_bonus)
            best_c_surv = max(c_def_surv, c_ddg_surv)
        else:
            c_def_dmg = 0.0
            best_c_surv = 1.0

        if not can_skip:
            for i, act in enumerate(actions):
                if (act.get("type") or act.get("t")) == "skip_challenge":
                    scores[i] = -1e4
                    guards[i] = True
                    reasons[i] = "强制战斗不可放过"
                    guard_triggered = True
        if ko >= 0.999:
            for i, act in enumerate(actions):
                if (act.get("type") or act.get("t")) == "challenge":
                    scores[i] = 52.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 100% 必杀（均伤 {dmg:.1f}）"
                    guard_triggered = True
        elif can_skip and can_counter and not moses_zero:
            # Anti-suicide stability rule using EXACT survival & post-hit HP buffer (never blind hp<=5 ignoring DEF!):
            min_safe_surv = 0.97 if is_support else (0.76 if (is_boss_tgt and boss_rev) else 0.84)
            sup_fragile = is_support and (best_c_surv < 0.97 or (hp - c_def_dmg <= 4 and c_def_dmg >= 2.5))
            dps_fragile = (not is_support) and (best_c_surv < 0.85 and hp - c_def_dmg <= 2) and not (is_boss_tgt and boss_rev and boss_hp_ratio <= 0.10)
            final_desperate_boss = (is_boss_tgt and boss_rev and rounds_left <= 2 and (ko >= 0.25 or dmg >= int(fight.get("oppHp") or 99) * 0.55))
            if (best_c_surv < min_safe_surv or sup_fragile or dps_fragile) and ko < 0.80 and not final_desperate_boss:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "skip_challenge":
                        scores[i] = 48.0
                        guards[i] = True
                        reasons[i] = f"UXGuard: 稳健保命（反击存活 {best_c_surv * 100:.0f}%，均伤 {c_def_dmg:.1f}，避免送进度）"
                        guard_triggered = True
            elif is_boss_tgt and boss_rev and best_c_surv >= min_safe_surv and not sup_fragile and not dps_fragile and dmg >= 4.0:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "challenge":
                        scores[i] = 48.0
                        guards[i] = True
                        reasons[i] = f"UXGuard: 安全集火显形 Boss（均伤 {dmg:.1f}，存活 {best_c_surv * 100:.0f}%）"
                        guard_triggered = True
        elif is_boss_tgt and boss_rev and dmg >= 3.0:
            for i, act in enumerate(actions):
                if (act.get("type") or act.get("t")) == "challenge":
                    scores[i] = 48.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 零反击集火 Boss（均伤 {dmg:.1f}）"
                    guard_triggered = True

    elif kind == "FightCard" and fight:
        is_atk = bool(fight.get("isAttacker", False))
        opp_hp = max(1, int(fight.get("oppHp") or 1))
        bonus = int(fight.get("bonusDmg") or 0)
        is_boss_tgt = bool(fight.get("isBossTarget", False)) or opp_hp >= 40
        if is_atk:
            our_atk = _convolve(_uniform(int(fight.get("selfAtkMin") or 0), int(fight.get("selfAtkMax") or 0)), d6)
            opp_def_die = {0: 1.0} if moses_zero else d6
            opp_def = _convolve(_uniform(int(fight.get("oppDefMin") or 0), int(fight.get("oppDefMax") or 0)), opp_def_die)
            ko, _ = _eval_atk_vs_def(our_atk, opp_def, opp_hp, bonus)
            if ko >= 0.999:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "finish_cards":
                        scores[i] = 50.0
                        guards[i] = True
                        reasons[i] = "UXGuard: 已 100% 必杀，节省战斗牌"
                        guard_triggered = True
            elif is_boss_tgt and boss_rev:
                # Never hoard attack cards against Revealed Boss! Prefer high damage-per-battle-point
                # (avoid burning 5 cost on 蓄力 +5 when 攻击(大/特大)/名刀 fits multiple cards!)
                best_card_i = -1
                best_gain = -1.0
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "play_card" and scores[i] > -500.0:
                        a1 = int(act.get("a1") or 1)
                        a2 = int(act.get("a2") or 3)
                        cid = int(act.get("itemId") or act.get("id") or 0)
                        cost = max(1, int(act.get("cost") or 1))
                        avg_d = 0.5 * (a1 + a2)
                        # Efficiency + raw burst (10008 暗影突袭 suppresses counterattack!)
                        val = avg_d / (0.65 + 0.35 * cost) + 0.25 * avg_d
                        if cid == 10008 and bool(fight.get("canCounter", True)) and not moses_zero:
                            val += 3.0
                        if cid == 10009 and residue_cost >= 5:
                            val -= 1.2  # 5-cost +5 蓄力 is worse than two 2-3 cost cards in same turn
                        if val > best_gain:
                            best_gain = val
                            best_card_i = i
                if best_card_i >= 0:
                    scores[best_card_i] = 48.0
                    guards[best_card_i] = True
                    reasons[best_card_i] = "UXGuard: 集火显形 Boss 倾泻高效攻击牌"
                    guard_triggered = True
        else:
            # Defending: lock a defense card whenever survival < 99.5% OR when heavy damage would drop HP into lethal zone!
            rev_die = int(fight.get("revealedDie") or fight.get("atkDie") or 0)
            eff_hp = max(
                1,
                hp
                + max(0, int(fight.get("flatRed") or 0))
                - max(0, int(fight.get("poisonDmg") or 0)),
            )
            atk_base = _uniform(int(fight.get("oppAtkMin") or 0), int(fight.get("oppAtkMax") or 0))
            atk_die = {0: 1.0} if moses_zero else ({rev_die: 1.0} if 1 <= rev_die <= 6 else d6)
            atk_tot = _convolve(atk_base, atk_die)
            def_min = int(fight.get("selfDefMin") or 0)
            def_ko0, def_dmg0 = _eval_atk_vs_def(atk_tot, _convolve({def_min: 1.0}, d6), eff_hp, bonus)
            surv0 = 1.0 - def_ko0
            heavy_hit = (not moses_zero) and (def_dmg0 >= 4.2 or (eff_hp - def_dmg0 <= max(5, int(max_hp * 0.45))))
            if (surv0 < 0.995 or heavy_hit) and not moses_zero:
                best_save_i = -1
                best_gain = 0.0
                best_surv = surv0
                best_dmg = def_dmg0
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "play_card" and scores[i] > -500.0:
                        a1 = int(act.get("a1") or 1)
                        a2 = int(act.get("a2") or 3)
                        cost = max(1, int(act.get("cost") or 1))
                        ko1, dmg1 = _eval_atk_vs_def(atk_tot, _convolve(_uniform(def_min + a1, def_min + a2), d6), eff_hp, bonus)
                        s1 = 1.0 - ko1
                        # Prefer cheapest card that achieves safe survival & big damage cut
                        gain = (s1 - surv0) * 22.0 + (def_dmg0 - dmg1) * 0.75 - cost * 0.30
                        if (s1 > surv0 + 0.04 or (heavy_hit and def_dmg0 - dmg1 >= 2.0)) and gain > best_gain:
                            best_gain = gain
                            best_surv = s1
                            best_dmg = dmg1
                            best_save_i = i
                if best_save_i >= 0:
                    scores[best_save_i] = 50.0
                    guards[best_save_i] = True
                    reasons[best_save_i] = f"UXGuard: 防御牌保血线（存活 {surv0 * 100:.0f}%→{best_surv * 100:.0f}%，均伤 {def_dmg0:.1f}→{best_dmg:.1f}）"
                    guard_triggered = True
            elif surv0 >= 0.999 and def_dmg0 <= 1.8:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "finish_cards":
                        scores[i] = 48.0
                        guards[i] = True
                        reasons[i] = "UXGuard: 不出牌已100%无危存活，省防牌"
                        guard_triggered = True

    # 3. FillingStation Star-Up Lock (with final-turn Boss kill override!)
    elif kind == "FillingStation":
        late_boss_abort = boss_rev and rounds_left <= 2 and (boss_hp_ratio <= 0.30 or boss_dist <= 6.0)
        if level < 3 and next_star > 0 and gold >= next_star and not late_boss_abort:
            for i, act in enumerate(actions):
                atype = str(act.get("type") or act.get("t") or "")
                if atype == "stop_upgrade" and bool(act.get("enabled", act.get("en", True))):
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 星币充足({gold}≥{next_star})，优先停留升星"
                    guard_triggered = True
        elif late_boss_abort:
            for i, act in enumerate(actions):
                atype = str(act.get("type") or act.get("t") or "")
                if atype == "continue_move" and bool(act.get("enabled", act.get("en", True))):
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = "UXGuard: 终局冲刺 Boss，不耽误回合停站升星"
                    guard_triggered = True

    # 4. ShopBuy Star-Up Gold Protection + Anti-Hoarding at Max Star
    elif kind == "ShopBuy":
        low_hp = hp <= max(3, int(max_hp * 0.45))
        if level < 3 and next_star > 0 and gold >= next_star:
            for i, act in enumerate(actions):
                atype = str(act.get("type") or act.get("t") or "")
                cost = int(act.get("cost") or act.get("c") or 0)
                if atype == "buy_card" and cost > 0 and (gold - cost) < next_star and scores[i] > -500.0:
                    if not low_hp:
                        scores[i] -= 4.0
                        reasons[i] = f"保护升星金({gold}-{cost}<{next_star})"
        # Always grab 0-gold free cards if hand has space!
        for i, act in enumerate(actions):
            atype = str(act.get("type") or act.get("t") or "")
            cost = int(act.get("cost") or act.get("c") or 0)
            if atype == "buy_card" and cost == 0 and scores[i] > -500.0:
                scores[i] += 5.0
                reasons[i] = "0 币白嫖卡必拿"
        # At 3★ with plenty of gold, suppress hoarding (skip_shop) when affordable cards exist
        if level >= 3 and gold >= 6 and hand_cnt < hand_lim:
            has_buyable = any(
                (a.get("type") or a.get("t")) == "buy_card" and scores[idx] > -500.0
                for idx, a in enumerate(actions)
            )
            if has_buyable:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "skip_shop":
                        scores[i] -= 2.5

    # 5. TargetSelect: skip already-marked monsters; focus Boss/Mission; smart MonsterPursuit (NEVER skip 0-counter free farm/heal!)
    elif kind == "TargetSelect":
        is_pursuit = any((a.get("type") or a.get("t")) == "skip_challenge" for a in actions)
        has_zero_counter_mon = any(
            bool(a.get("enabled", a.get("en", True)))
            and (a.get("type") or a.get("t")) == "target_monster"
            and (int(a.get("a3") or 0) & 0x10000) == 0
            for a in actions
        )
        has_unmarked = any(
            bool(a.get("enabled", a.get("en", True)))
            and (a.get("type") or a.get("t")) == "target_monster"
            and (int(a.get("a3") or 0) & FLAG_TARGET_ALREADY_MARKED) == 0
            for a in actions
        )
        self_def = int(self_d.get("def") or 0)
        for i, act in enumerate(actions):
            if scores[i] <= -500.0:
                continue
            atype = str(act.get("type") or act.get("t") or "")
            flags = int(act.get("a3") or 0)
            item_id = int(act.get("itemId") or act.get("id") or 0)
            can_ctr = (flags & 0x10000) != 0
            if is_pursuit:
                # Safe tankiness estimate against Boss 1067 (ATK~8): hp + def >= 11 is safe!
                dps_safe_vs_boss = (hp >= 7) or (hp >= 5 and self_def >= 5) or (boss_rev and boss_hp_ratio <= 0.10)
                sup_safe_vs_boss = (hp >= max(10, int(max_hp * 0.72)) and self_def >= 3)
                if atype == "skip_challenge":
                    if has_zero_counter_mon:
                        scores[i] -= 2.5  # Never walk out empty-handed when a 0-counter teapot/thief/wizard exists!
                    elif is_support and not sup_safe_vs_boss:
                        scores[i] += 5.0
                        reasons[i] = "辅助血线/防御不足，安全退出突击门"
                    elif not is_support and not dps_safe_vs_boss:
                        scores[i] += 4.5
                        reasons[i] = "输出血线危急，避免突击送进度"
                elif atype == "target_monster":
                    if not can_ctr:
                        # 0-counter monsters (1023 teapot heals +2 HP!, 1001 thief +5g, 1022/1024 missions) are 100% risk-free!
                        if is_support and not sup_safe_vs_boss:
                            scores[i] += 4.5 + (1.5 if item_id == 1023 else 0.0)
                            reasons[i] = "零反击安全突击（补经济/回血）"
                        elif not is_support and not dps_safe_vs_boss:
                            scores[i] += 4.0 + (1.5 if item_id == 1023 else 0.0)
                    elif boss_rev and item_id == 1067:
                        if not is_support and dps_safe_vs_boss:
                            scores[i] = 50.0
                            guards[i] = True
                            reasons[i] = "UXGuard: 突击门直传集火显形 Boss"
                            guard_triggered = True
                        elif is_support and not sup_safe_vs_boss:
                            scores[i] -= 5.5
                        elif not is_support and not dps_safe_vs_boss:
                            scores[i] -= 5.0
                    elif can_ctr and ((is_support and not sup_safe_vs_boss) or (not is_support and not dps_safe_vs_boss)):
                        scores[i] -= 4.0
            else:
                if has_unmarked and (flags & FLAG_TARGET_ALREADY_MARKED) != 0:
                    scores[i] -= 6.0
                    guards[i] = True
                    reasons[i] = "UXGuard: 该怪已持有我方标记，优先切未标目标"
                    guard_triggered = True
                elif boss_rev and item_id == 1067 and (flags & FLAG_TARGET_ALREADY_MARKED) == 0:
                    scores[i] += 3.5
                    reasons[i] = "显形 Boss 集火优先目标"
                elif (flags & FLAG_TARGET_IS_MISSION) != 0 and (flags & FLAG_TARGET_ALREADY_MARKED) == 0:
                    scores[i] += 1.2

    # 6. ForkRoute / MoveDice: Role-Aware Boss Intercept, MonsterPursuit Portal & Support Survival Guard
    elif kind in ("ForkRoute", "MoveDice") and boss_rev:
        self_def = int(self_d.get("def") or 0)
        sup_healthy = (hp >= max(10, int(max_hp * 0.72)) and self_def >= 3)
        dps_healthy = (hp >= 7) or (hp >= 5 and self_def >= 5) or (boss_hp_ratio <= 0.12)
        for i, act in enumerate(actions):
            if scores[i] <= -500.0:
                continue
            flags = int(act.get("a3") or 0)
            tile_type = int(act.get("a2") or 0)
            if (flags & FLAG_TILE_PASS_BOSS) != 0:
                if (not is_support and dps_healthy) or (is_support and sup_healthy):
                    scores[i] += 5.0 if (not is_support or urgent_boss) else 1.8
                    reasons[i] = "路线直击显形 Boss"
                elif is_support and not sup_healthy:
                    scores[i] -= 4.2
                    reasons[i] = "辅助血线偏低，避开 Boss 正面防送进度"
            elif tile_type == 21 and not is_support and dps_healthy:
                scores[i] += 4.2
                reasons[i] = "突击门直传显形 Boss"
            elif tile_type == 20 and ((is_support and not sup_healthy) or (not is_support and hp <= max(6, int(max_hp * 0.45)))):
                scores[i] += 3.8
                reasons[i] = "低血线优先踩医疗格保命"

    probs = _softmax(scores, temp=0.65)
    order = sorted(range(n), key=lambda idx: (-scores[idx], idx))

    ranked: list[dict[str, Any]] = []
    for rank_pos, idx in enumerate(order):
        act = actions[idx]
        atype = str(act.get("type") or act.get("t") or "")
        label = str(act.get("label") or f"选项{idx + 1}")
        is_blocked = guards[idx] and scores[idx] <= -1000.0
        if is_blocked:
            badge = "不可选"
        elif rank_pos == 0:
            badge = "ONNX+Guard" if guards[idx] else "ONNX T0"
        elif rank_pos == 1 and probs[idx] >= 0.22:
            badge = "次选"
        else:
            badge = ""

        reason = reasons[idx] or (
            f"指针注意力置信 {probs[idx] * 100:.0f}%" if rank_pos == 0 else f"模型偏好 {probs[idx] * 100:.0f}%"
        )
        ranked.append(
            {
                "index": int(act.get("index", act.get("i", idx))),
                "type": atype,
                "itemId": int(act.get("itemId") or act.get("id") or 0),
                "label": label,
                "score": round(float(scores[idx]), 4),
                "prob": round(float(probs[idx]), 4),
                "badge": badge,
                "reason": reason,
                "guard": bool(guards[idx]),
            }
        )

    top = ranked[0] if ranked else None
    headline = (
        f"ONNX 首选 [{top['label']}]（{top['prob'] * 100:.0f}%）"
        if top
        else "无可用选项"
    )
    summary = top["reason"] if top else ""
    return ranked, guard_triggered, headline, summary
