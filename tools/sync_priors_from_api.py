#!/usr/bin/env python3
"""
Sync anonymized Astral Party empirical Hero x Chip priors, chip/card metadata,
and archetype keywords from the live XingShu public match-stats API and local
static game catalogs.

Outputs:
  1) ml/data/catalog_priors.json
  2) plugin/src/Engine/ChipPriorCatalog.Generated.cs

Zero PII: strictly aggregated hero/chip/card statistics (no UIDs, nicknames,
room IDs, or private records).
"""

from __future__ import annotations

import argparse
import datetime
import json
import math
import re
import sys
import urllib.request
from pathlib import Path
from typing import Any

DEFAULT_API_URL = "https://astralparty-xingshu.lanxichaxu.cn/api/stats/matches?mode=pve&days=90"
DEFAULT_REPLAY_CATALOG = Path(r"E:\工作流\星引擎插件\XingShu-Server\xingshu_server\replay_catalog.json")
DEFAULT_GAME_CATALOG = Path(r"E:\工作流\星枢源码\AstralParty-Hub\src\shared\gameCatalog.generated.json")

# Archetype bitflags (must match ChipArchetypeFlags in C#)
ARCH_NONE = 0
ARCH_ATTACK = 1 << 0       # 攻击/普攻/暴击/挑战
ARCH_DEFENSE = 1 << 1      # 防御/护盾/生命/治愈/反击
ARCH_CARD = 1 << 2         # 效果牌/出牌数/摸牌/射程
ARCH_ECONOMY = 1 << 3      # 星币/商店/转账/存款
ARCH_SKILL = 1 << 4        # 主动技能/冷却缩减
ARCH_MARK = 1 << 5         # 标记/易伤
ARCH_MOVE = 1 << 6         # 移动速度/骰子点数
ARCH_SUPPORT = 1 << 7      # 友方/治疗/转账/辅助
ARCH_BUILDING = 1 << 8     # 建筑/植物/线索
ARCH_CURSE = 1 << 9        # 诅咒/罪证/赤红之毒

QUALITY_MAP = {
    "蓝": 1, "蓝色": 1, 1: 1,
    "紫": 2, "紫色": 2, 2: 2,
    "金": 3, "金色": 3, 3: 3,
    "红": 4, "红色": 4, 4: 4,
}


