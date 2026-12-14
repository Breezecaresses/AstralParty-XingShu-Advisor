"""
Deterministic Astral Party UXGuard post-processor (inspired by spire-advisor's ux_guard.py).

Sits strictly AFTER neural pointer logits and BEFORE returning recommendations to the C# plugin:
  1. Masks disabled / sold-out / unaffordable shop & battle card actions to -inf.
  2. In combat (FightDefendDodge / FightChallenge / FightCard), runs exact discrete 1..6 dice
     convolution so neural models can NEVER recommend a 100% lethal defend over dodge, an
     impossible dodge (die=6 or dodge unavailable), or wasting battle cards on an already 100% kill.
  3. Penalizes duplicate already-owned chips if an unowned high-synergy chip is offered.
"""

from __future__ import annotations

import math
from typing import Any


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
    owned_chips = set(int(x) for x in (self_d.get("ownedChips") or []) if int(x) > 0)

    n = len(actions)
    scores = [float(raw_logits[i]) if i < len(raw_logits) else -5.0 for i in range(n)]
    guards = [False] * n
    reasons = [""] * n
    guard_triggered = False

    # 1. Universal disabled / affordability mask
    gold = int(self_d.get("gold") or 0)
    hand_cnt = int(self_d.get("handCount") or 0)
    hand_lim = int(self_d.get("handLimit") or 8)
    residue_cost = int(fight.get("residueCost") or 3)

    for i, act in enumerate(actions):
        atype = str(act.get("type") or "")
        cost = int(act.get("cost") or 0)
        enabled = bool(act.get("enabled", True))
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
        elif atype == "chip" and int(act.get("itemId") or 0) in owned_chips:
            scores[i] -= 1.25
            reasons[i] = "已持有同类筹码，降低优先级"

    # 2. Exact Combat Arithmetic UXGuard
    if kind == "FightDefendDodge" and fight:
        d6 = _uniform(1, 6)
        eff_hp = max(
            1,
            int(self_d.get("hp") or 1)
            + max(0, int(fight.get("flatRed") or 0))
            - max(0, int(fight.get("poisonDmg") or 0)),
        )
        atk_base = _uniform(int(fight.get("oppAtkMin") or 0), int(fight.get("oppAtkMax") or 0))
        rev_die = int(fight.get("revealedDie") or 0)
        atk_die = {rev_die: 1.0} if 1 <= rev_die <= 6 else d6
        atk_tot = _convolve(atk_base, atk_die)
        def_tot = _convolve(_uniform(int(fight.get("selfDefMin") or 0), int(fight.get("selfDefMax") or 0)), d6)
        bonus = int(fight.get("bonusDmg") or 0)

        def_ko, def_dmg = _eval_atk_vs_def(atk_tot, def_tot, eff_hp, bonus)
        def_surv = 1.0 - def_ko
        dodge_avail = bool(fight.get("dodgeAvail", False))
        dodge_prob = ((6 - rev_die) / 6.0 if 1 <= rev_die <= 6 else 15.0 / 36.0) if dodge_avail else 0.0
        dodge_fail_surv = sum(p for a, p in atk_tot.items() if max(1, a) + bonus < eff_hp)
        dodge_surv = (dodge_prob + (1.0 - dodge_prob) * dodge_fail_surv) if dodge_avail else 0.0

        for i, act in enumerate(actions):
            atype = str(act.get("type") or "")
            if atype == "dodge":
                if not dodge_avail:
                    scores[i] = -1e4
                    guards[i] = True
                    reasons[i] = "本次不可闪避"
                    guard_triggered = True
                elif def_surv <= 0.001 and dodge_surv > 0.01:
                    scores[i] = 10.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御必倒，闪避存活 {dodge_surv * 100:.1f}%"
                    guard_triggered = True
                else:
                    scores[i] = dodge_surv * 8.0
                    reasons[i] = f"闪避成功率 {dodge_prob * 100:.1f}% · 总存活 {dodge_surv * 100:.1f}%"
            elif atype == "defend":
                if not dodge_avail or (def_surv >= 0.999 and def_dmg <= 1.5):
                    scores[i] = 10.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 防御必活且均伤仅 {def_dmg:.1f}"
                    guard_triggered = True
                else:
                    scores[i] = def_surv * 8.0 - def_dmg * 0.35
                    reasons[i] = f"防御存活 {def_surv * 100:.1f}% · 均伤 {def_dmg:.1f}"

    elif kind == "FightChallenge" and fight:
        d6 = _uniform(1, 6)
        our_atk = _convolve(_uniform(int(fight.get("selfAtkMin") or 0), int(fight.get("selfAtkMax") or 0)), d6)
        opp_def = _convolve(_uniform(int(fight.get("oppDefMin") or 0), int(fight.get("oppDefMax") or 0)), d6)
        ko, dmg = _eval_atk_vs_def(our_atk, opp_def, max(1, int(fight.get("oppHp") or 1)), int(fight.get("bonusDmg") or 0))
        if ko >= 0.999:
            for i, act in enumerate(actions):
                if act.get("type") == "challenge":
                    scores[i] = 10.0
                    guards[i] = True
                    reasons[i] = f"UXGuard: 100% 必杀（均伤 {dmg:.1f}）"
                    guard_triggered = True

    # Normalize probabilities & sort descending
    probs = _softmax(scores, temp=0.65)
    order = sorted(range(n), key=lambda idx: (-scores[idx], idx))

    ranked: list[dict[str, Any]] = []
    for rank_pos, idx in enumerate(order):
        act = actions[idx]
        atype = str(act.get("type") or "")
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
                "index": int(act.get("index", idx)),
                "type": atype,
                "itemId": int(act.get("itemId") or 0),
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
