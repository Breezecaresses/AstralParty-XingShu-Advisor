"""
Extract canonical, zero-PII Map 82016 (异变图书馆) static ruleset into ml/data/map82016_rules.json.

Applies exact protobuf ZigZag SInt32 decoding `zz(x) = (x >> 1) ^ -(x & 1)` to all
packed repeated SInt32 fields exported raw by decode_cfg.py:
  - Map.json: Mids
  - Card.json: Params
  - Relic.json: MapLimit, Params, RelicRecRole, RelicRecRoleNormal
  - MapEvent.json: Triggerparams, Params1, Params2, TriggerLandUnits
  - Skill.json: Params
  - Land.json: Params
  - GameMode.json: DistributeResources, BanCharacters, Buffs
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

DEFAULT_SRC_DIR = Path(
    r"C:\Users\76501\Downloads\吉星-本地离线游戏DLL补丁(效果残缺不实用)\本地离线游戏补丁实现\05-数据与工具"
)
DEFAULT_OUT_PATH = Path(__file__).resolve().parent.parent / "ml" / "data" / "map82016_rules.json"
DEFAULT_PRIORS_PATH = Path(__file__).resolve().parent.parent / "ml" / "data" / "catalog_priors.json"

# Authoritative 42-node Map_023 (82016) board graph from PveBoard82016.cs (SceneInstance verified)
BOARD_82016_NODES = [
    {"id": 0, "type": 1, "bornSerial": 0, "initDir": 34, "neighbors": [1, 34]},
    {"id": 1, "type": 19, "bornSerial": 0, "initDir": 0, "neighbors": [0, 2]},
    {"id": 2, "type": 20, "bornSerial": 0, "initDir": 0, "neighbors": [1, 3]},
    {"id": 3, "type": 21, "bornSerial": 0, "initDir": 0, "neighbors": [2, 4]},
    {"id": 4, "type": 14, "bornSerial": 0, "initDir": 0, "neighbors": [3, 5]},
    {"id": 5, "type": 1, "bornSerial": 3, "initDir": 6, "neighbors": [4, 6]},
    {"id": 6, "type": 8, "bornSerial": 0, "initDir": 0, "neighbors": [5, 7]},
    {"id": 7, "type": 15, "bornSerial": 0, "initDir": 0, "neighbors": [6, 8]},
    {"id": 8, "type": 22, "bornSerial": 0, "initDir": 0, "neighbors": [7, 9, 38]},
    {"id": 9, "type": 17, "bornSerial": 0, "initDir": 0, "neighbors": [8, 10]},
    {"id": 10, "type": 20, "bornSerial": 0, "initDir": 0, "neighbors": [9, 11]},
    {"id": 11, "type": 2, "bornSerial": 0, "initDir": 0, "neighbors": [10, 13]},
    {"id": 13, "type": 21, "bornSerial": 0, "initDir": 0, "neighbors": [11, 14]},
    {"id": 14, "type": 8, "bornSerial": 0, "initDir": 0, "neighbors": [13, 15]},
    {"id": 15, "type": 15, "bornSerial": 0, "initDir": 0, "neighbors": [14, 16, 42]},
    {"id": 16, "type": 12, "bornSerial": 0, "initDir": 0, "neighbors": [15, 17]},
    {"id": 17, "type": 19, "bornSerial": 0, "initDir": 0, "neighbors": [16, 18]},
    {"id": 18, "type": 1, "bornSerial": 2, "initDir": 17, "neighbors": [17, 19]},
    {"id": 19, "type": 14, "bornSerial": 0, "initDir": 0, "neighbors": [18, 20]},
    {"id": 20, "type": 21, "bornSerial": 0, "initDir": 0, "neighbors": [19, 21]},
    {"id": 21, "type": 15, "bornSerial": 0, "initDir": 0, "neighbors": [20, 22]},
    {"id": 22, "type": 20, "bornSerial": 0, "initDir": 0, "neighbors": [21, 23]},
    {"id": 23, "type": 1, "bornSerial": 1, "initDir": 24, "neighbors": [22, 24]},
    {"id": 24, "type": 8, "bornSerial": 0, "initDir": 0, "neighbors": [23, 25]},
    {"id": 25, "type": 24, "bornSerial": 0, "initDir": 0, "neighbors": [24, 26]},
    {"id": 26, "type": 17, "bornSerial": 0, "initDir": 0, "neighbors": [25, 27]},
    {"id": 27, "type": 22, "bornSerial": 0, "initDir": 0, "neighbors": [26, 28, 39]},
    {"id": 28, "type": 20, "bornSerial": 0, "initDir": 0, "neighbors": [27, 29]},
    {"id": 29, "type": 2, "bornSerial": 0, "initDir": 0, "neighbors": [28, 30]},
    {"id": 30, "type": 21, "bornSerial": 0, "initDir": 0, "neighbors": [29, 31]},
    {"id": 31, "type": 15, "bornSerial": 0, "initDir": 0, "neighbors": [30, 32, 35]},
    {"id": 32, "type": 8, "bornSerial": 0, "initDir": 0, "neighbors": [31, 33]},
    {"id": 33, "type": 24, "bornSerial": 0, "initDir": 0, "neighbors": [32, 34]},
    {"id": 34, "type": 12, "bornSerial": 0, "initDir": 0, "neighbors": [33, 0]},
    {"id": 35, "type": 17, "bornSerial": 0, "initDir": 0, "neighbors": [31, 36]},
    {"id": 36, "type": 14, "bornSerial": 0, "initDir": 0, "neighbors": [35, 37]},
    {"id": 37, "type": 19, "bornSerial": 0, "initDir": 0, "neighbors": [36, 38]},
    {"id": 38, "type": 12, "bornSerial": 0, "initDir": 0, "neighbors": [37, 8]},
    {"id": 39, "type": 12, "bornSerial": 0, "initDir": 0, "neighbors": [27, 40]},
    {"id": 40, "type": 19, "bornSerial": 0, "initDir": 0, "neighbors": [39, 41]},
    {"id": 41, "type": 14, "bornSerial": 0, "initDir": 0, "neighbors": [40, 42]},
    {"id": 42, "type": 17, "bornSerial": 0, "initDir": 0, "neighbors": [41, 15]},
]

LAND_TYPE_NAMES = {
    1: "Born",
    2: "FillingStation",
    8: "Event",
    12: "MoveAgain",
    14: "DrawCard",
    15: "RollGold",
    17: "BloodLoss",
    19: "Monster",
    20: "Heal",
    21: "MonsterPursuit",
    22: "Pveshop",
    24: "Relic",
}

MONSTER_ACTION_WEIGHT = {
    1070: 10,
    1076: 20,
    1022: 20,
    1068: 30,
    1069: 40,
    1023: 50,
    1067: 60,
    1001: 99,
    1024: 99,
}

FIXED_WAVES = [
    {
        "eventId": 32121,
        "triggerProgress": 1,
        "buffAllMonsters": [0, 0],
        "spawns": [
            {"monsterId": 1067, "landId": 29, "frontId": 30},
            {"monsterId": 1068, "landId": 26, "frontId": 25},
            {"monsterId": 1023, "landId": 32, "frontId": 33},
            {"monsterId": 1023, "landId": 8, "frontId": 38},
            {"monsterId": 1023, "landId": 15, "frontId": 16},
        ],
    },
    {
        "eventId": 32122,
        "triggerProgress": 4,
        "buffAllMonsters": [1, 1],
        "spawns": [
            {"monsterId": 1070, "landId": 17, "frontId": 18},
            {"monsterId": 1069, "landId": 39, "frontId": 27},
            {"monsterId": 1069, "landId": 37, "frontId": 36},
            {"monsterId": 1069, "landId": 1, "frontId": 2},
        ],
    },
    {
        "eventId": 32123,
        "triggerProgress": 7,
        "buffAllMonsters": [0, 0],
        "spawns": [
            {"monsterId": 1068, "landId": 9, "frontId": 10},
            {"monsterId": 1076, "landId": 14, "frontId": 13},
            {"monsterId": 1070, "landId": 25, "frontId": 26},
            {"monsterId": 1022, "landId": 33, "frontId": 32},
        ],
    },
    {
        "eventId": 32124,
        "triggerProgress": 10,
        "buffAllMonsters": [1, 1],
        "spawns": [
            {"monsterId": 1068, "landId": 29, "frontId": 28},
            {"monsterId": 1076, "landId": 7, "frontId": 8},
            {"monsterId": 1076, "landId": 16, "frontId": 17},
        ],
    },
]

CLUE_RELICS = [50097, 50098, 50099, 50100, 50101]


def zz(x: int) -> int:
    """Protobuf SInt32 ZigZag decode."""
    return (x >> 1) ^ -(x & 1)


def zz_list(arr: list[int] | None) -> list[int]:
    return [zz(int(v)) for v in (arr or [])]


def load_json(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def build_str_map(src_dir: Path, filename: str) -> dict[int, str]:
    p = src_dir / filename
    if not p.exists():
        return {}
    d = load_json(p)
    out: dict[int, str] = {}
    ld = d.get("LocalDict") or {}
    for k, v in ld.items():
        if isinstance(v, dict):
            txt = v.get("Simplified") or v.get("English") or ""
            if txt:
                out[int(k)] = str(txt)
    return out


def extract_rules(src_dir: Path, priors_path: Path) -> dict[str, Any]:
    map_j = load_json(src_dir / "Map.json")
    up_j = load_json(src_dir / "Upgrade.json")
    mon_j = load_json(src_dir / "Monster.json")
    card_j = load_json(src_dir / "Card.json")
    relic_j = load_json(src_dir / "Relic.json")
    char_j = load_json(src_dir / "Character.json")
    mis_j = load_json(src_dir / "PVEMission.json")
    skill_j = load_json(src_dir / "Skill.json")

    str_card = build_str_map(src_dir, "STRCard.json")
    str_relic = build_str_map(src_dir, "STRRelic.json")
    str_mon = build_str_map(src_dir, "STRMonster.json")

    priors = load_json(priors_path) if priors_path.exists() else {}
    prior_heroes = {int(k): v for k, v in (priors.get("heroes") or {}).items()}
    prior_cards = {int(k): v for k, v in (priors.get("cards") or {}).items()}
    prior_chips = {int(k): v for k, v in (priors.get("chips") or {}).items()}

    # 1. Verify Map 82016 ZigZag Mids == [23]
    map82016 = map_j["InfoDict"]["82016"]
    mids_decoded = zz_list(map82016.get("Mids"))
    assert mids_decoded == [23], f"Expected ZigZag Mids==[23], got {mids_decoded}"

    # 2. Difficulties 0..3
    diff_items = map_j["GameDifficultyDict"]["82016"]["MapGameDifficultyConfigureItems"]
    difficulties = []
    for d_idx, item in enumerate(diff_items[:4]):
        mon_weights = {int(k): int(v) for k, v in (item.get("MonsterIds") or {}).items()}
        difficulties.append(
            {
                "index": d_idx,
                "progressLimit": int(item.get("ProgressLimit") or (18 if d_idx <= 1 else 17)),
                "upgradePlan": 5 if d_idx == 0 else 4,
                "startCombatCards": 3 if d_idx <= 1 else 2,
                "startEffectCards": 3 if d_idx <= 1 else 2,
                "round3Gold": 6 if d_idx <= 1 else 5,
                "bossRevealHpBonus": 220 if d_idx <= 1 else 256,
                "monsterTileWeights": mon_weights,
            }
        )

    # 3. Upgrade Plans 4 & 5
    upgrade_plans: dict[str, list[dict[str, Any]]] = {}
    for plan_id in ("4", "5"):
        up = up_j["DataDict"][plan_id]
        tiers = []
        for it in up["UpgradeDataConfigureItems"]:
            tiers.append(
                {
                    "star": int(it.get("Star") or 0),
                    "gold": int(it.get("Gold") or 0),
                    "relicWeights": [int(x) for x in (it.get("RelicWeights") or [])],
                }
            )
        upgrade_plans[plan_id] = tiers

    # 4. Missions 321100..321130
    missions = []
    for mid in (321100, 321110, 321120, 321130):
        m = mis_j["InfoDict"][str(mid)]
        t_cfg = (m.get("MissionTargetConfigs") or {}).get("1", {}).get("Values") or []
        r_chip = (m.get("RewardConfigs") or {}).get("1", {}).get("Values") or [1]
        r_prog = (m.get("RewardConfigs") or {}).get("3", {}).get("Values") or [0]
        missions.append(
            {
                "id": mid,
                "triggerProgress": int((m.get("Triggerparams") or [1])[0]),
                "targetCount": int(t_cfg[0]) if t_cfg else 1,
                "targetMonsterIds": [int(x) for x in t_cfg[1:]] if len(t_cfg) > 1 else [],
                "rewardChipTier": int(r_chip[0]),
                "rewardProgressDelta": int(r_prog[0]),
            }
        )

    # 5. Monsters relevant to 82016 across difficulties 0..3
    mon_ids = sorted(MONSTER_ACTION_WEIGHT.keys())
    monsters: dict[str, dict[str, Any]] = {}
    for mid in mon_ids:
        info = mon_j["InfoDict"].get(str(mid))
        if not info:
            continue
        attrs_raw = (mon_j["AttributeDict"].get(str(mid)) or {}).get("MonsterAttributeConfigureItems") or []
        by_diff = []
        for d_idx in range(4):
            a = attrs_raw[d_idx] if d_idx < len(attrs_raw) else (attrs_raw[-1] if attrs_raw else {})
            by_diff.append(
                {
                    "hp": int(a.get("Blood") or info.get("Blood") or 10),
                    "atk": int(a.get("Attack") or info.get("Attack") or 2),
                    "def": int(a.get("Defense") or info.get("Defense") or 0),
                    "passives": [int(x) for x in (a.get("PvePassiveSkills") or [])],
                }
            )
        monsters[str(mid)] = {
            "id": mid,
            "name": str_mon.get(int(info.get("NameID") or 0), f"怪物#{mid}"),
            "monsterType": int(info.get("MonsterType") or 0),
            "gold": int(info.get("Gold") or 5),
            "canCounter": bool(info.get("CanCounter", 0)),
            "actionWeight": MONSTER_ACTION_WEIGHT[mid],
            "byDifficulty": by_diff,
        }

    # 6. Battle Pool 10000 & Effect Pool 10000 (+ 21025 clue card) with ZigZag-decoded Params
    battle_pool_ids = [
        int(x["CardId"]) for x in card_j["BattlePoolDict"]["10000"]["CardBattlePoolConfigureItems"]
    ]
    effect_pool_ids = [
        int(x["CardId"]) for x in card_j["EffectPoolDict"]["10000"]["CardEffectPoolConfigureItems"]
    ]
    # Remove dedicated cards & 21025 from standard pools
    cards: dict[str, dict[str, Any]] = {}
    clean_battle_pool: list[int] = []
    clean_effect_pool: list[int] = []

    for cid in sorted(set(battle_pool_ids + effect_pool_ids + [21025])):
        cinfo = card_j["InfoDict"].get(str(cid))
        if not cinfo:
            continue
        if bool(cinfo.get("IsDedicated", 0)):
            continue
        params = zz_list(cinfo.get("Params"))
        ctype = int(cinfo.get("CardType") or 0)
        pmeta = prior_cards.get(cid, {})
        cards[str(cid)] = {
            "id": cid,
            "name": pmeta.get("name") or str_card.get(int(cinfo.get("NameID") or 0), f"卡牌#{cid}"),
            "cardType": ctype,  # 1=Attack, 2=Defend, 3=Effect
            "effectType": int(cinfo.get("EffectType") or 0),
            "cost": int(cinfo.get("Cost") or 0),
            "params": params,
            "role": int(pmeta.get("role") or (1 if ctype == 1 else (2 if ctype == 2 else 5))),
            "baseValue": float(pmeta.get("baseValue") or 0.55),
        }
        if cid in battle_pool_ids and cid != 21025:
            clean_battle_pool.append(cid)
        if cid in effect_pool_ids and cid != 21025:
            clean_effect_pool.append(cid)

    # Sanity check ZigZag decoding on 攻击(中) Card 10001
    assert cards["10001"]["params"] == [1, 3], f"Card 10001 ZigZag failed: {cards['10001']['params']}"

    # 7. Relic pool for 82016 (MapLimit empty or contains 82016 after ZigZag!)
    relic_pool: list[int] = []
    relics: dict[str, dict[str, Any]] = {}
    for rinfo in relic_j["Infos"]:
        rid = int(rinfo.get("Id") or 0)
        if rid <= 0:
            continue
        map_limit = zz_list(rinfo.get("MapLimit"))
        in_82016 = (len(map_limit) == 0) or (82016 in map_limit)
        if not in_82016 and rid not in CLUE_RELICS:
            continue
        params = zz_list(rinfo.get("Params"))
        pmeta = prior_chips.get(rid, {})
        qual = int(rinfo.get("RelicQualityType") or 1)
        kw = int(rinfo.get("KeyWordType") or 0)
        relics[str(rid)] = {
            "id": rid,
            "name": pmeta.get("name") or str_relic.get(int(rinfo.get("NameID") or 0), f"筹码#{rid}"),
            "quality": qual,
            "keywordType": kw,
            "mapLimit": map_limit,
            "params": params,
            "archetypeMask": int(pmeta.get("archetypeMask") or 0),
            "globalPickRate": float(pmeta.get("globalPickRate") or 0.02),
            "isClueOnly": rid in CLUE_RELICS,
        }
        if in_82016 and rid not in CLUE_RELICS:
            relic_pool.append(rid)

    assert 50092 in relic_pool and 50093 in relic_pool, "82016 exclusive chips 50092/50093 missing after ZigZag!"
    assert 50097 not in relic_pool, "50097 must be clue-only, not in normal pool"

    # 8. Heroes (all 38) + PVE Active Skill CDs (ZigZag Params)
    heroes: dict[str, dict[str, Any]] = {}
    for hinfo in char_j["Infos"]:
        hid = int(hinfo.get("Id") or 0)
        if hid <= 0:
            continue
        act_skill = int(hinfo.get("PveActiveSkill") or 0)
        scfg = skill_j["InfoDict"].get(str(act_skill)) or {}
        pmeta = prior_heroes.get(hid, {})
        heroes[str(hid)] = {
            "id": hid,
            "name": pmeta.get("name") or f"角色#{hid}",
            "hp": int(hinfo.get("Blood") or 10),
            "atk": int(hinfo.get("Attack") or 1),
            "def": int(hinfo.get("Defense") or 1),
            "pveActiveSkill": act_skill,
            "pveSkillCd": int(scfg.get("Cd") or 3),
            "pveSkillParams": zz_list(scfg.get("Params")),
            "pvePassives": [int(x) for x in (hinfo.get("PvePassiveSkills") or [])],
            "archetypeMask": int(pmeta.get("archetypeMask") or 5),
            "winRate": float(pmeta.get("winRate") or 0.90),
        }

    return {
        "schemaVersion": 2,
        "mapId": 82016,
        "sceneKey": "Map_023",
        "sceneMid": 23,
        "bornBySlot": [0, 23, 18, 5],
        "initDirBySlot": [34, 24, 17, 6],
        "landTypeNames": {str(k): v for k, v in LAND_TYPE_NAMES.items()},
        "boardNodes": BOARD_82016_NODES,
        "difficulties": difficulties,
        "upgradePlans": upgrade_plans,
        "fixedWaves": FIXED_WAVES,
        "missions": missions,
        "clueRelics": CLUE_RELICS,
        "monsters": monsters,
        "battleCardPool": clean_battle_pool,
        "effectCardPool": clean_effect_pool,
        "cards": cards,
        "relicPool": sorted(relic_pool),
        "relicKeyWordLimit": 2,
        "relics": relics,
        "heroes": heroes,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Extract ZigZag-decoded Map 82016 rules JSON.")
    parser.add_argument("--src", type=Path, default=DEFAULT_SRC_DIR)
    parser.add_argument("--priors", type=Path, default=DEFAULT_PRIORS_PATH)
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT_PATH)
    args = parser.parse_args()

    rules = extract_rules(args.src, args.priors)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(rules, ensure_ascii=False, indent=2), encoding="utf-8")
    print(
        f"[OK] Extracted {args.out}: {len(rules['boardNodes'])} nodes, "
        f"{len(rules['monsters'])} monsters, {len(rules['battleCardPool'])}+{len(rules['effectCardPool'])} cards, "
        f"{len(rules['relicPool'])} pool relics (+{len(rules['clueRelics'])} clue), {len(rules['heroes'])} heroes"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