def strip_ubb(text: str) -> str:
    if not text:
        return ""
    s = re.sub(r"<img[^>]*>", "[图标]", text)
    s = re.sub(r"\[/?color[^\]]*\]", "", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s


def infer_chip_archetypes(name: str, desc: str, tag: str) -> int:
    text = f"{name} {desc} {tag}"
    flags = ARCH_NONE
    if tag == "Attack" or any(k in text for k in ("攻击力", "攻击时", "击倒", "挑战", "伤害+", "反击")):
        flags |= ARCH_ATTACK
    if tag == "Defense" or any(k in text for k in ("防御力", "生命值", "护盾", "恢复", "回复", "减伤", "治愈", "受到伤害")):
        flags |= ARCH_DEFENSE
    if tag == "Card" or any(k in text for k in ("效果牌", "手牌", "出牌数", "卡牌", "射程", "轨道炮", "蛋糕", "复制")):
        flags |= ARCH_CARD
    if any(k in text for k in ("星币", "商店", "售价", "余额", "存钱")):
        flags |= ARCH_ECONOMY
    if any(k in text for k in ("主动技能", "冷却", "电池", "技能")):
        flags |= ARCH_SKILL
    if any(k in text for k in ("标记", "瞄具", "喷罐", "标靶", "飞镖", "箭袋")):
        flags |= ARCH_MARK
    if any(k in text for k in ("移动速度", "移动点数", "骰子", "轮滑", "扫帚")):
        flags |= ARCH_MOVE
    if tag == "Support" or any(k in text for k in ("友方", "转账", "所有角色", "治疗友方")):
        flags |= ARCH_SUPPORT
    if any(k in text for k in ("建筑", "植物", "线索")):
        flags |= ARCH_BUILDING
    if any(k in text for k in ("诅咒", "罪证", "赤红之毒", "问题学生")):
        flags |= ARCH_CURSE
    return flags


def infer_card_role(card_type: int, name: str, desc: str) -> tuple[int, float]:
    """Return (role_code, base_value_score) for shop/combat scoring.
    role_code: 1=AttackBattle, 2=DefendBattle, 3=EffectDamage, 4=HealBuff, 5=UtilityMove, 6=Economy, 7=Building, 0=Other
    """
    t = f"{name} {desc}"
    if card_type == 1:  # Battle attack card
        base = 0.68
        if "(大)" in name or "高" in name or "+2~6" in t or "+3" in t:
            base = 0.80
        elif "(小)" in name:
            base = 0.45
        return (1, base)
    if card_type == 2:  # Battle defense card
        base = 0.65
        if "(大)" in name or "+2~6" in t or "必闪" in t or "格挡" in t:
            base = 0.78
        elif "(小)" in name:
            base = 0.44
        return (2, base)
    if any(k in t for k in ("遥控", "自选点数", "传送", "瞬间移动")):
        return (5, 0.88)
    if any(k in t for k in ("伤害", "轨道炮", "轰炸", "激光", "炮", "手雷", "攻击目标", "造成")):
        base = 0.76
        if any(k in t for k in ("所有", "范围", "额外", "轨道炮")):
            base = 0.86
        return (3, base)
    if any(k in t for k in ("恢复", "回复", "治疗", "生命", "护盾", "治愈")):
        return (4, 0.70)
    if any(k in t for k in ("建筑", "种植", "搭建")):
        return (7, 0.66)
    if any(k in t for k in ("星币", "抽", "获得", "摸")):
        return (6, 0.72)
    return (5, 0.58)


def fetch_live_stats(url: str) -> dict[str, Any]:
    # Direct connection (avoid system proxy interference for domestic CDN)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    req = urllib.request.Request(url, headers={"User-Agent": "XingShuAdvisor/0.1"})
    with opener.open(req, timeout=25) as resp:
        return json.loads(resp.read().decode("utf-8"))


def cs_escape(s: str) -> str:
    return (
        s.replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("\r", "")
        .replace("\n", "\\n")
    )


def build_priors(
    stats: dict[str, Any],
    replay_catalog: dict[str, Any],
    game_catalog: dict[str, Any],
) -> dict[str, Any]:
    heroes: dict[str, dict[str, Any]] = {}
    chips: dict[str, dict[str, Any]] = {}
    cards: dict[str, dict[str, Any]] = {}
    hero_chip_priors: dict[str, dict[str, dict[str, float]]] = {}

    # 1. Load static heroes
    for hid_str, hname in (replay_catalog.get("characters") or {}).items():
        hid = int(hid_str)
        heroes[str(hid)] = {
            "heroId": hid,
            "name": hname,
            "winRate": 0.90,
            "pickRate": 0.02,
            "matches": 0,
            "avgDamage": 50.0,
            "avgHealing": 2.0,
            "avgTransfer": 2.0,
            "archetypeMask": ARCH_ATTACK,
        }

    # 2. Load static chips from gameCatalog + replay_catalog
    for ch in game_catalog.get("chips") or []:
        cid = int(ch["id"])
        name = ch.get("name", f"筹码#{cid}")
        desc = strip_ubb(ch.get("description", ""))
        tags = ch.get("tags") or []
        tag = tags[0] if tags else "Generic"
        q = int(ch.get("quality", 1))
        chips[str(cid)] = {
            "chipId": cid,
            "name": name,
            "quality": q,
            "tag": tag,
            "desc": desc,
            "archetypeMask": infer_chip_archetypes(name, desc, tag),
            "globalPickRate": 0.0,
            "globalCount": 0,
        }

    for cid_str, ch in (replay_catalog.get("chips") or {}).items():
        cid = int(cid_str)
        name = ch.get("name", f"筹码#{cid}")
        desc = strip_ubb(ch.get("desc", ""))
        tag = ch.get("tag", "Generic")
        q = QUALITY_MAP.get(ch.get("quality", 1), 1)
        existing = chips.get(str(cid))
        arch = infer_chip_archetypes(name, desc, tag)
        if existing:
            existing["tag"] = tag
            existing["archetypeMask"] |= arch
            if not existing["desc"]:
                existing["desc"] = desc
        else:
            chips[str(cid)] = {
                "chipId": cid,
                "name": name,
                "quality": q,
                "tag": tag,
                "desc": desc,
                "archetypeMask": arch,
                "globalPickRate": 0.0,
                "globalCount": 0,
            }

    # 3. Load static cards from gameCatalog
    for cd in game_catalog.get("cards") or []:
        cid = int(cd["id"])
        name = cd.get("name", f"卡牌#{cid}")
        desc = strip_ubb(cd.get("description", ""))
        ctype = int(cd.get("type", 0))
        cost = int(cd.get("cost", 1))
        params = [int(x) for x in (cd.get("params") or []) if isinstance(x, (int, float))]
        role, base_val = infer_card_role(ctype, name, desc)
        min_bonus = params[0] if len(params) >= 1 else 0
        max_bonus = params[1] if len(params) >= 2 else min_bonus
        cards[str(cid)] = {
            "cardId": cid,
            "name": name,
            "type": ctype,
            "cost": cost,
            "role": role,
            "baseValue": round(base_val, 4),
            "minBonus": min_bonus,
            "maxBonus": max_bonus,
            "desc": desc[:120],
        }

    # 4. Merge live empirical chip global rates & topHeroes
    overview = stats.get("overview") or {}
    chip_samples_total = int(overview.get("chipSamples") or overview.get("playerChipSamples") or 47977)
    for row in stats.get("chips") or []:
        cid = int(row["chipId"])
        key = str(cid)
        pr = float(row.get("pickRate", 0.0)) / 100.0
        cnt = int(row.get("count", 0))
        if key not in chips:
            name = row.get("name", f"筹码#{cid}")
            desc = strip_ubb(row.get("desc", ""))
            tag = row.get("tag", "Generic")
            q = QUALITY_MAP.get(row.get("quality", 1), 1)
            chips[key] = {
                "chipId": cid,
                "name": name,
                "quality": q,
                "tag": tag,
                "desc": desc,
                "archetypeMask": infer_chip_archetypes(name, desc, tag),
                "globalPickRate": pr,
                "globalCount": cnt,
            }
        else:
            chips[key]["globalPickRate"] = round(pr, 5)
            chips[key]["globalCount"] = cnt

    # 5. Merge live empirical Hero stats & Hero x Chip topChips!
    for hrow in stats.get("heroes") or []:
        hid = int(hrow["heroId"])
        hkey = str(hid)
        avg_dmg = float(hrow.get("avgDamage", 50.0))
        avg_heal = float(hrow.get("avgHealing", 2.0))
        avg_xfer = float(hrow.get("avgTransfer", 2.0))
        avg_atk = float(hrow.get("avgAttack", 1.0))
        avg_def = float(hrow.get("avgDefense", 1.5))

        # Infer hero archetype preference from empirical gameplay stats + topChips
        h_arch = ARCH_NONE
        if avg_dmg >= 75.0 or avg_atk >= 2.2:
            h_arch |= ARCH_ATTACK
        if avg_heal >= 5.0 or avg_xfer >= 8.0:
            h_arch |= ARCH_SUPPORT
        if avg_def >= 2.8:
            h_arch |= ARCH_DEFENSE

        top_chips = hrow.get("topChips") or []
        per_hero_map: dict[str, dict[str, float]] = {}
        arch_votes: dict[int, float] = {}
        for tc in top_chips:
            cid = int(tc["chipId"])
            c_pr = float(tc.get("pickRate", 0.0)) / 100.0
            c_cnt = int(tc.get("count", 0))
            g_pr = chips.get(str(cid), {}).get("globalPickRate", 0.03)
            # Smoothed empirical lift: how much more strongly this hero prefers this chip vs baseline
            lift = (c_pr + 0.015) / (max(g_pr, 0.015) + 0.015)
            lift = max(0.35, min(3.50, lift))
            per_hero_map[str(cid)] = {
                "pickRate": round(c_pr, 5),
                "lift": round(lift, 4),
                "count": c_cnt,
            }
            cmask = chips.get(str(cid), {}).get("archetypeMask", 0)
            for bit in range(10):
                b = 1 << bit
                if cmask & b:
                    arch_votes[b] = arch_votes.get(b, 0.0) + c_pr

        # Add top-2 empirical chip archetypes to hero's archetype mask
        for bit, weight in sorted(arch_votes.items(), key=lambda kv: -kv[1])[:3]:
            if weight >= 0.25:
                h_arch |= bit
        if h_arch == ARCH_NONE:
            h_arch = ARCH_ATTACK | ARCH_CARD

        heroes[hkey] = {
            "heroId": hid,
            "name": hrow.get("name", heroes.get(hkey, {}).get("name", f"角色#{hid}")),
            "winRate": round(float(hrow.get("winRate", 90.0)) / 100.0, 4),
            "pickRate": round(float(hrow.get("pickRate", 2.0)) / 100.0, 4),
            "matches": int(hrow.get("matches", 0)),
            "avgDamage": round(avg_dmg, 2),
            "avgHealing": round(avg_heal, 2),
            "avgTransfer": round(avg_xfer, 2),
            "archetypeMask": h_arch,
        }
        if per_hero_map:
            hero_chip_priors[hkey] = per_hero_map

    # Also backfill from chip.topHeroes when hero.topChips didn't list a specific chip
    for row in stats.get("chips") or []:
        cid = int(row["chipId"])
        g_pr = max(float(row.get("pickRate", 1.0)) / 100.0, 0.015)
        for th in row.get("topHeroes") or []:
            hid = int(th["heroId"])
            hkey = str(hid)
            ckey = str(cid)
            if hkey in hero_chip_priors and ckey in hero_chip_priors[hkey]:
                continue
            h_matches = max(heroes.get(hkey, {}).get("matches", 100), 50)
            est_pr = min(0.65, float(th.get("count", 0)) / float(h_matches))
            if est_pr >= 0.03:
                lift = max(0.50, min(3.0, (est_pr + 0.015) / (g_pr + 0.015)))
                hero_chip_priors.setdefault(hkey, {})[ckey] = {
                    "pickRate": round(est_pr, 5),
                    "lift": round(lift, 4),
                    "count": int(th.get("count", 0)),
                }

    return {
        "schemaVersion": 1,
        "generatedAtUtc": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "sourceApi": DEFAULT_API_URL,
        "overview": {
            "uniqueMatches": int(overview.get("uniqueMatches") or overview.get("totalMatches") or 0),
            "chipSamples": chip_samples_total,
            "heroCount": len(heroes),
            "chipCount": len(chips),
            "cardCount": len(cards),
        },
        "heroes": heroes,
        "chips": chips,
        "cards": cards,
        "heroChipPriors": hero_chip_priors,
    }


def emit_csharp(priors: dict[str, Any], out_path: Path) -> None:
    ov = priors["overview"]
    lines: list[str] = [
        "// <auto-generated>",
        "// Generated by tools/sync_priors_from_api.py from anonymized public Astral Party match statistics.",
        f"// GeneratedAtUtc: {priors['generatedAtUtc']}",
        f"// UniqueMatches: {ov['uniqueMatches']} | Heroes: {ov['heroCount']} | Chips: {ov['chipCount']} | Cards: {ov['cardCount']}",
        "// </auto-generated>",
        "",
        "using System.Collections.Generic;",
        "",
        "namespace XingShu.Advisor.Engine",
        "{",
        "    public static partial class ChipPriorCatalog",
        "    {",
        f"        public const string PriorSnapshotUtc = \"{priors['generatedAtUtc']}\";",
        f"        public const int PriorMatchSampleCount = {ov['uniqueMatches']};",
        "",
        "        private static void PopulateGeneratedData(",
        "            Dictionary<int, HeroPriorEntry> heroes,",
        "            Dictionary<int, ChipMetaEntry> chips,",
        "            Dictionary<int, CardMetaEntry> cards,",
        "            Dictionary<long, HeroChipAffinity> heroChips)",
        "        {",
    ]

    for hkey in sorted(priors["heroes"].keys(), key=lambda x: int(x)):
        h = priors["heroes"][hkey]
        lines.append(
            f"            heroes[{h['heroId']}] = new HeroPriorEntry({h['heroId']}, \"{cs_escape(h['name'])}\", "
            f"{h['winRate']:.4f}f, {h['pickRate']:.4f}f, {h['matches']}, {h['archetypeMask']});"
        )

    lines.append("")
    for ckey in sorted(priors["chips"].keys(), key=lambda x: int(x)):
        c = priors["chips"][ckey]
        lines.append(
            f"            chips[{c['chipId']}] = new ChipMetaEntry({c['chipId']}, \"{cs_escape(c['name'])}\", "
            f"{c['quality']}, \"{cs_escape(c['tag'])}\", {c['archetypeMask']}, {c['globalPickRate']:.5f}f, {c['globalCount']});"
        )

    lines.append("")
    for ckey in sorted(priors["cards"].keys(), key=lambda x: int(x)):
        cd = priors["cards"][ckey]
        lines.append(
            f"            cards[{cd['cardId']}] = new CardMetaEntry({cd['cardId']}, \"{cs_escape(cd['name'])}\", "
            f"{cd['type']}, {cd['cost']}, {cd['role']}, {cd['baseValue']:.4f}f, {cd['minBonus']}, {cd['maxBonus']});"
        )

    lines.append("")
    for hkey in sorted(priors["heroChipPriors"].keys(), key=lambda x: int(x)):
        hid = int(hkey)
        cmap = priors["heroChipPriors"][hkey]
        for ckey in sorted(cmap.keys(), key=lambda x: int(x)):
            cid = int(ckey)
            aff = cmap[ckey]
            packed = (hid << 32) | (cid & 0xFFFFFFFF)
            lines.append(
                f"            heroChips[{packed}L] = new HeroChipAffinity({aff['pickRate']:.5f}f, {aff['lift']:.4f}f, {aff['count']});"
            )

    lines.extend([
        "        }",
        "    }",
        "}",
        "",
    ])

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Sync Astral Party empirical priors to JSON and C#.")
    parser.add_argument("--api-url", default=DEFAULT_API_URL)
    parser.add_argument("--replay-catalog", type=Path, default=DEFAULT_REPLAY_CATALOG)
    parser.add_argument("--game-catalog", type=Path, default=DEFAULT_GAME_CATALOG)
    parser.add_argument("--out-json", type=Path, default=Path(__file__).resolve().parent.parent / "ml" / "data" / "catalog_priors.json")
    parser.add_argument("--out-cs", type=Path, default=Path(__file__).resolve().parent.parent / "plugin" / "src" / "Engine" / "ChipPriorCatalog.Generated.cs")
    args = parser.parse_args()

    print(f"[sync] Fetching live anonymized stats from {args.api_url} ...")
    stats = fetch_live_stats(args.api_url)
    replay_cat = json.loads(args.replay_catalog.read_text(encoding="utf-8")) if args.replay_catalog.exists() else {}
    game_cat = json.loads(args.game_catalog.read_text(encoding="utf-8")) if args.game_catalog.exists() else {}

    priors = build_priors(stats, replay_cat, game_cat)
    args.out_json.parent.mkdir(parents=True, exist_ok=True)
    args.out_json.write_text(json.dumps(priors, ensure_ascii=False, indent=2), encoding="utf-8")
    emit_csharp(priors, args.out_cs)

    total_pairs = sum(len(v) for v in priors["heroChipPriors"].values())
    print(
        f"[sync] Done! heroes={priors['overview']['heroCount']} "
        f"chips={priors['overview']['chipCount']} "
        f"cards={priors['overview']['cardCount']} "
        f"hero_chip_pairs={total_pairs}"
    )
    print(f"[sync] JSON -> {args.out_json}")
    print(f"[sync] C#   -> {args.out_cs}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
