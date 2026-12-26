"""
Deterministic Astral Party UXGuard v2 post-processor.

Sits strictly AFTER neural pointer logits and BEFORE returning recommendations:
  1. Masks disabled / sold-out / unaffordable shop & battle card actions to -1e4.
  2. In combat (FightDefendDodge / FightChallenge / FightCard), runs exact discrete 1..6 dice
     convolution (honoring Moses 1250201 zero-dice mark & 1251201 min-dodge-die stacks) so
     neural models can NEVER recommend a 100% lethal defend over dodge, an impossible dodge,
     skipping a mandatory challenge, or wasting battle cards on an already 100% kill.
  3. In FillingStation, locks Stop-to-Upgrade whenever gold >= nextStarGold and level < 3.
  4. In ShopBuy, protects star-up gold unless free card or critically low HP heal/defend.
  5. In TargetSelect, suppresses already-marked targets when unmarked legal targets exist.
  6. Penalizes duplicate already-owned chips if an unowned chip is offered.
"""

from __future__ import annotations

import math
from typing import Any

from .schema import FLAG_TARGET_ALREADY_MARKED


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
    owned_chips = set(int(x) for x in (self_d.get("ownedChips") or self_d.get("relics") or []) if int(x) > 0)

    n = len(actions)
    raw_s = [float(raw_logits[i]) if i < len(raw_logits) else -5.0 for i in range(n)]
    # Shift-invariant centering on valid actions so neural logit magnitude never breaks UXGuard thresholds!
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
            scores[i] -= 1.25
            reasons[i] = "已持有同类筹码，降低优先级"

    # 2. Exact Combat Arithmetic UXGuard (with Moses 1250201 zero-dice & 1251201 min-dodge)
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

        # Exact dodge probability & expected damage honoring Moses 1250201 & 1251201
        if not dodge_avail:
            dodge_prob = 0.0
            dodge_surv = 0.0
            dodge_dmg = 99.0
        else:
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
            dodge_prob = ddg_ok
            dodge_surv = ddg_surv_sum
            dodge_dmg = ddg_dmg_sum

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
                else:
                    scores[i] = dodge_surv * 12.0 - dodge_dmg * 0.45
                    reasons[i] = f"闪避成功率 {dodge_prob * 100:.1f}% · 总存活 {dodge_surv * 100:.1f}% · 均伤 {dodge_dmg:.1f}"
            elif atype == "defend":
                if not dodge_avail or (def_surv >= 0.999 and dodge_surv < 0.999 and not moses_zero):
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御100%存活（均伤 {def_dmg:.1f}），避免闪避暴毙风险"
                    guard_triggered = True
                elif def_surv >= 0.999 and def_dmg <= 1.5 and not moses_zero:
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御必活且均伤仅 {def_dmg:.1f}"
                    guard_triggered = True
                else:
                    scores[i] = def_surv * 12.0 - def_dmg * 0.45
                    reasons[i] = f"防御存活 {def_surv * 100:.1f}% · 均伤 {def_dmg:.1f}"

    elif kind == "FightChallenge" and fight:
        our_atk = _convolve(_uniform(int(fight.get("selfAtkMin") or 0), int(fight.get("selfAtkMax") or 0)), d6)
        opp_def_die = {0: 1.0} if moses_zero else d6
        opp_def = _convolve(_uniform(int(fight.get("oppDefMin") or 0), int(fight.get("oppDefMax") or 0)), opp_def_die)
        ko, dmg = _eval_atk_vs_def(our_atk, opp_def, max(1, int(fight.get("oppHp") or 1)), int(fight.get("bonusDmg") or 0))
        can_skip = bool(fight.get("canSkip", True))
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
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 100% 必杀（均伤 {dmg:.1f}）"
                    guard_triggered = True

    elif kind == "FightCard" and fight:
        is_atk = bool(fight.get("isAttacker", False))
        if is_atk:
            our_atk = _convolve(_uniform(int(fight.get("selfAtkMin") or 0), int(fight.get("selfAtkMax") or 0)), d6)
            opp_def_die = {0: 1.0} if moses_zero else d6
            opp_def = _convolve(_uniform(int(fight.get("oppDefMin") or 0), int(fight.get("oppDefMax") or 0)), opp_def_die)
            ko, _ = _eval_atk_vs_def(our_atk, opp_def, max(1, int(fight.get("oppHp") or 1)), int(fight.get("bonusDmg") or 0))
            if ko >= 0.999:
                for i, act in enumerate(actions):
                    if (act.get("type") or act.get("t")) == "finish_cards":
                        scores[i] = 50.0
                        guards[i] = True
                        reasons[i] = "UXGuard: 已 100% 必杀，节省战斗牌"
                        guard_triggered = True

    # 3. FillingStation Star-Up Lock
    elif kind == "FillingStation":
        if level < 3 and next_star > 0 and gold >= next_star:
            for i, act in enumerate(actions):
                atype = str(act.get("type") or act.get("t") or "")
                if atype == "stop_upgrade" and bool(act.get("enabled", act.get("en", True))):
                    scores[i] = 50.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 星币充足({gold}≥{next_star})，优先停留升星"
                    guard_triggered = True

    # 4. ShopBuy Star-Up Gold Protection (free cards & critical-HP rescue exempt)
    elif kind == "ShopBuy" and level < 3 and next_star > 0 and gold >= next_star:
        low_hp = hp <= max(3, int(max_hp * 0.4))
        for i, act in enumerate(actions):
            atype = str(act.get("type") or act.get("t") or "")
            cost = int(act.get("cost") or act.get("c") or 0)
            if atype == "buy_card" and cost > 0 and (gold - cost) < next_star and scores[i] > -500.0:
                if not low_hp:
                    scores[i] -= 3.0
                    reasons[i] = f"保护升星金({gold}-{cost}<{next_star})"

    # 5. TargetSelect: skip already-marked monsters when unmarked targets exist
    elif kind == "TargetSelect":
        has_unmarked = any(
            bool(a.get("enabled", a.get("en", True)))
            and (int(a.get("a3") or 0) & FLAG_TARGET_ALREADY_MARKED) == 0
            for a in actions
        )
        if has_unmarked:
            for i, act in enumerate(actions):
                if (int(act.get("a3") or 0) & FLAG_TARGET_ALREADY_MARKED) != 0 and scores[i] > -500.0:
                    scores[i] -= 4.0
                    guards[i] = True
                    reasons[i] = "UXGuard: 该怪已持有我方标记，优先切未标目标"
                    guard_triggered = True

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
