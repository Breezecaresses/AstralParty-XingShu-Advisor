using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Unit;
using Core.Tutorial;
using Core.Tutorial.Tools;
using Core.Tutorial.Buff;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    // ------------------------------------------------------------------
    // Chip (筹码 / relic) layer for the local 82016 engine — B1.
    //
    // Two very different sources:
    //
    // 1) 15 common chips have an official Core.Tutorial.Buff.BuffData_<buffId> class
    //    (50002/03/05/06/07/08/10/11/18/19/20/22/28/31/40). Grant calls the public
    //    Buff.InitBuffData(playerId), so the real client module runs; no local rewrite.
    //
    // 2) 7 map-exclusive chips (50092/93/97..101) have NO client class at all: their
    //    effects are server-side in the official game. Every effect below is a local
    //    equivalent and is logged as such; it is never claimed to be an official restore.
    //
    // 43 further common chips have no client implementation whatsoever. B1 only records
    //    them in PveRelicLedger and logs "B2 pending"; they intentionally have no effect.
    //
    // The independent PveRelicLedger is authoritative: Hero death runs ClearBuff and drops
    // every buff, so the ledger is what survives and RestoreBuffsFor() re-adds the carrier
    // buffs (with OnCreate suppressed for already-applied effects) at the dead hero's next
    // turn / at round start.
    // ------------------------------------------------------------------
    public static class PveRelics
    {
        public const int UnsolvedForm = 50097;          // 未解的形态 (clue 1)
        public const int Magnifier = 50092;             // 放大镜
        public const int HannaDoll = 50093;             // 汉娜人偶
        public const int MagicBroom = 50098;            // 魔法扫帚
        public const int WhiteBird = 50099;             // 小白鸟
        public const int RitualSword = 50100;           // 仪礼剑
        public const int FlowerHeaddress = 50101;       // 花型头饰

        // B2a: 18 classless common chips (direct attributes / economy / simple triggers).
        public const int BoxingGlove = 50001;
        public const int SpeedSkates = 50004;
        public const int Sandwich = 50009;
        public const int BankCardLow = 50015;
        public const int BankCardHigh = 50016;
        public const int BankCardEndless = 50017;
        public const int Adrenaline = 50024;
        public const int Battery = 50025;
        public const int Referral = 50026;
        public const int PiggyBank = 50035;
        public const int AtmMachine = 50042;
        public const int CoinHammer = 50043;
        public const int GraceFeather = 50065;
        public const int PurpleStar = 50078;
        public const int GoldStar = 50079;
        public const int Bookmark = 50081;
        public const int Whetstone = 50082;
        public const int CycleChip = 50083;

        // B2b: 9 classless common chips (heal/starlight/card/range).
        public const int Flashlight = 50013;
        public const int FirstAid = 50021;
        public const int Vitamins = 50027;
        public const int SpellBook = 50029;
        public const int Candy = 50033;
        public const int Stew = 50034;
        public const int Dice8 = 50036;
        public const int Friendship = 50041;
        public const int Satellite = 50066;

        // B2c: 8 mark chips + 8 energy chips (no official client classes).
        public const int FanSmall = 50030;
        public const int MarkSpray = 50032;
        public const int EagleEye = 50044;
        public const int NinjaDart = 50045;
        public const int TargetBoard = 50046;
        public const int MagicQuiver = 50047;
        public const int FanBig = 50048;
        public const int CommonSight = 50052;
        public const int EnergyRecycle = 50084;
        public const int CurrentSword = 50085;
        public const int Airbag = 50086;
        public const int ShockGlove = 50087;
        public const int WarpEngine = 50088;
        public const int CurrentCore = 50089;
        public const int PerpetualMotor = 50090;
        public const int RailCannon = 50091;

        // Clue-3 transform candidates (official 82016 D3 f34 payload: always these four).
        public static readonly int[] TransformChoices = new int[] { 50098, 50099, 50100, 50101 };

        private static PropertyInfo _buffDataProp;

        // ---------------- config helpers ----------------

        public static RelicInfoConfigure Cfg(int relicId)
        {
            RelicInfoConfigure c;
            return StaticConfigure.Relic.InfoDict.TryGetValue(relicId, out c) ? c : null;
        }

        public static int Quality(int relicId)
        {
            RelicInfoConfigure c = Cfg(relicId);
            return c == null ? 0 : (int)c.RelicQualityType;
        }

        public static string Name(int relicId)
        {
            RelicInfoConfigure c = Cfg(relicId);
            return c == null ? ("?" + relicId) : (c.NameID + "(" + relicId + ")");
        }

        public static string PlayerTag(BattlePlayerData pd)
        {
            if (pd == null) return "?";
            return "hero" + pd.player.Hero.HeroId + "(" + pd.player.Id + ")";
        }

        // ---------------- ownership ----------------

        private static bool HasBuff(BattlePlayerData pd, int buffId)
        {
            try
            {
                if (pd == null || pd.player == null || pd.player.serverPlayer == null) return false;
                foreach (KeyValuePair<long, party.model.Buff> kv in pd.player.serverPlayer.Hero.Buffs)
                    if (kv.Value.BuffId == buffId) return true;
            }
            catch { }
            return false;
        }

        public static bool Owns(long playerId, int relicId)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null) return PveRelicLedger.Has(playerId, relicId);
            List<int> ids = pd.GetRelicIds();
            if (ids != null && ids.Contains(relicId)) return true;
            // Ledger is the authoritative mirror even if a record path was interrupted.
            return PveRelicLedger.Has(playerId, relicId);
        }

        // ---------------- random pool (R7 confirmed) ----------------
        //
        // 82016 D3 replay: 108 candidates = 103 common (MapLimit empty) + 5×
        // MapLimit [164032] (50092/93). 50097-50101 (MapLimit [162010] = 81005×2) NEVER
        // appear in a random offer. So the local rule is:
        //     MapLimit.Count == 0 || MapLimit.Contains(mapId*2)
        // and the clue-only chips are additionally excluded by name for safety.
        public static bool IsRandomPoolChip(RelicInfoConfigure cfg)
        {
            if (cfg == null) return false;
            if (PveRelicLedger.IsClueOnly(cfg.Id)) return false;
            if (cfg.MapLimit.Count == 0) return true;
            int mapKey = PveBoard82016.MapId * 2;
            for (int i = 0; i < cfg.MapLimit.Count; i++)
                if (cfg.MapLimit[i] == mapKey) return true;
            return false;
        }

        private static bool KeywordAllowed(long playerId, RelicInfoConfigure cfg)
        {
            HashSet<int> owned = PveRelicLedger.KeywordTypes(playerId);
            if (owned.Count < 2) return true;
            int kw = (int)cfg.KeyWordType;
            return kw == 0 || owned.Contains(kw);
        }

        // Unowned, not-excluded, keyword-legal chips of one exact quality.
        public static List<int> PoolOfQuality(long playerId, int quality, List<int> exclude)
        {
            List<int> ids = new List<int>();
            try
            {
                foreach (RelicInfoConfigure cfg in StaticConfigure.Relic.Infos)
                {
                    if (cfg == null) continue;
                    if ((int)cfg.RelicQualityType != quality) continue;
                    if (!IsRandomPoolChip(cfg)) continue;
                    if (exclude != null && exclude.Contains(cfg.Id)) continue;
                    if (Owns(playerId, cfg.Id)) continue;
                    if (!KeywordAllowed(playerId, cfg)) continue;
                    ids.Add(cfg.Id);
                }
            }
            catch (Exception e) { PveLog.W("[relic] pool EX " + e.GetType().Name + " " + e.Message); }
            return ids;
        }

        // Quick quality availability probe used by the roller's fallback.
        public static bool AnyPoolOfQuality(long playerId, int quality, List<int> exclude)
        {
            return PoolOfQuality(playerId, quality, exclude).Count > 0;
        }

        // ---------------- grant / remove / restore ----------------

        private static bool AttachPlainBuffData(party.model.Buff b, int buffId)
        {
            if (!StaticConfigure.Buff.InfoDict.ContainsKey(buffId))
            {
                PveLog.W("[relic] buff " + buffId + " not in Buff table");
                return false;
            }
            BuffData bd = new BuffData();
            bd.Initialize(buffId);
            if (bd.Config == null) return false;
            if (_buffDataProp == null)
                _buffDataProp = typeof(party.model.Buff).GetProperty("BuffData", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setter = _buffDataProp != null ? _buffDataProp.GetSetMethod(true) : null;
            if (setter == null)
            {
                PveLog.W("[relic] Buff.BuffData has no private setter");
                return false;
            }
            setter.Invoke(b, new object[] { bd });
            return true;
        }

        // Official path first: Buff.InitBuffData(playerId) reflects
        // Core.Tutorial.Buff.BuffData_<BuffId> and initializes it. Returns true when an
        // official client class exists (the 15 chips), false when the chip is classless.
        private static bool TryOfficialBuffData(party.model.Buff b, long playerId, int relicId)
        {
            try
            {
                b.InitBuffData(playerId);
                if (b.BuffData != null)
                {
                    PveLog.W("[relic] " + relicId + " uses OFFICIAL buff class BuffData_" + b.BuffId
                        + " via InitBuffData (no local rewrite)");
                    return true;
                }
            }
            catch (Exception e)
            {
                PveLog.W("[relic] InitBuffData(" + relicId + "/" + b.BuffId + ") EX " + e.GetType().Name + " " + e.Message);
            }
            return false;
        }

        private static void AttachEffects(party.model.Buff b, int relicId)
        {
            // Local equivalents only for the 7 map-exclusive chips. 50092/93/99/100 and the
            // 50097/98 move bonus are ledger-driven (they must survive buff loss), so the
            // only buff module kept is 50101's one-time card-play +1 guard.
            switch (relicId)
            {
                case FlowerHeaddress:
                    // "+1 card play per turn". OnCreate-only, exactly like official 50028.
                    // OnRemove must NOT undo it (death ClearBuff would otherwise drop +1).
                    b.BuffData.OnCreate = new RelicCardPlayModule();
                    b.BuffData.OnRemove = null;
                    break;
                case RitualSword:
                    // "+1 damage" applied inside the live PK path before DealPKPoint reads
                    // fight.battleFightData.attackerInfo.Atk (PveBattle is not involved).
                    b.BuffData.OnPKAttackStart = new RelicSwordDamageModule();
                    break;
                case CoinHammer:
                    // "攻击时，如果当前持有星币大于20，则额外增加当前持有星币30%的
                    // 攻击力，随后消耗6星币。" (live PK path, same hook as 50100)
                    b.BuffData.OnPKAttackStart = new RelicCoinHammerModule();
                    break;
                case Flashlight:
                    // "攻击怪物时，每4层星光使自身攻击力+1。" Treated as a per-attack
                    // bonus (the text does not say "本次"/"永久"; the reading is logged
                    // as unverified). The +1 starlight on hit is applied after resolution.
                    b.BuffData.OnPKAttackStart = new RelicFlashlightModule();
                    break;
                case EagleEye:
                    // 50044: apply 1 mark first, then this attack gains target marks * 2 atk.
                    b.BuffData.OnPKAttackStart = new RelicEagleEyeModule();
                    break;
                case CommonSight:
                    // 50052: attack +1 mark on the target (flat +2 atk is granted separately).
                    b.BuffData.OnPKAttackStart = new RelicMarkOnAttackModule();
                    break;
            }
        }

        public static async UniTask<bool> Grant(long playerId, int relicId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null)
                {
                    PveLog.W("[relic] grant " + relicId + " -> " + playerId + " skipped: no player data");
                    return false;
                }
                RelicInfoConfigure cfg = Cfg(relicId);
                if (cfg == null)
                {
                    PveLog.W("[relic] grant " + relicId + " -> " + playerId + " skipped: not in Relic table");
                    return false;
                }
                if (Owns(playerId, relicId))
                {
                    PveRelicLedger.Record(playerId, relicId, 0L);
                    List<int> known = pd.GetRelicIds();
                    if (known == null || !known.Contains(relicId))
                    {
                        pd.UpdateSelectedRelic(relicId, true);
                        PveLog.W("[relic] " + PlayerTag(pd) + " had ledger chip " + relicId
                            + " without the SelectRelics record; record repaired (" + why + ")");
                    }
                    PveLog.W("[relic] " + PlayerTag(pd) + " already owns chip " + relicId + " (" + why + "); not duplicated");
                    return false;
                }
                party.model.Buff b = new party.model.Buff
                {
                    UniqueId = UIDGenerator.NextUID(),
                    BuffId = cfg.BuffId,
                    PlayerId = playerId,
                    Source = new buff_source { S = buff_source.Types.source.Relic, Id = relicId }
                };
                bool official = TryOfficialBuffData(b, playerId, relicId);
                if (!official)
                {
                    if (!AttachPlainBuffData(b, cfg.BuffId))
                    {
                        PveLog.W("[relic] grant " + relicId + " skipped: no BuffData for buff " + cfg.BuffId);
                        return false;
                    }
                    AttachEffects(b, relicId);
                }
                await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.AddBuff(playerId, b);
                PveRelicLedger.Record(playerId, relicId, b.UniqueId);
                // The official SelectRelicS2C handler is what puts the id into
                // Hero.SelectRelics (BattlePlayerData.GetRelicIds / RelicWindow).
                pd.UpdateSelectedRelic(relicId, true);
                PveLog.W("[relic] " + PlayerTag(pd) + " granted chip " + relicId + " quality=" + (int)cfg.RelicQualityType
                    + " buff=" + cfg.BuffId + " path=" + (official ? "official-class" : "local-equivalent")
                    + " (" + why + ") relics=[" + string.Join(",", pd.GetRelicIds()) + "]");
                await ApplyGrantEffects(playerId, relicId, official);
                PveRelicLedger.Dump("after grant " + relicId);
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[relic] grant " + relicId + " -> " + playerId + " EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        private static async UniTask ApplyGrantEffects(long playerId, int relicId, bool official)
        {
            switch (relicId)
            {
                case Magnifier:
                    await SyncMirror(playerId, "50092 granted");
                    break;
                case HannaDoll:
                {
                    // Quality conflict, R4 §2.2 / R7 §7: Relic.json says Purple(2), wiki/Dex
                    // says Gold. The replay never shows quality, so implement the running
                    // config and log the conflict instead of pretending.
                    RelicInfoConfigure c = Cfg(relicId);
                    PveLog.W("[relic] 50093 汉娜人偶 quality=" + (c != null ? (int)c.RelicQualityType : -1)
                        + " (running Relic.json; wiki/Dex say Gold -> unresolved, R7 no selected sample)");
                    PveLog.W("[relic] 50093 effect local: transfer by owner -> +1 crime; round end -> +crime*2 gold"
                        + " (no official sample; server-side text only)");
                    break;
                }
                case UnsolvedForm:
                    PveLog.W("[relic] 50097 effect: move +1 while active (local: added to ThrowDiceS2C.MovePoint);"
                        + " clue-3 will only remove THIS effect, the ownership record stays");
                    break;
                case MagicBroom:
                    PveLog.W("[relic] 50098 effect: move +2 (local: ThrowDiceS2C.MovePoint);"
                        + " +1 per 2 OWN transfers (owner-only count, R7 high confidence)");
                    break;
                case WhiteBird:
                    PveLog.W("[relic] 50099 effect: own challenge ended -> atk +1 permanent (ledger;"
                        + " fatal challenge counts, death keeps stacks)");
                    break;
                case RitualSword:
                    PveLog.W("[relic] 50100 effect: +1 damage on own PK attacks (ledger + OnPKAttackStart"
                        + " modifies the live battle fight data; each knockdown adds +1)."
                        + " Skill/card/event damage sources are NOT covered (local approximation)");
                    break;
                case FlowerHeaddress:
                    await ApplyCardPlus(playerId, "50101 granted");
                    PveLog.W("[relic] 50101 effect: card gift at round start (local: generic 82016 pool,"
                        + " marked approximation; all min-hand friendly seats, snapshot order)");
                    break;

                // ---------------- B2a: 18 classless common chips ----------------
                case BoxingGlove:
                    await PveData.AddAttr(playerId, 1, 0, "50001 拳击手套-初级: 攻击力+1");
                    break;
                case SpeedSkates:
                    PveLog.W("[relic] 50004 速度轮滑-初级: 移动速度+1 (local: ThrowDiceS2C.MovePoint; death-proof ledger)");
                    break;
                case Sandwich:
                    await PveNurture.AddMaxHp(playerId, 3, "50009 夹心饼干-美味: 生命上限+3");
                    await SyncMaxHpChip(playerId, "50009 granted");
                    PveLog.W("[relic] 50009 effect: every 2 extra max HP -> atk +1 (base = CharacterHandle.Blood;"
                        + " includes this chip's own +3 and any nurture/star max HP)");
                    break;
                case BankCardLow:
                    await PveData.AddSalary(playerId, 4, "50015 银行卡-余额少: 获得4星光");
                    break;
                case BankCardHigh:
                    await PveData.AddSalary(playerId, 7, "50016 银行卡-余额多: 获得7星光");
                    break;
                case BankCardEndless:
                    await PveData.AddSalary(playerId, 3, "50017 银行卡-用不完: 获得3星光");
                    PveLog.W("[relic] 50017 effect: all seats' every-3-round star coin award +3 (global, any owner)");
                    break;
                case Adrenaline:
                    await EvaluateLowHpAtk(playerId, "50024 granted");
                    PveLog.W("[relic] 50024 肾上腺素-高效: HP<=50% -> atk +8 and cannot be countered (local:"
                        + " BattleS2C.FightBack suppressed + property atk)");
                    break;
                case Battery:
                    PveLog.W("[relic] 50025 额外电池: active skill cooldown -1 (local: PveSkillLocal cd -1, min 0)");
                    break;
                case Referral:
                    PveLog.W("[relic] 50026 会员推荐信: round award card +1; local card shop price -1"
                        + " (applied in PveNurtureShop; official 5249 chip shop is B3)");
                    break;
                case PiggyBank:
                    PveLog.W("[relic] 50035 小猪存钱罐: every 2 effect cards used -> +3 star coins"
                        + " (local: UseEffectCardS2C hook, owner-only)");
                    break;
                case AtmMachine:
                    PveLog.W("[relic] 50042 ATM机: on transfer, owner-side both participants get +1 starlight"
                        + " and +1 star coin (local transfer action normally unreachable: B3 transfer UI)");
                    break;
                case CoinHammer:
                    await PveData.AddSalary(playerId, 5, "50043 星币锤: 获得5星光");
                    PveLog.W("[relic] 50043 effect: on attack, if star coins >20 -> +30% of current star coins atk,"
                        + " then spend 6 star coins (local PK path, per attack)");
                    break;
                case GraceFeather:
                    PveLog.W("[relic] 50065 优雅之羽: dodge success -> atk +1, max 4 stacks (BattleS2C hook)");
                    break;
                case PurpleStar:
                    PveLog.W("[relic] 50078 紫色飞星: after passing a monster -> 1 damage +1 starlight"
                        + " (local: challenge-window Leave enabled for this chip, AskBattleC2S served locally)");
                    break;
                case GoldStar:
                    PveLog.W("[relic] 50079 金色飞星: after passing a monster -> 2 damage +1 starlight;"
                        + " boss target takes extra damage = current starlight stacks");
                    break;
                case Bookmark:
                    PveLog.W("[relic] 50081 书签: effect card damage +2 (local: UpdateHeroAttrS2C HP adjustment"
                        + " keyed by the last effect-card caster)");
                    break;
                case Whetstone:
                    await EvaluateLowHpAtk(playerId, "50082 granted");
                    PveLog.W("[relic] 50082 磨刀石: HP<=50% -> atk +4, incoming damage -1 (local: property atk"
                        + " + UpdateHeroAttrS2C HP reduction)");
                    break;
                case CycleChip:
                    await PveNurture.AddReroll(playerId, 3, "50083 循环往复: 3 extra chip rerolls");
                    ScheduleCycleOffer(playerId, "50083 granted");
                    PveLog.W("[relic] 50083 effect: 3 rerolls now; +3 rounds later one official 3-choice chip"
                        + " (not a direct grant; R7 sample Lv=2 SupLv=0, semantics unresolved)");
                    break;

                // ---------------- B2b: 9 classless common chips ----------------
                case Flashlight:
                    PveLog.W("[relic] 50013 手电筒-强光: on attacking a monster -> atk +floor(starlight/4)"
                        + " for this attack; after hitting a monster -> +1 starlight (local;"
                        + " permanent-vs-per-attack reading unverified)");
                    break;
                case FirstAid:
                    PveLog.W("[relic] 50021 医疗箱-紧急治疗: round start -> +1 cure layer (local)");
                    break;
                case Vitamins:
                {
                    BattlePlayerData vp = PveData.PD(playerId);
                    int hand = vp != null && vp.cardContainer != null ? vp.cardContainer._HandCards.Count : 0;
                    PveRelicLedger.Seat(playerId).LastHandCount = hand;
                    PveLog.W("[relic] 50027 维生素药丸: every card gained -> +1 cure layer"
                        + " (baseline hand=" + hand + "; full-hand snapshot tracking)");
                    break;
                }
                case SpellBook:
                    PveRelicLedger.Seat(playerId).SpellCards = 0;
                    PveLog.W("[relic] 50029 魔法秘典: every 3 effect cards -> copy the last effect card to hand"
                        + " (curse cards are not Effect cards and are never copied)");
                    break;
                case Candy:
                    PveLog.W("[relic] 50033 可口糖果: each hand card played -> +1 cure; if HP is full,"
                        + " +1 card play this turn (once per round; HP check at play dispatch = local approximation)");
                    break;
                case Stew:
                    PveLog.W("[relic] 50034 大碗炖肉: round start -> all friendly heroes within 5 tiles"
                        + " get +1 cure and heal 1 (local: heroes only, current wiki/history wording)");
                    break;
                case Dice8:
                    PveLog.W("[relic] 50036 “8面”骰子: final move point 8 -> +8 star coins; every 8 cumulative"
                        + " final move points -> +1 starlight (local: ThrowDiceS2C.MovePoint)");
                    break;
                case Friendship:
                    PveLog.W("[relic] 50041 友情徽章: transfer or healing a friendly hero -> both sides +2 cure"
                        + " (transfer path unreachable locally until B3; card heals attributed via caster context)");
                    break;
                case Satellite:
                {
                    PveChipState sat = PveRelicLedger.Get(playerId, Satellite);
                    if (sat == null || !sat.DistanceApplied)
                    {
                        await PveData.AddCardDistance(playerId, 3, "50066 探天卫星: all effect card range +3");
                        if (sat != null) sat.DistanceApplied = true;
                    }
                    PveLog.W("[relic] 50066 探天卫星: effect card range +3; round end with <6 hand cards ->"
                        + " 1 orbital cannon card (id 42002; runtime config may drift, guarded)");
                    break;
                }

                // ---------------- B2c mark batch: 8 classless common chips ----------------
                // Mark layers land on the official 10006 / Hero.MarkNum data
                // (PveData.AddMark -> HeroMarkNumChangeS2C). No fake log-only mark.
                case FanSmall:
                    PveLog.W("[relic] 50030 手持风扇-小: hook=UseEffectCardS2C.UseSkill -> +1 mark to every"
                        + " living monster within 6 tiles of the caster (local; distance = PveBoard.Distance)");
                    break;
                case MarkSpray:
                    PveLog.W("[relic] 50032 标记喷罐: hook=effect-card damage (UpdateHeroAttrS2C Cause=Card)"
                        + " -> +1 mark on that monster after the damage is applied (local)");
                    break;
                case EagleEye:
                    PveLog.W("[relic] 50044 鹰眼瞄具: hook=OnPKAttackStart (RelicEagleEyeModule) -> +1 mark on"
                        + " the defender first, then this attack Atk += target marks *2 (per-attack, no consume)");
                    break;
                case NinjaDart:
                    await AddPermanentCardPlay(playerId, 1, "50045 忍术飞镖: 出牌数+1");
                    PveLog.W("[relic] 50045 忍术飞镖: 攻击力 unchanged; damage effect card on a monster ->"
                        + " extra damage = that monster's mark layers (local; marks are not consumed)");
                    break;
                case TargetBoard:
                    await PveData.AddAttr(playerId, 1, 0, "50046 标靶: 攻击力+1");
                    PveLog.W("[relic] 50046 标靶: hook=round start -> nearest living monster within 4 tiles"
                        + " gets +1 mark");
                    break;
                case MagicQuiver:
                    PveRelicLedger.Seat(playerId).MarkArrowRound = 0;
                    PveLog.W("[relic] 50047 魔法箭袋: hook=effect-card damage on a marked monster -> +1 mark and"
                        + " copy the used card back to hand, once per round (local)");
                    break;
                case FanBig:
                    PveLog.W("[relic] 50048 手持风扇-大: hook=UseEffectCardS2C.UseSkill -> 1 random generic"
                        + " 82016 card + +1 mark to every living monster within 6 tiles (local)");
                    break;
                case CommonSight:
                    await PveData.AddAttr(playerId, 2, 0, "50052 普通瞄具: 攻击力+2");
                    PveLog.W("[relic] 50052 普通瞄具: hook=OnPKAttackStart (RelicMarkOnAttackModule) -> +1 mark"
                        + " on the defender (local; the flat +2 was granted above)");
                    break;

                // ---------------- B2c energy batch: 8 classless common chips ----------------
                // 充能层数 = official 10014 / Hero.EnergyNum (PveData.AddEnergy / Energy).
                // No local energy dictionary; all state below is only per-seat bookkeeping.
                case EnergyRecycle:
                    PveLog.W("[relic] 50084 能量回收: hook=ThrowDiceS2C final point -> cumulative move points,"
                        + " every 5 -> +2 energy; while energy>5 -> move +1 (local; ledger cumulative)");
                    break;
                case CurrentSword:
                    PveLog.W("[relic] 50085 电流剑: hook=final PK packet hit -> +2 energy; while energy>7 ->"
                        + " atk +2 (state-based, reversible via seat.EnergyAtk85)");
                    await SyncEnergyChips(playerId, "50085 granted");
                    break;
                case Airbag:
                    PveLog.W("[relic] 50086 安全气囊: hook=UpdateHeroAttrS2C damage before HP write -> if damage"
                        + " exceeds current HP and energy>=6, spend 6 -> this damage becomes 0; after damage +1 energy");
                    break;
                case ShockGlove:
                    PveLog.W("[relic] 50087 电击手套: hook=UseEffectCardS2C.UseSkill -> 2 damage to every living"
                        + " monster within 3 tiles; each hit -> atk +2 for 1 round; +1 energy");
                    break;
                case WarpEngine:
                    PveLog.W("[relic] 50088 跃迁引擎: hook=hero stop on LandType.MonsterPursuit/MoveAgain ->"
                        + " +3 energy and next move +2 (one-shot, consumed by the next throw)");
                    break;
                case CurrentCore:
                    PveLog.W("[relic] 50089 电流核心: hook=UseEffectCardS2C.UseSkill -> +1 card play this turn;"
                        + " if energy>=5, spend 5 -> active skill cd -1");
                    break;
                case PerpetualMotor:
                    PveLog.W("[relic] 50090 永动机: move +2 (state-based); round start energy<6 -> set to 6");
                    break;
                case RailCannon:
                    await PveData.AddAttr(playerId, 2, 0, "50091 电磁炮: 攻击力+2");
                    PveLog.W("[relic] 50091 电磁炮: hook=own challenge end -> if energy>=4, spend 4 -> damage"
                        + " every monster on the target tile for 50% of current atk (local)");
                    break;
                default:
                    if (PveRelicLedger.IsB2Pending(relicId))
                        PveLog.W("[relic] B2-PENDING common chip " + relicId + " " + Name(relicId)
                            + ": no client class and no local effect in B1 (record kept, nothing claimed)");
                    else if (!official && PveRelicLedger.IsMapExclusive(relicId))
                        PveLog.W("[relic] " + relicId + " has no local effect module");
                    break;
            }
        }

        // Remove buffs only; the official SelectRelics record and the ledger entry stay.
        // Official 82016 D3 f35: 5009701 disappears while 50097 stays in SelectRelics.
        public static async UniTask<bool> RemoveBuffKeepRecord(long playerId, int relicId, string why)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null) return false;
            RelicInfoConfigure cfg = Cfg(relicId);
            if (cfg == null) return false;
            int removed = await RemoveBuffsByCfg(pd, playerId, cfg.BuffId, why);
            PveRelicLedger.Record(playerId, relicId, 0L);
            PveChipState st = PveRelicLedger.Get(playerId, relicId);
            if (st != null) st.MoveEffect = false;
            PveLog.W("[relic] " + PlayerTag(pd) + " removed buff " + cfg.BuffId + " x" + removed
                + " but KEPT chip record " + relicId + " (" + why + ") relics=["
                + string.Join(",", pd.GetRelicIds()) + "]");
            return removed > 0;
        }

        public static async UniTask<bool> Remove(long playerId, int relicId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null) return false;
                RelicInfoConfigure cfg = Cfg(relicId);
                if (cfg != null)
                    await RemoveBuffsByCfg(pd, playerId, cfg.BuffId, why);
                // Full removal also drops the id from Hero.SelectRelics.
                pd.UpdateSelectedRelic(relicId, false);
                PveRelicLedger.Unrecord(playerId, relicId);
                PveLog.W("[relic] " + PlayerTag(pd) + " removed chip " + relicId + " (" + why + ") relics=["
                    + string.Join(",", pd.GetRelicIds()) + "]");
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[relic] remove " + relicId + " -> " + playerId + " EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        private static MethodInfo _removeBuff;

        private static async UniTask<int> RemoveBuffsByCfg(BattlePlayerData pd, long playerId, int buffId, string why)
        {
            int removed = 0;
            try
            {
                TutorialBoardBuffManager bm = TutorialGame.GetSystem<TutorialBoardManager>().buffManager;
                if (_removeBuff == null)
                    _removeBuff = typeof(TutorialBoardBuffManager).GetMethod("RemoveBuff", BindingFlags.NonPublic | BindingFlags.Instance);
                List<party.model.Buff> drop = new List<party.model.Buff>();
                foreach (KeyValuePair<long, party.model.Buff> kv in pd.player.serverPlayer.Hero.Buffs)
                    if (kv.Value.BuffId == buffId) drop.Add(kv.Value);
                for (int i = 0; i < drop.Count; i++)
                {
                    if (_removeBuff != null)
                    {
                        object r = _removeBuff.Invoke(bm, new object[] { playerId, drop[i] });
                        if (r is UniTask) await (UniTask)r;
                    }
                    else
                    {
                        pd.player.serverPlayer.Hero.Buffs.Remove(drop[i].UniqueId);
                    }
                    removed++;
                }
                PveLog.W("[relic] removed buff " + buffId + " x" + removed + " from " + playerId + " (" + why + ")");
            }
            catch (Exception be)
            {
                PveLog.W("[relic] remove buff " + buffId + " EX " + be.GetType().Name + " " + be.Message);
            }
            return removed;
        }

        // Re-add the carrier buffs of every owned chip after ClearBuff (hero death) or at a
        // turn start. Effects that were already applied to Property/battle state are NOT
        // re-applied: official BuffData_ classes only have OnCreate (no OnRemove), so the
        // attribute stays in Property when the buff disappears; re-running OnCreate would
        // double it. Suppressing OnCreate is therefore the correct restore semantics.
        public static async UniTask RestoreBuffsFor(long playerId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.Property == null) return;
                List<int> ids = PveRelicLedger.Ids(playerId);
                if (ids.Count == 0) return;
                for (int i = 0; i < ids.Count; i++)
                {
                    int relicId = ids[i];
                    RelicInfoConfigure cfg = Cfg(relicId);
                    if (cfg == null) continue;
                    if (HasBuff(pd, cfg.BuffId)) continue;
                    // Official f35: after the clue-3 transform the 5009701 buff is removed and
                    // never comes back; the ownership record alone stays. Never re-add it.
                    if (relicId == UnsolvedForm)
                    {
                        PveChipState f = PveRelicLedger.Get(playerId, relicId);
                        if (f != null && !f.MoveEffect)
                        {
                            PveLog.W("[relic] 50097 carrier buff stays removed (record kept; clue-3 transform)");
                            continue;
                        }
                    }
                    party.model.Buff b = new party.model.Buff
                    {
                        UniqueId = UIDGenerator.NextUID(),
                        BuffId = cfg.BuffId,
                        PlayerId = playerId,
                        Source = new buff_source { S = buff_source.Types.source.Relic, Id = relicId }
                    };
                    bool official = TryOfficialBuffData(b, playerId, relicId);
                    if (!official)
                    {
                        if (!AttachPlainBuffData(b, cfg.BuffId)) continue;
                        AttachEffects(b, relicId);
                    }
                    // Never re-run a one-time grant effect on restore.
                    if (b.BuffData != null) b.BuffData.OnCreate = null;
                    await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.AddBuff(playerId, b);
                    PveRelicLedger.Record(playerId, relicId, b.UniqueId);
                    PveLog.W("[relic] RESTORED carrier buff " + cfg.BuffId + " chip " + relicId + " -> "
                        + PlayerTag(pd) + " after buff loss (" + why + ")");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[relic] restore EX " + e.GetType().Name + " " + e.Message);
            }
        }

        public static async UniTask RestoreBuffsAll(string why)
        {
            foreach (BattlePlayerData pd in PveBoard.AllHeroes())
                await RestoreBuffsFor(pd.player.Id, why);
        }

        // ---------------- local map-exclusive chip effects (ledger-driven) ----------------

        // 50092 放大镜: attack+defense = min(crime stacks, 4). R7 f29: crime2 -> +2/+2,
        // f34: crime5 -> +4/+4 (cap 4); the value persists through death.
        public static async UniTask SyncMirror(long playerId, string why)
        {
            try
            {
                PveChipState st = PveRelicLedger.Get(playerId, Magnifier);
                if (st == null) return;
                int target = Mathf.Clamp(PveData.Clue(playerId), 0, 4);
                int delta = target - st.MirrorApplied;
                if (delta == 0) return;
                await PveData.AddAttr(playerId, delta, delta, "50092 放大镜 mirror crime=" + target + " (" + why + ")");
                st.MirrorApplied = target;
                PveLog.W("[relic] 50092 " + playerId + " mirror atk/def -> " + target + "/" + target
                    + " (crime " + PveData.Clue(playerId) + ", cap 4; local equivalent of official AdditionAttribute)");
                await PushBuffProgress(playerId, 5009201, target, "50092 crime mirror");
            }
            catch (Exception e) { PveLog.W("[relic] 50092 sync EX " + e.GetType().Name + " " + e.Message); }
        }

        public static int MoveBonusFor(long playerId)
        {
            int add = 0;
            PveChipState broom = PveRelicLedger.Get(playerId, MagicBroom);
            if (broom != null)
                add += 2 + PveRelicLedger.Seat(playerId).TransferCount / 2;
            if (PveRelicLedger.Has(playerId, SpeedSkates)) add += 1;
            PveChipState form = PveRelicLedger.Get(playerId, UnsolvedForm);
            if (form != null && form.MoveEffect) add += 1;
            // 50090 永动机: permanent move +2 (state-based, survives death via the ledger).
            if (PveRelicLedger.Has(playerId, PerpetualMotor)) add += 2;
            // 50084 能量回收: while energy layers > 5, move +1 (state-based).
            if (PveRelicLedger.Has(playerId, EnergyRecycle) && PveData.Energy(playerId) > 5) add += 1;
            // 50088 跃迁引擎: "next move +2" one-shot bonus queued by the stay trigger.
            add += PveRelicLedger.Seat(playerId).NextMoveBonus;
            return add;
        }

        // Drop the one-shot 50088 bonus once the throw consumed it.
        public static void ConsumeNextMoveBonus(long playerId, string why)
        {
            try
            {
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                // 30512/30513 icons also represent "next move +2"; every throw consumes
                // any queued next-move bonus, so remove their icons here as well.
                PveBuff.Remove(playerId, 3051203, "next move consumed (" + why + ")").Forget();
                PveBuff.Remove(playerId, 3051302, "next move consumed (" + why + ")").Forget();
                PveBuff.Remove(playerId, 3080102, "next move consumed (" + why + ")").Forget();
                if (seat.NextMoveBonus == 0) return;
                PveLog.W("[relic] 50088 跃迁引擎: next move +" + seat.NextMoveBonus + " consumed by throw ("
                    + why + ")");
                seat.NextMoveBonus = 0;
            }
            catch (Exception e) { PveLog.W("[relic] 50088 consume EX " + e.GetType().Name + " " + e.Message); }
        }

        public static int SwordDamageBonus(long playerId)
        {
            if (!PveRelicLedger.Has(playerId, RitualSword)) return 0;
            return 1 + PveRelicLedger.Seat(playerId).SwordDeathStacks;
        }

        // 50099 / 50091: own challenge ended (including a challenge after which the hero is
        // at HP 0 — R7 f39). Called from the BattleS2C wrapper on the final (IsEnd) packet
        // of the challenge the hero itself initiated. The defender id is passed for 50091's
        // "target tile" splash.
        public static async UniTask OnOwnChallengeEnd(long playerId, long targetPid)
        {
            try
            {
                if (PveRelicLedger.Has(playerId, WhiteBird))
                {
                    PveSeatChips seat = PveRelicLedger.Seat(playerId);
                    seat.BirdStacks++;
                    await PveData.AddAttr(playerId, 1, 0, "50099 小白鸟: own challenge #" + seat.BirdStacks
                        + " ended -> atk +1");
                    await PushBuffProgress(playerId, 5009901, seat.BirdStacks, "50099 stack");
                }
                if (PveRelicLedger.Has(playerId, RailCannon))
                    await ApplyRailCannonAfterChallenge(playerId, targetPid);
            }
            catch (Exception e) { PveLog.W("[relic] 50099/50091 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50091 电磁炮: after an own challenge, if charge >=4, consume 4 and deal
        // floor(current ATK * 50%) to every living monster on the target's tile. Charge is
        // consumed first, then 50085's state-based atk is re-synced, so "current atk" is
        // read after the cost. The target's last MonsterLand is kept in PveWorld.MonsterLand
        // for the case where the challenged monster is already dead.
        private static async UniTask ApplyRailCannonAfterChallenge(long playerId, long targetPid)
        {
            try
            {
                if (targetPid == 0L) return;
                BattlePlayerData def = PveData.PD(targetPid);
                if (def != null && def.characterType == CharacterType.Hero)
                {
                    PveLog.W("[relic] 50091 电磁炮: defender " + targetPid + " is not a monster -> no splash");
                    return;
                }
                int land = -1;
                if (def != null && def.CharacterInst != null && def.CharacterInst.standLand != null)
                    land = def.CharacterInst.standLand.Id;
                if (land < 0)
                {
                    int stored;
                    if (PveWorld.MonsterLand.TryGetValue(targetPid, out stored)) land = stored;
                }
                if (land < 0)
                {
                    PveLog.W("[relic] 50091 电磁炮: no target land for " + targetPid + " -> no splash");
                    return;
                }
                int energy = PveData.Energy(playerId);
                if (energy < 4)
                {
                    PveLog.W("[relic] 50091 电磁炮: " + playerId + " charge=" + energy + " <4 -> no splash");
                    return;
                }
                await PveData.AddEnergy(playerId, -4, "50091 电磁炮: own challenge target " + targetPid
                    + " land " + land + " -> consume 4 energy");
                await SyncEnergyChips(playerId, "50091 after consuming 4");
                BattlePlayerData self = PveData.PD(playerId);
                int atk = self != null && self.Property != null ? self.Property.ATK.Value : 0;
                int dmg = atk / 2;
                int hits = 0;
                List<BattlePlayerData> monsters = PveBoard.Monsters();
                for (int i = 0; i < monsters.Count; i++)
                {
                    BattlePlayerData m = monsters[i];
                    if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                    if (m.CharacterInst.standLand.Id != land) continue;
                    await PveData.Damage(m.player.Id, dmg, "50091 电磁炮: target tile " + land
                        + " splash = floor(atk " + atk + " / 2) = " + dmg);
                    hits++;
                }
                PveLog.W("[relic] 50091 电磁炮: " + playerId + " challenge of " + targetPid + " at land " + land
                    + " -> consume 4, atk=" + atk + ", 50%=" + dmg + " to " + hits + " monster(s)"
                    + " (charge " + energy + " -> " + (energy - 4) + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50091 splash EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50100: knocked down -> permanent extra damage +1 (does not need the buff alive).
        public static void OnHeroDown(long playerId)
        {
            try
            {
                if (!PveRelicLedger.Has(playerId, RitualSword)) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                seat.SwordDeathStacks++;
                PveLog.W("[relic] 50100 仪礼剑: hero " + playerId + " knocked down -> damage bonus +1"
                    + " (now +" + (1 + seat.SwordDeathStacks) + ", permanent, death does not clear it)");
            }
            catch (Exception e) { PveLog.W("[relic] 50100 down EX " + e.GetType().Name + " " + e.Message); }
        }

        // B3: a real, reachable local transfer between two local seats. Moves the gold
        // (clamped to what the sender actually holds) and then fires the transfer chip
        // hooks (50041/50042/50093/50098) through OnTransfer. This is the verifiable local
        // path behind the official ATM UI that B3 re-enables (PVEShopBuyC2S.AssistPlayer).
        public static async UniTask<bool> LocalTransfer(long senderPid, long targetPid, int gold, string why)
        {
            try
            {
                if (gold <= 0 || senderPid == 0 || targetPid == 0 || senderPid == targetPid)
                {
                    PveLog.W("[relic] local transfer skipped (gold=" + gold + " " + senderPid + "->" + targetPid
                        + "); nothing to move");
                    return false;
                }
                BattlePlayerData s = PveData.PD(senderPid);
                BattlePlayerData t = PveData.PD(targetPid);
                if (s == null || s.Property == null || t == null || t.Property == null)
                {
                    PveLog.W("[relic] local transfer skipped: sender/target BattlePlayerData missing");
                    return false;
                }
                int avail = s.Property.gold.Value;
                int amt = Mathf.Min(gold, avail);
                if (amt <= 0)
                {
                    PveLog.W("[relic] local transfer skipped: " + senderPid + " has " + avail
                        + " gold, cannot send " + gold);
                    return false;
                }
                await PveData.AddGold(senderPid, -amt, why + " -> transfer out");
                await PveData.AddGold(targetPid, +amt, why + " -> transfer in");
                PveLog.W("[relic] local transfer moved " + amt + " gold " + senderPid + " -> " + targetPid
                    + " (" + why + "); sender gold now " + (s.Property.gold.Value)
                    + ", target gold now " + (t.Property.gold.Value));
                await OnTransfer(senderPid, targetPid, amt, why);
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[relic] local transfer EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        // Transfer hook: PVEShopBuyC2S.AssistPlayer/AssistGold (ATM). Owner-only counts,
        // R7 high confidence (a teammate's 29 gold did not advance the owner's counter).
        public static async UniTask OnTransfer(long senderPid, long targetPid, int gold, string why)
        {
            try
            {
                if (gold <= 0 || senderPid == 0 || senderPid == targetPid) return;
                PveSeatChips seat = PveRelicLedger.Seat(senderPid);
                seat.TransferGold += gold;
                PveLog.W("[relic] transfer " + senderPid + " -> " + targetPid + " gold=" + gold
                    + " (" + why + "); chip hooks (50041/50042/50093/50098) fire below");
                await OnTransferChips(senderPid, targetPid, gold, why);
                if (PveRelicLedger.Has(senderPid, MagicBroom))
                {
                    seat.TransferCount++;
                    PveLog.W("[relic] 50098 魔法扫帚: owner " + senderPid + " transfer #" + seat.TransferCount
                        + " -> move +" + (2 + seat.TransferCount / 2) + " next throw"
                        + " (every 2 transfers +1; owner-only)");
                }
                if (PveRelicLedger.Has(senderPid, HannaDoll))
                {
                    await PveData.AddClue(senderPid, 1, "50093 汉娜人偶: transfer -> +1 crime");
                    PveLog.W("[relic] 50093 汉娜人偶: owner " + senderPid + " transfer -> +1 crime"
                        + " (local effect; official server-side text only)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] transfer EX " + e.GetType().Name + " " + e.Message); }
        }

        // Apply/repair 50101's +1 card play. CardBase is captured once (the seat's value at
        // grant time); the value is only ever repaired upwards so a death/ClearBuff cannot
        // drop it (official D3 f40 shows an unstable drop — we deliberately keep it).
        public static async UniTask ApplyCardPlus(long playerId, string why)
        {
            try
            {
                PveChipState st = PveRelicLedger.Get(playerId, FlowerHeaddress);
                if (st == null || st.CardApplied) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                st.CardBase = pd.Property.CardMaxVailUseCount.Value;
                await PveData.SetUseCardMax(playerId, st.CardBase + 1, "50101 出牌数+1 (" + why + ")");
                st.CardApplied = true;
                PveLog.W("[relic] 50101 " + PlayerTag(pd) + " card max " + st.CardBase + " -> " + (st.CardBase + 1)
                    + " (base+1, official AdditionAttribute.useCardNum=1 mapping)");
            }
            catch (Exception e) { PveLog.W("[relic] 50101 apply EX " + e.GetType().Name + " " + e.Message); }
        }

        private static async UniTask EnsureCardPlus(long playerId, string why)
        {
            try
            {
                PveChipState st = PveRelicLedger.Get(playerId, FlowerHeaddress);
                if (st == null) return;
                if (!st.CardApplied) { await ApplyCardPlus(playerId, why); return; }
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                int cur = pd.Property.CardMaxVailUseCount.Value;
                int want = st.CardBase + 1;
                if (cur < want)
                {
                    await PveData.SetUseCardMax(playerId, want, "50101 recompute base+1 (" + why + ")");
                    PveLog.W("[relic] 50101 " + PlayerTag(pd) + " card max repaired " + cur + " -> " + want
                        + " (upward-only recompute; death must not remove it)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50101 ensure EX " + e.GetType().Name + " " + e.Message); }
        }

        // Round-start chip effects: 50092 mirror re-sync, 50101 card max + card gift.
        public static async UniTask OnRoundStartEffects(int round)
        {
            try
            {
                ClearCardContext();
                List<BattlePlayerData> heroes = PveBoard.AllHeroes();
                bool giftOwner = false;
                for (int i = 0; i < heroes.Count; i++)
                {
                    long pid = heroes[i].player.Id;
                    await ResetTempCardMax(pid, "round " + round + " start (50033)");
                    if (PveRelicLedger.Has(pid, Magnifier)) await SyncMirror(pid, "round " + round + " start");
                    await EvaluateLowHpAtk(pid, "round " + round + " start");
                    await SyncMaxHpChip(pid, "round " + round + " start");
                    if (PveRelicLedger.Has(pid, FirstAid))
                    {
                        await PveData.AddCure(pid, 1, "50021 医疗箱-紧急治疗: round " + round + " start");
                        PveLog.W("[relic] 50021: +1 cure at round " + round + " start for " + pid);
                    }
                    if (PveRelicLedger.Has(pid, Stew))
                        await ApplyStewAura(heroes[i], round);
                    if (PveRelicLedger.Has(pid, FlowerHeaddress))
                    {
                        await EnsureCardPlus(pid, "round " + round + " start");
                        giftOwner = true;
                    }
                    // B2c mark batch: 50046 round-start mark, 50045 card-play repair.
                    if (PveRelicLedger.Has(pid, TargetBoard))
                        await MarkNearestMonster(pid, 4, "round " + round + " start");
                    if (PveRelicLedger.Has(pid, NinjaDart))
                        await EnsurePermanentCardPlay(pid, "round " + round + " start");
                    // B2c energy batch: 50089 temporary card play, 50087 1-round temp attack,
                    // 50090 round-start energy floor, then 50085 state sync.
                    if (PveRelicLedger.Has(pid, CurrentCore))
                        await ResetBatteryCard(pid, "round " + round + " start");
                    if (PveRelicLedger.Has(pid, ShockGlove))
                        await ExpireGloveAtk(pid, round, "round " + round + " start");
                    if (PveRelicLedger.Has(pid, PerpetualMotor))
                        await EnsureMotorEnergy(pid, "round " + round + " start");
                    await SyncEnergyChips(pid, "round " + round + " start");
                }
                if (giftOwner) await GiftMinHandCards(round);
            }
            catch (Exception e) { PveLog.W("[relic] round-start EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50101 second clause: every friendly seat with the fewest hand cards gets +1 random
        // card. Local approximation: one gift wave per round, generic 82016 card pool,
        // hand counts snapshotted before any gift (order does not change the min set).
        private static async UniTask GiftMinHandCards(int round)
        {
            try
            {
                List<BattlePlayerData> heroes = PveBoard.AllHeroes();
                if (heroes.Count == 0) return;
                int min = int.MaxValue;
                List<int> counts = new List<int>();
                for (int i = 0; i < heroes.Count; i++)
                {
                    int n = heroes[i].cardContainer != null ? heroes[i].cardContainer._HandCards.Count : 0;
                    counts.Add(n);
                    if (n < min) min = n;
                }
                List<int> pool = GenericCardPool();
                if (pool.Count == 0)
                {
                    PveLog.W("[relic] 50101 card gift: local generic card pool empty -> nothing dealt (not fabricated)");
                    return;
                }
                int dealt = 0;
                for (int i = 0; i < heroes.Count; i++)
                {
                    if (counts[i] != min) continue;
                    int card = pool[UnityEngine.Random.Range(0, pool.Count)];
                    await PveData.GiveCard(heroes[i].player.Id, card, "50101 花型头饰 round " + round + " min-hand gift");
                    PveLog.W("[relic] 50101 gift round " + round + " -> " + PlayerTag(heroes[i])
                        + " hand was " + min + " (minimum), +1 card " + card
                        + " (local approximation: generic 82016 pool, all seats incl. HP0)");
                    dealt++;
                }
                PveLog.W("[relic] 50101 gift round " + round + ": minHand=" + min + " recipients=" + dealt);
            }
            catch (Exception e) { PveLog.W("[relic] 50101 gift EX " + e.GetType().Name + " " + e.Message); }
        }

        private static List<int> GenericCardPool()
        {
            List<int> ids = new List<int>();
            try
            {
                MapMapPoolConfigure pool;
                if (!StaticConfigure.Map.MapPoolDict.TryGetValue(PveBoard82016.MapId * 1000 + 4, out pool) || pool == null)
                    return ids;
                // Battle + effect pools of the official 82016 map pool (both are generic).
                if (pool.BattleCardPool.ContainsKey(0))
                {
                    CardBattlePoolConfigure bp;
                    if (StaticConfigure.Card.BattlePoolDict.TryGetValue(pool.BattleCardPool[0], out bp) && bp != null)
                        foreach (CardBattlePoolConfigureItem it in bp.CardBattlePoolConfigureItems)
                            AddCard(ids, it.CardId);
                }
                if (pool.EffectCardPool.ContainsKey(0))
                {
                    CardEffectPoolConfigure ep;
                    if (StaticConfigure.Card.EffectPoolDict.TryGetValue(pool.EffectCardPool[0], out ep) && ep != null)
                        foreach (CardEffectPoolConfigureItem it in ep.CardEffectPoolConfigureItems)
                            AddCard(ids, it.CardId);
                }
            }
            catch (Exception e) { PveLog.W("[relic] card pool EX " + e.GetType().Name + " " + e.Message); }
            return ids;
        }

        private static void AddCard(List<int> ids, int cardId)
        {
            if (cardId == 0 || cardId == 21025) return;
            CardInfoConfigure cfg;
            if (!StaticConfigure.Card.InfoDict.TryGetValue(cardId, out cfg) || cfg == null) return;
            if (cfg.IsDedicated) return;
            if (!ids.Contains(cardId)) ids.Add(cardId);
        }

        // Round-end chip effects (called from the injected round-end mission before the
        // clue-3 draft). 50093: gold = own crime stacks * 2.
        public static async UniTask OnRoundEndEffects(int round)
        {
            try
            {
                // 50066 探天卫星: round end, hand < 6 -> gain 1 orbital cannon (42002).
                foreach (BattlePlayerData sd in PveBoard.AllHeroes())
                {
                    long spid = sd.player.Id;
                    if (!PveRelicLedger.Has(spid, Satellite)) continue;
                    int hand = sd.cardContainer != null ? sd.cardContainer._HandCards.Count : 0;
                    if (hand >= 6)
                    {
                        PveLog.W("[relic] 50066 " + spid + " round " + round + " end: hand=" + hand
                            + " >=6 -> no orbital cannon");
                        continue;
                    }
                    // Relic.Params[3] = 42002 is not a Card in the 787f config; the verified
                    // orbital cannon card is 21001 (STRCard 21001 "轨道炮"). Prefer 42002 if a
                    // runtime config ever provides it, otherwise use 21001; never fabricate.
                    int cannon = PveData.CardCfg(42002) != null ? 42002
                        : (PveData.CardCfg(21001) != null ? 21001 : 0);
                    if (cannon == 0)
                    {
                        PveLog.W("[relic] 50066 " + spid + ": neither card 42002 nor 21001 exists in"
                            + " runtime Card config -> no card granted (config drift, not fabricated)");
                        continue;
                    }
                    await PveData.GiveCard(spid, cannon, "50066 探天卫星 round " + round + " end: hand<6 -> 轨道炮");
                    PveLog.W("[relic] 50066 " + spid + " round " + round + " end: hand " + hand
                        + " <6 -> +1 orbital cannon card " + cannon
                        + (cannon == 21001 ? " (fallback 21001 轨道炮; Params 42002 absent)" : " (Params 42002)"));
                }
                foreach (BattlePlayerData pd in PveBoard.AllHeroes())
                {
                    long pid = pd.player.Id;
                    if (!PveRelicLedger.Has(pid, HannaDoll)) continue;
                    int crime = PveData.Clue(pid);
                    int gold = crime * 2;
                    if (gold <= 0)
                    {
                        PveLog.W("[relic] 50093 " + PlayerTag(pd) + " round " + round + " end: crime " + crime + " -> 0 gold");
                        continue;
                    }
                    await PveData.AddGold(pid, gold, "50093 汉娜人偶 round " + round + " end: crime " + crime + "*2");
                    await PushBuffProgress(pid, 5009301, crime, "50093 crime at round end");
                    PveLog.W("[relic] 50093 " + PlayerTag(pd) + " round " + round + " end: crime " + crime
                        + " -> +" + gold + " gold (local effect; no official sample)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] round-end EX " + e.GetType().Name + " " + e.Message); }
        }

        // Best-effort buff progress (status bar shows the accumulated layer). Never fatal.
        public static async UniTask PushBuffProgress(long playerId, int buffId, int progress, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.player.serverPlayer == null) return;
                party.model.Buff target = null;
                foreach (KeyValuePair<long, party.model.Buff> kv in pd.player.serverPlayer.Hero.Buffs)
                    if (kv.Value.BuffId == buffId) { target = kv.Value; break; }
                if (target == null) return;
                target.Progress = progress;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.HeroBuff, Id = buffId },
                    PlayerId = playerId,
                    EffectDatas =
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = playerId,
                            Buff = new HeroBuffChangeS2C
                            {
                                PlayerId = playerId,
                                Buff = target,
                                Op = HeroBuffChangeS2C.Types.Oper.Update
                            }
                        }
                    }
                });
                PveLog.W("[relic] buff " + buffId + " progress=" + progress + " for " + playerId + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] buff progress EX " + e.GetType().Name + " " + e.Message); }
        }

        // ================= B2a: 18 classless common chips =================

        // ---- economy / reward helpers ----

        public static int ShopPriceShift(long playerId)
        {
            return PveRelicLedger.Has(playerId, Referral) ? -1 : 0;
        }

        public static int SkillCooldownDelta(long playerId)
        {
            return PveRelicLedger.Has(playerId, Battery) ? -1 : 0;
        }

        // 50017 is global: any owner adds +3 to every seat's every-3-round star-coin award.
        public static int RoundRewardGoldBonus()
        {
            foreach (BattlePlayerData pd in PveBoard.AllHeroes())
                if (PveRelicLedger.Has(pd.player.Id, BankCardEndless)) return 3;
            return 0;
        }

        public static bool RoundRewardCardBonus(long playerId)
        {
            return PveRelicLedger.Has(playerId, Referral);
        }

        // ---- HP-conditional attack (50024 / 50082) and 50009 ----

        private static bool LowHp(BattlePlayerData pd)
        {
            return pd != null && pd.Property != null && pd.Property.maxHP > 0
                && pd.Property.HP.Value * 2 <= pd.Property.maxHP;
        }

        public static async UniTask EvaluateLowHpAtk(long playerId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                bool low = LowHp(pd);
                if (PveRelicLedger.Has(playerId, Adrenaline))
                {
                    int target = low ? 8 : 0;
                    int delta = target - seat.LowAtk24;
                    if (delta != 0)
                    {
                        await PveData.AddAttr(playerId, delta, 0, "50024 肾上腺素 lowHP=" + low
                            + " -> atk " + target + " (" + why + ")");
                        seat.LowAtk24 = target;
                        PveLog.W("[relic] 50024 atk bonus " + (low ? "+8" : "removed") + " for " + playerId
                            + " (HP " + pd.Property.HP.Value + "/" + pd.Property.maxHP + ", " + why + ")");
                    }
                }
                if (PveRelicLedger.Has(playerId, Whetstone))
                {
                    int target = low ? 4 : 0;
                    int delta = target - seat.LowAtk82;
                    if (delta != 0)
                    {
                        await PveData.AddAttr(playerId, delta, 0, "50082 磨刀石 lowHP=" + low
                            + " -> atk " + target + " (" + why + ")");
                        seat.LowAtk82 = target;
                        PveLog.W("[relic] 50082 atk bonus " + (low ? "+4" : "removed") + " for " + playerId
                            + " (HP " + pd.Property.HP.Value + "/" + pd.Property.maxHP + ", " + why + ")");
                    }
                }
            }
            catch (Exception e) { PveLog.W("[relic] low-hp atk EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50009: attack +1 for every 2 extra max HP above the character's base blood.
        public static async UniTask SyncMaxHpChip(long playerId, string why)
        {
            try
            {
                if (!PveRelicLedger.Has(playerId, Sandwich)) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null || pd.player == null) return;
                int heroId = pd.player.Hero.HeroId;
                int baseMax = 0;
                try { baseMax = new CharacterHandle(heroId).Blood; }
                catch (Exception e) { PveLog.W("[relic] 50009 base blood EX " + e.Message); }
                if (baseMax <= 0) baseMax = pd.Property.maxHP;
                int extra = Mathf.Max(0, pd.Property.maxHP - baseMax);
                int target = extra / 2;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                int delta = target - seat.MaxHpAtk09;
                if (delta == 0) return;
                await PveData.AddAttr(playerId, delta, 0, "50009 夹心饼干 extraMaxHp=" + extra
                    + " -> atk " + target + " (" + why + ")");
                seat.MaxHpAtk09 = target;
                PveLog.W("[relic] 50009 " + playerId + " extra maxHP " + extra + " (max " + pd.Property.maxHP
                    + " - base " + baseMax + ") -> atk " + target);
            }
            catch (Exception e) { PveLog.W("[relic] 50009 sync EX " + e.GetType().Name + " " + e.Message); }
        }

        // Called from the existing playerHpChange listener (after HP/maxHP are applied).
        public static async UniTask OnHeroHpChanged(long playerId)
        {
            await EvaluateLowHpAtk(playerId, "hp changed");
            await SyncMaxHpChip(playerId, "hp changed");
        }

        // 50024: while at <=50% HP this hero cannot be countered. Evaluated on the final
        // BattleS2C before the original handler; that packet's FightBack flag is what the
        // live TutorialLogic checks to start the counter battle.
        public static bool NoCounter(long playerId)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            return PveRelicLedger.Has(playerId, Adrenaline) && LowHp(pd);
        }

        private static bool IsHeroPid(long pid)
        {
            BattlePlayerData pd = PveData.PD(pid);
            return pd != null && pd.characterType == CharacterType.Hero;
        }

        // 50065: dodge success -> atk +1, max 4. Called from the final BattleS2C packet.
        public static void OnDodgeSuccess(long playerId)
        {
            try
            {
                if (!PveRelicLedger.Has(playerId, GraceFeather)) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (seat.DodgeStacks >= 4) return;
                seat.DodgeStacks++;
                PveData.AddAttr(playerId, 1, 0, "50065 优雅之羽: dodge success #" + seat.DodgeStacks
                    + " -> atk +1 (max 4)").Forget();
                PveLog.W("[relic] 50065 dodge success -> stack " + seat.DodgeStacks + "/4 for " + playerId);
            }
            catch (Exception e) { PveLog.W("[relic] 50065 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50024 / 50065 hook on the final (IsEnd) BattleS2C packet. Must run BEFORE the
        // original callback because the caller re-reads model.Battle.FightBack locally.
        public static void OnBattleResolved(BattleS2C model)
        {
            try
            {
                if (model == null || model.Battle == null || !model.Battle.IsEnd || !PveCoop.Active) return;
                BattleRole atk = model.Battle.Attacker;
                BattleRole def = model.Battle.Defender;
                if (atk == null || def == null) return;

                // "无法被反击" = when THIS hero attacks, the defender cannot counterattack.
                // The counter flag is read by RequestBattleChoiceC2S right after this packet.
                if (NoCounter(atk.PlayerId))
                {
                    if (model.Battle.FightBack)
                    {
                        model.Battle.FightBack = false;
                        PveLog.W("[relic] 50024 肾上腺素: attacker " + atk.PlayerId
                            + " at HP<=50% -> this attack cannot be countered (FightBack=false)");
                    }
                }

                bool dodgeSuccess = def.Dodge && !(atk.Point >= def.Point && def.Point != 6);
                if (def.Dodge)
                {
                    // Same success condition as TutorialLogic.RequestBattleChoiceC2S:
                    // dodge succeeds unless the attacker's point >= defender's point
                    // (a defender point of 6 always succeeds).
                    if (dodgeSuccess)
                    {
                        PveLog.W("[relic] 50065 dodge success: attacker.Point=" + atk.Point
                            + " defender.Point=" + def.Point + " defender=" + def.PlayerId);
                        OnDodgeSuccess(def.PlayerId);
                    }
                }

                // 50013 手电筒-强光: "击中怪物后，获得1星光" (skip a successfully dodged hit).
                if (PveRelicLedger.Has(atk.PlayerId, Flashlight) && !dodgeSuccess && !IsHeroPid(def.PlayerId))
                {
                    PveData.AddSalary(atk.PlayerId, 1, "50013 手电筒-强光: hit a monster -> +1 starlight").Forget();
                    PveLog.W("[relic] 50013: attacker " + atk.PlayerId + " hit monster " + def.PlayerId
                        + " -> +1 starlight");
                }

                // 50085 电流剑: "攻击命中后，获得2层充能" (only when the hero is the attacker
                // and the hit was not dodged). The >7 attack bonus is re-evaluated after the
                // hit through SyncEnergyChips.
                if (IsHeroPid(atk.PlayerId) && PveRelicLedger.Has(atk.PlayerId, CurrentSword)
                    && !dodgeSuccess)
                {
                    OnCurrentSwordHit(atk.PlayerId, def.PlayerId).Forget();
                    PveLog.W("[relic] 50085 电流剑: attacker " + atk.PlayerId + " hit " + def.PlayerId
                        + " -> +2 energy (after-hit)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] battle chip hook EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---- B2c mark batch: 8 classless common chips (50030/32/44/45/46/47/48/52) ----
        // Every "mark" below is the official 10006 / Hero.MarkNum value
        // (PveData.AddMark -> HeroMarkNumChangeS2C). Nothing here is a log-only fake.

        public static int CurRound()
        {
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (room != null && room.Round > 0) return room.Round;
            }
            catch { }
            return 0;
        }

        private static int HeroLand(long pid)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (pd == null || pd.CharacterInst == null || pd.CharacterInst.standLand == null) return -1;
            return pd.CharacterInst.standLand.Id;
        }

        // 50045 忍术飞镖 "出牌数+1": permanent per-turn card-play +1. PermCardBase is captured
        // once (the seat's value before this chip), the bonus is only ever repaired upwards so
        // death / ClearBuff cannot drop it. Stacks additively with 50101 (also upward-only).
        public static async UniTask AddPermanentCardPlay(long playerId, int n, string why)
        {
            try
            {
                if (n <= 0) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (seat.PermCardBase < 0) seat.PermCardBase = pd.Property.CardMaxVailUseCount.Value;
                seat.PermCardApplied += n;
                int want = seat.PermCardBase + seat.PermCardApplied;
                await PveData.SetUseCardMax(playerId, want, why);
                PveLog.W("[relic] 50045 " + PlayerTag(pd) + " card max base=" + seat.PermCardBase
                    + " +" + seat.PermCardApplied + " permanent -> " + want + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50045 card play EX " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask EnsurePermanentCardPlay(long playerId, string why)
        {
            try
            {
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (seat.PermCardApplied <= 0 || seat.PermCardBase < 0) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                int cur = pd.Property.CardMaxVailUseCount.Value;
                int want = seat.PermCardBase + seat.PermCardApplied;
                if (cur < want)
                {
                    await PveData.SetUseCardMax(playerId, want, "50045 card max repair (" + why + ")");
                    PveLog.W("[relic] 50045 " + PlayerTag(pd) + " card max repaired " + cur + " -> " + want
                        + " (" + why + ")");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50045 repair EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50030 / 50048 "使用主动技能后": mark every living monster within 6 tiles of the
        // caster. 50048 also draws 1 random generic 82016 card. 50087 deals 2 damage to
        // every living monster within 3 tiles. Called from UseEffectCardS2C.UseSkill AFTER
        // the original handler (so a monster killed by the skill is not marked / re-hit).
        public static async UniTask OnActiveSkillUsed(long playerId)
        {
            try
            {
                bool small = PveRelicLedger.Has(playerId, FanSmall);
                bool big = PveRelicLedger.Has(playerId, FanBig);
                if (small || big)
                {
                    int land = HeroLand(playerId);
                    if (land < 0)
                    {
                        PveLog.W("[relic] 50030/50048: caster " + playerId + " has no standLand -> no mark");
                    }
                    else
                    {
                        int passes = (small ? 1 : 0) + (big ? 1 : 0);
                        for (int p = 0; p < passes; p++)
                        {
                            string tag = big && p == passes - 1 ? "50048 手持风扇-大" : "50030 手持风扇-小";
                            int marked = 0;
                            List<BattlePlayerData> monsters = PveBoard.Monsters();
                            for (int i = 0; i < monsters.Count; i++)
                            {
                                BattlePlayerData m = monsters[i];
                                if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                                int d = PveBoard.Distance(land, m.CharacterInst.standLand.Id);
                                if (d > 6) continue;
                                await PveData.AddMark(m.player.Id, 1, tag + ": active skill -> +1 mark (distance " + d + ")");
                                marked++;
                            }
                            PveLog.W("[relic] " + tag + ": caster " + playerId + " land=" + land
                                + " -> +1 mark on " + marked + " monster(s) within 6");
                        }
                        if (big)
                        {
                            List<int> pool = GenericCardPool();
                            if (pool.Count == 0)
                                PveLog.W("[relic] 50048: local generic card pool empty -> no card dealt (not fabricated)");
                            else
                            {
                                int card = pool[UnityEngine.Random.Range(0, pool.Count)];
                                await PveData.GiveCard(playerId, card, "50048 手持风扇-大: after an active skill -> +1 card");
                                PveLog.W("[relic] 50048: caster " + playerId + " +1 card " + card
                                    + " (local: generic 82016 pool)");
                            }
                        }
                    }
                }
                if (PveRelicLedger.Has(playerId, ShockGlove))
                    await ApplyShockGlove(playerId, "active skill");
            }
            catch (Exception e) { PveLog.W("[relic] 50030/50048/50087 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50087 电击手套: after a skill, deal 2 damage to every living monster within 3
        // tiles. Each hit gives +2 attack for 1 round and +1 charge layer. The +2 attack
        // is tracked in the ledger and removed at the next round start; the charge layer
        // is the official 10014 / Hero.EnergyNum property. "并" is read per hit (the
        // wiki history wording keeps both clauses under "每击中1个怪物"), logged as local.
        public static async UniTask ApplyShockGlove(long playerId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return;
                int land = HeroLand(playerId);
                if (land < 0) return;
                List<BattlePlayerData> monsters = PveBoard.Monsters();
                List<long> hit = new List<long>();
                for (int i = 0; i < monsters.Count; i++)
                {
                    BattlePlayerData m = monsters[i];
                    if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                    int d = PveBoard.Distance(land, m.CharacterInst.standLand.Id);
                    if (d > 3) continue;
                    hit.Add(m.player.Id);
                }
                for (int i = 0; i < hit.Count; i++)
                    await PveData.Damage(hit[i], 2, "50087 电击手套: 2 damage within 3 (" + why + ")");
                int hits = hit.Count;
                if (hits <= 0)
                {
                    PveLog.W("[relic] 50087 电击手套: " + playerId + " no living monster within 3 (" + why + ")");
                    return;
                }
                int addAtk = hits * 2;
                int round = CurRound();
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                seat.GloveAtkApplied += addAtk;
                seat.GloveExpireRound = round + 1;
                await PveData.AddAttr(playerId, addAtk, 0, "50087 电击手套: hit " + hits + " monster(s) -> atk +"
                    + addAtk + " for 1 round (" + why + ")");
                await PveData.AddEnergy(playerId, hits, "50087 电击手套: " + hits + " hit(s) -> +" + hits
                    + " energy (next-hit wording read per hit)");
                await SyncEnergyChips(playerId, "50087 after " + hits + " hit(s)");
                PveLog.W("[relic] 50087 电击手套: " + playerId + " " + hits + " hit(s) within 3 -> 2 dmg each, atk +"
                    + addAtk + " until round " + (round + 1) + ", +" + hits + " energy");
            }
            catch (Exception e) { PveLog.W("[relic] 50087 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50089 电流核心: after a skill, this turn's card-play max +1, and if charge >=5,
        // spend 5 charge to reduce the active skill's current cooldown by 1. Called from
        // PveSkillLocal after the S2C/fallback so the local fallback cannot overwrite a
        // cooldown that was reduced to 0.
        public static async UniTask OnSkillCardAndCd(long playerId, string why)
        {
            try
            {
                if (!PveRelicLedger.Has(playerId, CurrentCore)) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (!seat.BatteryCardApplied)
                {
                    seat.BatteryCardBase = pd.Property.CardMaxVailUseCount.Value;
                    await PveData.SetUseCardMax(playerId, seat.BatteryCardBase + 1,
                        "50089 电流核心: after active skill -> this turn card-play +1 (" + why + ")");
                    seat.BatteryCardApplied = true;
                    seat.BatteryCardRound = CurRound();
                    PveLog.W("[relic] 50089 电流核心: " + playerId + " card-play +1 this turn (base "
                        + seat.BatteryCardBase + ", " + why + ")");
                }
                else
                {
                    PveLog.W("[relic] 50089 电流核心: card-play +1 already active this turn for " + playerId
                        + " (" + why + ", round " + seat.BatteryCardRound + ")");
                }
                int energy = PveData.Energy(playerId);
                int cd = pd.Property.activeSkillCD.Value;
                if (energy >= 5 && cd > 0)
                {
                    await PveData.AddEnergy(playerId, -5, "50089 电流核心: active skill cd -1 (consume 5, "
                        + why + ")");
                    int skillId = pd.player.GetBattleActiveSkillId();
                    pd.CharacterInst.UpdateActiveSkillCD(new MapField<int, int> { { skillId, cd - 1 } });
                    await SyncEnergyChips(playerId, "50089 after cd -1");
                    PveLog.W("[relic] 50089 电流核心: " + playerId + " charge " + energy + " -> " + (energy - 5)
                        + ", active skill " + skillId + " cd " + cd + " -> " + (cd - 1));
                }
                else
                {
                    PveLog.W("[relic] 50089 电流核心: " + playerId + " charge=" + energy + " cd=" + cd
                        + " -> no 5-charge cooldown reduction (" + why + ")");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50089 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50088 跃迁引擎: stopping on a 怪物突击门 (MonsterPursuit) or 疾行 (MoveAgain)
        // tile gives +3 charge and queues +2 on the next throw. The +2 is consumed by
        // OnThrowFinal, exactly like the other move-addition chips.
        public static async UniTask OnHeroStopLand(long playerId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return;
                if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) return;
                UnitLand land = pd.CharacterInst.standLand;
                if (land.LandType != LandType.MonsterPursuit && land.LandType != LandType.MoveAgain) return;
                if (!PveRelicLedger.Has(playerId, WarpEngine)) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                seat.NextMoveBonus += 2;
                await PveData.AddEnergy(playerId, 3, "50088 跃迁引擎: stop on " + land.LandType
                    + " (land " + land.Id + ") -> +3 energy");
                await SyncEnergyChips(playerId, "50088 after stop on " + land.Id);
                PveLog.W("[relic] 50088 跃迁引擎: " + playerId + " stop on " + land.LandType + " land " + land.Id
                    + " -> +3 energy, next move +2 (queued)");
            }
            catch (Exception e) { PveLog.W("[relic] 50088 stop EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50046 标靶 "回合开始时，对4格内最近的怪物施加1层标记".
        public static async UniTask MarkNearestMonster(long playerId, int range, string why)
        {
            try
            {
                int land = HeroLand(playerId);
                if (land < 0)
                {
                    PveLog.W("[relic] 50046: " + playerId + " has no standLand at " + why + " -> no mark");
                    return;
                }
                BattlePlayerData best = null;
                int bestD = int.MaxValue;
                List<BattlePlayerData> monsters = PveBoard.Monsters();
                for (int i = 0; i < monsters.Count; i++)
                {
                    BattlePlayerData m = monsters[i];
                    if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                    int d = PveBoard.Distance(land, m.CharacterInst.standLand.Id);
                    if (d > range || d >= bestD) continue;
                    best = m;
                    bestD = d;
                }
                if (best == null)
                {
                    PveLog.W("[relic] 50046: no living monster within " + range + " of " + land
                        + " (" + why + ") -> no mark");
                    return;
                }
                await PveData.AddMark(best.player.Id, 1, "50046 标靶 " + why + ": nearest monster within " + range);
                PveLog.W("[relic] 50046 " + why + ": hero land=" + land + " nearest monster="
                    + best.player.Id + " distance=" + bestD + " -> +1 mark");
            }
            catch (Exception e) { PveLog.W("[relic] 50046 EX " + e.GetType().Name + " " + e.Message); }
        }

        // Effect-card damage triggers captured BEFORE the original HP handler runs:
        //   50032 -> +1 mark on the monster that took effect-card damage
        //   50047 -> once per round: +1 mark + copy the used card back to hand, only when the
        //            monster already had marks when the card was used.
        // Applied AFTER the original handler (same pattern as 50041 heal triggers).
        // 50086 安全气囊: read the final HP change after AdjustAttrS2C (so 50081/50082/50045
        // and 50082's -1 are included) but BEFORE the original HP handler writes HP. A
        // lethal hit with >=6 charge is nullified and 6 charge is spent after the original
        // handler; any hit actually taken gives +1 charge. The official text says "超过"
        // (strictly greater than current HP); that boundary is kept literal and is logged.
        public class EnergyHpTrigger
        {
            public long Player;
            public int EnergyDelta;
            public string Why;
        }

        public static List<EnergyHpTrigger> CaptureEnergyHpTriggers(UpdateHeroAttrS2C msg)
        {
            List<EnergyHpTrigger> list = new List<EnergyHpTrigger>();
            try
            {
                if (msg == null || msg.EffectDatas == null) return list;
                for (int i = 0; i < msg.EffectDatas.Count; i++)
                {
                    HeroAttrEffect eff = msg.EffectDatas[i];
                    if (eff == null || eff.Hp == null) continue;
                    HeroHpChangeS2C hp = eff.Hp;
                    long pid = hp.PlayerId;
                    if (pid == 0L || hp.ChangeHp >= 0) continue;
                    if (!PveRelicLedger.Has(pid, Airbag)) continue;
                    BattlePlayerData pd = PveData.PD(pid);
                    if (pd == null || pd.Property == null || pd.characterType != CharacterType.Hero) continue;
                    int before = hp.OriHp > 0 ? hp.OriHp : pd.Property.HP.Value;
                    if (before <= 0) continue;
                    int damage = -hp.ChangeHp;
                    if (damage <= 0) continue;
                    EnergyHpTrigger t = new EnergyHpTrigger { Player = pid };
                    if (damage > before && PveData.Energy(pid) >= 6)
                    {
                        hp.RealHp = 0;
                        hp.ChangeHp = 0;
                        hp.CurrHp = before;
                        hp.RealChangeHp = 0;
                        t.EnergyDelta = -6;
                        t.Why = "50086 安全气囊: lethal " + damage + " > HP " + before
                            + " -> nullified, consume 6 energy (strict '超过' boundary)";
                        PveLog.W("[relic] 50086 安全气囊: " + pid + " " + t.Why);
                    }
                    else
                    {
                        t.EnergyDelta = 1;
                        t.Why = "50086 安全气囊: took damage -> +1 energy (damage " + damage + ", HP " + before + ")";
                        PveLog.W("[relic] 50086 安全气囊: " + pid + " " + t.Why);
                    }
                    list.Add(t);
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50086 capture EX " + e.GetType().Name + " " + e.Message); }
            return list;
        }

        public static async UniTask ApplyEnergyHpTriggers(List<EnergyHpTrigger> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                EnergyHpTrigger t = list[i];
                if (t == null || t.EnergyDelta == 0) continue;
                await PveData.AddEnergy(t.Player, t.EnergyDelta, t.Why);
                // 50085's "charge >7 -> atk +2" is state-based; re-sync after every change.
                await SyncEnergyChips(t.Player, "50086 after damage/consume");
            }
        }

        public class MarkTrigger
        {
            public long Caster;
            public long Target;
            public int Card;
            public bool Spray;
            public bool Quiver;
        }

        public static List<MarkTrigger> CaptureMarkTriggers(UpdateHeroAttrS2C msg)
        {
            List<MarkTrigger> list = new List<MarkTrigger>();
            try
            {
                if (msg == null || msg.EffectDatas == null) return list;
                if (_lastEffectCardCaster == 0L || _lastEffectCardId == 0) return list;
                if (msg.Cause == null || msg.Cause.S != CauseOrigin.Types.source.Card
                    || msg.Cause.Id != _lastEffectCardId) return list;
                long caster = _lastEffectCardCaster;
                bool spray = PveRelicLedger.Has(caster, MarkSpray);
                bool quiver = PveRelicLedger.Has(caster, MagicQuiver);
                if (!spray && !quiver) return list;
                for (int i = 0; i < msg.EffectDatas.Count; i++)
                {
                    HeroAttrEffect eff = msg.EffectDatas[i];
                    if (eff == null || eff.Hp == null) continue;
                    if (eff.Hp.ChangeHp >= 0) continue;
                    long target = eff.Hp.PlayerId;
                    if (target == 0L) continue;
                    BattlePlayerData tpd = PveData.PD(target);
                    if (tpd == null || tpd.characterType != CharacterType.Monster) continue;
                    bool q = quiver && PveData.Mark(target) > 0;
                    if (!spray && !q) continue;
                    MarkTrigger t = null;
                    for (int k = 0; k < list.Count; k++)
                        if (list[k].Caster == caster && list[k].Target == target) { t = list[k]; break; }
                    if (t == null)
                    {
                        t = new MarkTrigger { Caster = caster, Target = target, Card = _lastEffectCardId };
                        list.Add(t);
                    }
                    if (spray) t.Spray = true;
                    if (q) t.Quiver = true;
                }
            }
            catch (Exception e) { PveLog.W("[relic] mark capture EX " + e.GetType().Name + " " + e.Message); }
            return list;
        }

        public static async UniTask ApplyMarkTriggers(List<MarkTrigger> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                MarkTrigger t = list[i];
                try
                {
                    if (t.Spray)
                    {
                        await PveData.AddMark(t.Target, 1,
                            "50032 标记喷罐: effect card " + t.Card + " damaged monster -> +1 mark");
                        PveLog.W("[relic] 50032: caster " + t.Caster + " effect card " + t.Card
                            + " damaged monster " + t.Target + " -> +1 mark");
                    }
                    if (t.Quiver)
                    {
                        PveSeatChips seat = PveRelicLedger.Seat(t.Caster);
                        int round = CurRound();
                        if (round > 0 && seat.MarkArrowRound == round)
                        {
                            PveLog.W("[relic] 50047: once-per-round copy already used in round " + round
                                + " for " + t.Caster + " -> no second trigger");
                            continue;
                        }
                        await PveData.AddMark(t.Target, 1,
                            "50047 魔法箭袋: effect card on a marked monster -> +1 mark");
                        if (PveData.CardCfg(t.Card) != null)
                        {
                            await PveData.GiveCard(t.Caster, t.Card,
                                "50047 魔法箭袋: copy of effect card " + t.Card + " returned to hand");
                            PveLog.W("[relic] 50047: caster " + t.Caster + " card " + t.Card
                                + " on marked monster " + t.Target + " -> +1 mark + copy to hand (round "
                                + round + ")");
                        }
                        else
                            PveLog.W("[relic] 50047: card " + t.Card + " has no config -> mark only, no copy");
                        seat.MarkArrowRound = round;
                    }
                }
                catch (Exception e) { PveLog.W("[relic] mark apply EX " + e.GetType().Name + " " + e.Message); }
            }
        }

        // ---- 50035 / 50081: effect card hooks ----

        private static long _lastEffectCardCaster;
        private static int _lastEffectCardId;

        public static void ClearCardContext()
        {
            _lastEffectCardCaster = 0L;
            _lastEffectCardId = 0;
        }

        public static void OnEffectCardUsed(long playerId, int cardId)
        {
            try
            {
                if (cardId == 0)
                {
                    ClearCardContext();
                    return;
                }
                CardInfoConfigure cfg = PveData.CardCfg(cardId);
                if (cfg == null || cfg.CardType != CardType.Effect)
                {
                    ClearCardContext();
                    return;
                }
                _lastEffectCardCaster = playerId;
                _lastEffectCardId = cardId;
                if (PveRelicLedger.Has(playerId, SpellBook))
                {
                    PveSeatChips sb = PveRelicLedger.Seat(playerId);
                    sb.SpellCards++;
                    sb.LastSpellCard = cardId;
                    PveLog.W("[relic] 50029 魔法秘典: " + playerId + " effect card " + cardId
                        + " -> " + sb.SpellCards + "/3");
                    if (sb.SpellCards % 3 == 0)
                    {
                        int copy = sb.LastSpellCard;
                        if (copy != 0 && PveData.CardCfg(copy) != null)
                        {
                            PveData.GiveCard(playerId, copy, "50029 魔法秘典: 3rd effect card -> copy last card "
                                + copy).Forget();
                            PveLog.W("[relic] 50029: copied last effect card " + copy + " " + Name(copy)
                                + " back to hand");
                        }
                        else PveLog.W("[relic] 50029: last card " + copy + " has no config -> no copy");
                    }
                }
                if (!PveRelicLedger.Has(playerId, PiggyBank)) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                seat.EffectCards++;
                PveLog.W("[relic] 50035 小猪存钱罐: " + playerId + " effect card " + cardId
                    + " -> " + seat.EffectCards + " used (" + (seat.EffectCards / 2) + " pairs)");
                if (seat.EffectCards % 2 == 0)
                {
                    PveData.AddGold(playerId, 3, "50035 小猪存钱罐: every 2 effect cards -> +3 star coins").Forget();
                    PveLog.W("[relic] 50035: pair reached -> +3 star coins for " + playerId);
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50035 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50081 (+2 effect-card damage) and 50082 (-1 incoming damage while <=50% HP).
        // Mutates the HeroHpChangeS2C before the original BattleLogic handler applies it.
        public static void AdjustAttrS2C(UpdateHeroAttrS2C msg)
        {
            try
            {
                if (msg == null || msg.EffectDatas == null) return;
                for (int i = 0; i < msg.EffectDatas.Count; i++)
                {
                    HeroAttrEffect eff = msg.EffectDatas[i];
                    if (eff == null || eff.Hp == null) continue;
                    HeroHpChangeS2C hp = eff.Hp;
                    if (hp.ChangeHp >= 0) continue;
                    int origChange = hp.ChangeHp;
                    bool extra = false, reduce = false, dartExtra = false, blessExtra = false, markExtra = false;
                    bool cardCause = _lastEffectCardCaster != 0 && _lastEffectCardId != 0
                        && msg.Cause != null && msg.Cause.S == CauseOrigin.Types.source.Card
                        && msg.Cause.Id == _lastEffectCardId;

                    if (cardCause && PveRelicLedger.Has(_lastEffectCardCaster, Bookmark))
                    {
                        hp.ChangeHp -= 2;
                        extra = true;
                    }

                    // 50045 忍术飞镖: a damage effect card used on a monster makes it take
                    // extra damage equal to its mark layers. Marks are NOT consumed and are
                    // read BEFORE this card's damage is applied.
                    if (cardCause)
                    {
                        BattlePlayerData dartTarget = PveData.PD(hp.PlayerId);
                        if (dartTarget != null && dartTarget.characterType == CharacterType.Monster
                            && PveRelicLedger.Has(_lastEffectCardCaster, NinjaDart))
                        {
                            int marks = PveData.Mark(hp.PlayerId);
                            if (marks > 0)
                            {
                                hp.ChangeHp -= marks;
                                dartExtra = true;
                                PveLog.W("[relic] 50045 忍术飞镖: monster " + hp.PlayerId + " marks=" + marks
                                    + " -> effect card damage -" + marks);
                            }
                        }
                    }

                    // 12112 调查发现: 20031 deals +N damage (N = completed uses by this 121).
                    if (cardCause && _lastEffectCardId == 20031)
                    {
                        int n = PvePlayerPassives.Get12112DamageBonus(_lastEffectCardCaster);
                        if (n > 0)
                        {
                            hp.ChangeHp -= n;
                            blessExtra = true;
                            PveLog.W("[passive] 12112 20031 damage +" + n + " for "
                                + _lastEffectCardCaster + " -> monster " + hp.PlayerId);
                        }
                    }

                    // 12912 渊蚀印记: each 1291202 layer adds +1 to damage dealt by 赛克斯.
                    // This covers direct effect-card damage; PK damage is handled in
                    // SkillTentacleAtkModule (which adjusts attackerInfo.Atk) and must not
                    // be counted twice.
                    if (cardCause)
                    {
                        BattlePlayerData caster = PveData.PD(_lastEffectCardCaster);
                        BattlePlayerData marked = PveData.PD(hp.PlayerId);
                        if (caster != null && caster.player != null && caster.player.Hero.HeroId == 129
                            && PvePlayerPassives.Has(caster, 12912)
                            && marked != null && marked.characterType == CharacterType.Monster)
                        {
                            int marks = PveSkillExtra.BuffProgress(hp.PlayerId, PveSummons.MarkBuffId);
                            if (marks > 0)
                            {
                                hp.ChangeHp -= marks;
                                markExtra = true;
                                PveLog.W("[passive] 12912 渊蚀印记: 赛克斯 " + _lastEffectCardCaster
                                    + " card -> monster " + hp.PlayerId + " marks=" + marks
                                    + " -> damage -" + marks);
                            }
                        }
                    }

                    BattlePlayerData target = PveData.PD(hp.PlayerId);
                    if (target != null && target.characterType == CharacterType.Hero
                        && PveRelicLedger.Has(hp.PlayerId, Whetstone) && LowHp(target))
                    {
                        // "受到伤害-1": reduce the damage, floor at 0.
                        hp.ChangeHp = Mathf.Min(0, hp.ChangeHp + 1);
                        reduce = true;
                    }

                    if (!extra && !reduce && !dartExtra && !blessExtra && !markExtra) continue;
                    int upper = hp.MaxHp > 0 ? hp.MaxHp : int.MaxValue;
                    hp.CurrHp = Mathf.Clamp(hp.OriHp + hp.ChangeHp, 0, upper);
                    hp.RealChangeHp = hp.CurrHp - hp.OriHp;
                    PveLog.W("[relic] hp adjust player=" + hp.PlayerId + " change " + origChange + " -> "
                        + hp.ChangeHp + " (" + (extra ? "50081 +2 dmg" : "")
                        + (extra && (reduce || dartExtra) ? ", " : "")
                        + (dartExtra ? "50045 +marks dmg" : "")
                        + (dartExtra && reduce ? ", " : "")
                        + (blessExtra ? "12112 +uses dmg" : "")
                        + (blessExtra && reduce ? ", " : "")
                        + (markExtra ? "12912 +marks dmg" : "")
                        + (markExtra && reduce ? ", " : "")
                        + (reduce ? "50082 -1 dmg" : "") + ")"
                        + " -> curr " + hp.CurrHp + "/" + hp.MaxHp);
                }
            }
            catch (Exception e) { PveLog.W("[relic] hp adjust EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---- 50083 delayed extra 3-choice offer ----

        private static void ScheduleCycleOffer(long playerId, string why)
        {
            try
            {
                int round = 1;
                try
                {
                    RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                    if (room != null && room.Round > 0) round = room.Round;
                }
                catch { }
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                seat.CycleDueRound = round + 3;
                seat.CycleOfferDone = false;
                PveLog.W("[relic] 50083 循环往复: extra chip offer scheduled for round "
                    + seat.CycleDueRound + " (granted round " + round + ", +3 per official text; " + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50083 schedule EX " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask ProcessDelayedChipOffers(int round)
        {
            try
            {
                foreach (BattlePlayerData pd in PveBoard.AllHeroes())
                {
                    long pid = pd.player.Id;
                    if (!PveRelicLedger.Has(pid, CycleChip)) continue;
                    PveSeatChips seat = PveRelicLedger.Seat(pid);
                    if (seat.CycleOfferDone || seat.CycleDueRound <= 0) continue;
                    if (round < seat.CycleDueRound) continue;
                    PveLog.W("[relic] 50083 循环往复: due offer for " + pid + " at round " + round
                        + " (due " + seat.CycleDueRound + ") -> official RelicWindow 3-choice (not a direct grant)");
                    int chip = await PveRelicReward.OfferCycle(pid, "50083 循环往复 round " + round);
                    if (chip == 0)
                    {
                        PveLog.W("[relic] 50083: no selection at round " + round + " -> retry next round");
                        continue;
                    }
                    seat.CycleOfferDone = true;
                    PveLog.W("[relic] 50083: extra chip " + chip + " " + Name(chip) + " chosen by " + pid
                        + " (official window; no direct grant)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50083 process EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---- 50078 / 50079 pass-monster trigger + 50042 transfer ----

        private static bool IsBoss(long monsterPid)
        {
            BattlePlayerData pd = PveData.PD(monsterPid);
            if (pd == null || pd.characterType != CharacterType.Monster) return false;
            MonsterInfoConfigure cfg = PveData.MonsterCfg(pd.player.Hero.HeroId);
            return cfg != null && cfg.MonsterType == MonsterType.Boss;
        }

        public static async UniTask OnForgiveMonster(long attackerPid, long targetPid)
        {
            try
            {
                if (attackerPid == 0L || targetPid == 0L || attackerPid == targetPid) return;
                BattlePlayerData target = PveData.PD(targetPid);
                if (target == null || target.characterType != CharacterType.Monster)
                {
                    PveLog.W("[relic] pass-monster hook: target " + targetPid + " is not a monster -> ignored");
                    return;
                }
                PveLog.W("[relic] LOCAL FORGIVE: attacker " + attackerPid + " passed monster " + targetPid
                    + " (challenge-window Leave served by the local AskBattleC2S RPC; no packet)");
                if (PveRelicLedger.Has(attackerPid, PurpleStar))
                {
                    await PveData.Damage(targetPid, 1, "50078 紫色飞星: passed monster -> 1 damage");
                    await PveData.AddSalary(attackerPid, 1, "50078 紫色飞星: passed monster -> +1 starlight");
                    PveLog.W("[relic] 50078: 1 damage to " + targetPid + ", +1 starlight to " + attackerPid);
                }
                if (PveRelicLedger.Has(attackerPid, GoldStar))
                {
                    await PveData.Damage(targetPid, 2, "50079 金色飞星: passed monster -> 2 damage");
                    await PveData.AddSalary(attackerPid, 1, "50079 金色飞星: passed monster -> +1 starlight");
                    bool boss = IsBoss(targetPid);
                    int stacks = PveData.Salary(attackerPid);
                    PveLog.W("[relic] 50079: 2 damage to " + targetPid + ", +1 starlight"
                        + " (boss=" + boss + ", starlight stacks=" + stacks + ")");
                    BattlePlayerData t2 = PveData.PD(targetPid);
                    if (boss && stacks > 0 && t2 != null && t2.Property.HP.Value > 0)
                    {
                        await PveData.Damage(targetPid, stacks,
                            "50079 金色飞星: boss extra damage = starlight stacks " + stacks);
                    }
                }
            }
            catch (Exception e) { PveLog.W("[relic] forgive EX " + e.GetType().Name + " " + e.Message); }
        }

        // Called by the existing PVEShopBuyC2S assist wrapper. 50042 is owner-participant
        // based: every participant seat that owns the chip triggers its own copy.
        public static async UniTask OnTransferChips(long senderPid, long targetPid, int gold, string why)
        {
            try
            {
                if (gold <= 0 || senderPid == 0 || targetPid == 0 || senderPid == targetPid) return;
                bool a = PveRelicLedger.Has(senderPid, AtmMachine);
                bool b = PveRelicLedger.Has(targetPid, AtmMachine);
                int triggers = (a ? 1 : 0) + (b ? 1 : 0);
                bool fa = PveRelicLedger.Has(senderPid, Friendship);
                bool fb = PveRelicLedger.Has(targetPid, Friendship);
                int ftriggers = (fa ? 1 : 0) + (fb ? 1 : 0);
                for (int i = 0; i < ftriggers; i++)
                {
                    await PveData.AddCure(senderPid, 2, "50041 友情徽章: transfer -> sender +2 cure");
                    await PveData.AddCure(targetPid, 2, "50041 友情徽章: transfer -> target +2 cure");
                }
                if (ftriggers > 0)
                    PveLog.W("[relic] 50041 友情徽章: transfer " + senderPid + " -> " + targetPid
                        + " triggers=" + ftriggers + " (both +2 cure per owner copy; " + why + ")");
                if (triggers == 0) return;
                for (int i = 0; i < triggers; i++)
                {
                    await PveData.AddSalary(senderPid, 1, "50042 ATM机: transfer -> sender +1 starlight");
                    await PveData.AddSalary(targetPid, 1, "50042 ATM机: transfer -> target +1 starlight");
                    await PveData.AddGold(senderPid, 1, "50042 ATM机: transfer -> sender +1 star coin");
                    await PveData.AddGold(targetPid, 1, "50042 ATM机: transfer -> target +1 star coin");
                }
                PveLog.W("[relic] 50042 ATM机: transfer " + senderPid + " -> " + targetPid + " gold=" + gold
                    + " triggers=" + triggers + " (both +1 starlight/+1 star coin per owner copy; " + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50042 EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---- challenge-window Leave ("放过") enablement / pair lookup ----

        private static FieldInfo _fightAttackerField;
        private static FieldInfo _fightDefenderField;
        private static long _lastForgivePid;

        public static bool TryGetFightPair(out long attackerPid, out long defenderPid)
        {
            attackerPid = 0L;
            defenderPid = 0L;
            try
            {
                FightWindow w = SimpleSingletonProvider<UIManager>.inst.Fight;
                if (w == null) return false;
                if (_fightAttackerField == null)
                    _fightAttackerField = typeof(FightWindow).GetField("_AttackerData", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fightDefenderField == null)
                    _fightDefenderField = typeof(FightWindow).GetField("_DefenderData", BindingFlags.NonPublic | BindingFlags.Instance);
                BattlePlayerData a = _fightAttackerField != null ? _fightAttackerField.GetValue(w) as BattlePlayerData : null;
                BattlePlayerData d = _fightDefenderField != null ? _fightDefenderField.GetValue(w) as BattlePlayerData : null;
                if (a != null && a.player != null) attackerPid = a.player.Id;
                if (d != null && d.player != null) defenderPid = d.player.Id;
                return attackerPid != 0L || defenderPid != 0L;
            }
            catch (Exception e)
            {
                PveLog.W("[relic] fight pair EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        // Watched every 800ms by PveManager.Watchdog. MapType 10 disables the official
        // 放过 button (FightWindow.CheckLeave returns false for every hero on this map), so
        // it is permanently greyed out. This re-enables it for ANY local four-seat hero (no
        // 50078/50079 requirement): the chip triggers still fire via OnForgiveMonster for the
        // owners, and non-owners simply get a plain leave. The official non-MapType10 skill
        // constraint is preserved: if the attacker's CharacterInst.skill is a Skill_307 whose
        // CheckChallengeLeave(defender) is false, the button stays disabled (never bypassed).
        // The Leave C2S is served by PveChipHooks locally (no packet).
        public static bool TryEnableForgiveButton()
        {
            try
            {
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                FightWindow w = ui != null ? ui.Fight : null;
                if (w == null || !w.isShowing)
                {
                    _lastForgivePid = 0L;
                    return false;
                }
                UIFightWindow view = w.contentPane as UIFightWindow;
                if (view == null || view.com_LaunchPK == null || !view.com_LaunchPK.visible) return false;
                // step==1 is the challenge/launch window (OpenChallengeWin). Never expose Leave
                // during the card/dice/fight phases (2..6).
                if (view.step != null && view.step.selectedIndex != 1) return false;
                long a, d;
                if (!TryGetFightPair(out a, out d)) return false;
                if (!PveCoop.Active || a == 0L || PveCoop.ActivePlayerId != a) return false;
                // Retain the official Skill_307 restriction: a hero whose skill forbids this
                // leave keeps the button disabled (this mirrors FightWindow.CheckLeave, which
                // is dead on MapType10 but still meaningful for the local challenge window).
                BattlePlayerData apd = PveData.PD(a);
                if (apd != null && apd.CharacterInst != null && apd.CharacterInst.skill is Skill_307 sk
                    && PveData.PD(d) != null && !sk.CheckChallengeLeave(d))
                {
                    view.com_LaunchPK.btn_Leave.touchable = false;
                    view.com_LaunchPK.btn_Leave.grayed = true;
                    _lastForgivePid = 0L;
                    return false;
                }
                // 30714 正义的执行者: a hero with this passive cannot leave a monster
                // marked by 3071402 (the PveSkill wrapper is not a Skill_307 subclass).
                BattlePlayerData defPd = PveData.PD(d);
                if (apd != null && defPd != null && defPd.buffContainer != null
                    && defPd.buffContainer.Contain(3071402) && PvePlayerPassives.Has(apd, 30714))
                {
                    view.com_LaunchPK.btn_Leave.touchable = false;
                    view.com_LaunchPK.btn_Leave.grayed = true;
                    _lastForgivePid = 0L;
                    PveLog.W("[relic] 30714 marked monster " + d + " -> leave disabled for " + a);
                    return false;
                }
                view.com_LaunchPK.btn_Leave.touchable = true;
                view.com_LaunchPK.btn_Leave.grayed = false;
                view.com_LaunchPK.btn_ShowWin.visible = true;
                if (_lastForgivePid != a)
                {
                    _lastForgivePid = a;
                    PveLog.W("[relic] 本地 PVE 已恢复放过按钮 for attacker " + a
                        + " monster " + d + " (MapType10 hides it officially; any local hero may pass,"
                        + " Skill_307 constraint kept; Leave RPC stays local)");
                }
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[relic] forgive button EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        // ================= B2b: 9 classless common chips =================

        public static int CardDistanceBonus(long playerId)
        {
            return PveRelicLedger.Has(playerId, Satellite) ? 3 : 0;
        }

        // 50033 / 50041 / 50027 / 50029 share the hand-card event. isEffectCard=true for
        // UseEffectCardS2C (effect cards), false for BattleUseCardS2C (attack/defend cards).
        public static void OnHandCardPlayed(long playerId, int cardId, bool isEffectCard)
        {
            try
            {
                if (playerId == 0L || cardId == 0) return;
                if (!PveRelicLedger.Has(playerId, Candy)) return;
                PveData.AddCure(playerId, 1, "50033 可口糖果: played hand card " + cardId + " -> +1 cure").Forget();
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                int round = 1;
                try
                {
                    RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                    if (room != null && room.Round > 0) round = room.Round;
                }
                catch { }
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                bool full = pd.Property.maxHP > 0 && pd.Property.HP.Value >= pd.Property.maxHP;
                if (full && seat.TempCardRound != round)
                {
                    seat.TempCardRound = round;
                    seat.TempCardBase = pd.Property.CardMaxVailUseCount.Value;
                    seat.TempCardApplied = true;
                    PveData.SetUseCardMax(playerId, seat.TempCardBase + 1,
                        "50033 可口糖果: full HP -> +1 card play this turn").Forget();
                    PveLog.W("[relic] 50033 可口糖果: full HP -> card max "
                        + seat.TempCardBase + " -> " + (seat.TempCardBase + 1)
                        + " for round " + round + " (once per round; reset next round start)");
                }
            }
            catch (Exception e) { PveLog.W("[relic] hand card EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50033's "this turn +1 card play" is temporary; remove exactly one at next round start
        // (decrement rather than restoring an absolute base so other card-max bonuses survive).
        public static async UniTask ResetTempCardMax(long playerId, string why)
        {
            try
            {
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (!seat.TempCardApplied) return;
                seat.TempCardApplied = false;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                int cur = pd.Property.CardMaxVailUseCount.Value;
                int next = Mathf.Max(0, cur - 1);
                await PveData.SetUseCardMax(playerId, next, "50033 temp card play reset (" + why + ")");
                PveLog.W("[relic] 50033 temp card play removed for " + playerId + " (" + cur + " -> " + next
                    + ", " + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50033 reset EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50027 维生素药丸: UpdateHeroAttrS2C Card effects carry the full hand list. Compare it
        // with the per-seat snapshot to count gained cards even when the container was already
        // mutated before the dispatch (PveData.GiveCard / direct _HandCards.Add).
        public static List<KeyValuePair<long, int>> CaptureCardGains(UpdateHeroAttrS2C msg)
        {
            List<KeyValuePair<long, int>> gains = new List<KeyValuePair<long, int>>();
            try
            {
                if (msg == null || msg.EffectDatas == null) return gains;
                for (int i = 0; i < msg.EffectDatas.Count; i++)
                {
                    HeroAttrEffect eff = msg.EffectDatas[i];
                    if (eff == null || eff.Card == null) continue;
                    long pid = eff.Card.PlayerId != 0L ? eff.Card.PlayerId : msg.PlayerId;
                    int n = eff.Card.Cards != null ? eff.Card.Cards.Count : 0;
                    PveSeatChips seat = PveRelicLedger.Seat(pid);
                    int prev = seat.LastHandCount;
                    seat.LastHandCount = n;
                    if (prev >= 0 && n > prev && PveRelicLedger.Has(pid, Vitamins))
                    {
                        gains.Add(new KeyValuePair<long, int>(pid, n - prev));
                        PveLog.W("[relic] 50027 维生素药丸: " + pid + " hand " + prev + " -> " + n
                            + " -> +" + (n - prev) + " cure after apply");
                    }
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50027 capture EX " + e.GetType().Name + " " + e.Message); }
            return gains;
        }

        public static async UniTask ApplyCardGains(List<KeyValuePair<long, int>> gains)
        {
            if (gains == null) return;
            for (int i = 0; i < gains.Count; i++)
                await PveData.AddCure(gains[i].Key, gains[i].Value,
                    "50027 维生素药丸: +" + gains[i].Value + " card(s) gained");
        }

        // 50041 友情徽章: healing a friendly hero through a card (caster context from the last
        // effect card). Skill/chip heals without a card caster are not attributed (documented).
        public static List<KeyValuePair<long, long>> CaptureHealTriggers(UpdateHeroAttrS2C msg)
        {
            List<KeyValuePair<long, long>> pairs = new List<KeyValuePair<long, long>>();
            try
            {
                if (msg == null || msg.EffectDatas == null) return pairs;
                if (_lastEffectCardCaster == 0L || _lastEffectCardId == 0) return pairs;
                if (msg.Cause == null || msg.Cause.S != CauseOrigin.Types.source.Card
                    || msg.Cause.Id != _lastEffectCardId) return pairs;
                long healer = _lastEffectCardCaster;
                if (!PveRelicLedger.Has(healer, Friendship)) return pairs;
                for (int i = 0; i < msg.EffectDatas.Count; i++)
                {
                    HeroAttrEffect eff = msg.EffectDatas[i];
                    if (eff == null || eff.Hp == null) continue;
                    long target = eff.Hp.PlayerId;
                    if (target == 0L || target == healer) continue;
                    BattlePlayerData tpd = PveData.PD(target);
                    if (tpd == null || tpd.characterType != CharacterType.Hero) continue;
                    if (eff.Hp.RealChangeHp <= 0 && eff.Hp.ChangeHp <= 0) continue;
                    bool dup = false;
                    for (int k = 0; k < pairs.Count; k++)
                        if (pairs[k].Key == healer && pairs[k].Value == target) { dup = true; break; }
                    if (!dup) pairs.Add(new KeyValuePair<long, long>(healer, target));
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50041 capture EX " + e.GetType().Name + " " + e.Message); }
            return pairs;
        }

        public static async UniTask ApplyHealTriggers(List<KeyValuePair<long, long>> pairs)
        {
            if (pairs == null) return;
            for (int i = 0; i < pairs.Count; i++)
            {
                long healer = pairs[i].Key;
                long target = pairs[i].Value;
                await PveData.AddCure(healer, 2, "50041 友情徽章: healed friendly " + target + " -> +2 cure");
                await PveData.AddCure(target, 2, "50041 友情徽章: healed by friendly " + healer + " -> +2 cure");
                PveLog.W("[relic] 50041 友情徽章: card heal " + healer + " -> " + target + " both +2 cure");
            }
        }

        // 50034 大碗炖肉: round start, all friendly heroes within 5 tiles of the owner get
        // +1 cure and heal 1. Dead heroes are skipped (healing them would revive early).
        private static async UniTask ApplyStewAura(BattlePlayerData owner, int round)
        {
            try
            {
                if (owner == null || owner.Property == null || owner.Property.HP.Value <= 0) return;
                if (owner.CharacterInst == null || owner.CharacterInst.standLand == null) return;
                int from = owner.CharacterInst.standLand.Id;
                long oid = owner.player.Id;
                List<BattlePlayerData> alive = PveBoard.Heroes();
                int hits = 0;
                for (int i = 0; i < alive.Count; i++)
                {
                    BattlePlayerData h = alive[i];
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    int d = h.player.Id == oid ? 0 : PveBoard.Distance(from, h.CharacterInst.standLand.Id);
                    if (d > 5) continue;
                    await PveData.AddCure(h.player.Id, 1, "50034 大碗炖肉: within 5 of " + oid + " (d=" + d + ")");
                    await PveData.Heal(h.player.Id, 1, "50034 大碗炖肉: within 5 heal 1");
                    if (PveRelicLedger.Has(oid, Friendship) && h.player.Id != oid)
                    {
                        await PveData.AddCure(oid, 2, "50041 友情徽章: 50034 healed friendly " + h.player.Id + " -> +2 cure");
                        await PveData.AddCure(h.player.Id, 2, "50041 友情徽章: healed by friendly " + oid + " -> +2 cure");
                        PveLog.W("[relic] 50041 友情徽章: chip-heal " + oid + " -> " + h.player.Id + " both +2 cure");
                    }
                    hits++;
                }
                PveLog.W("[relic] 50034 大碗炖肉: round " + round + " owner " + oid + " land " + from
                    + " -> " + hits + " friendly hero(es) within 5: +1 cure, heal 1"
                    + " (local: heroes only; wiki/history says friendly roles)");
            }
            catch (Exception e) { PveLog.W("[relic] 50034 aura EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50036 “8面”骰子: final move point == 8 -> +8 star coins; every 8 cumulative final
        // move points -> +1 starlight. Called by the ThrowDiceS2C wrapper AFTER the B1/B2a
        // move bonuses, so "final point" includes them.
        public static async UniTask OnThrowFinal(long playerId, int finalPoint)
        {
            try
            {
                // 50088 跃迁引擎: the queued "next move +2" was consumed by this throw.
                ConsumeNextMoveBonus(playerId, "final move " + finalPoint);
                // 50084 能量回收: every 5 cumulative move points -> +2 energy layers.
                if (finalPoint > 0 && PveRelicLedger.Has(playerId, EnergyRecycle))
                {
                    PveSeatChips es = PveRelicLedger.Seat(playerId);
                    int before = es.EnergyMovePoints;
                    es.EnergyMovePoints += finalPoint;
                    int earned = es.EnergyMovePoints / 5;
                    if (earned > es.EnergyMovePaid)
                    {
                        int add = (earned - es.EnergyMovePaid) * 2;
                        es.EnergyMovePaid = earned;
                        await PveData.AddEnergy(playerId, add, "50084 能量回收: cumulative move "
                            + before + "+" + finalPoint + "=" + es.EnergyMovePoints + " -> +2 layers per 5");
                        PveLog.W("[relic] 50084 能量回收: cumulative move " + before + " + " + finalPoint
                            + " = " + es.EnergyMovePoints + " -> +" + add + " energy (" + earned + "x5)");
                    }
                }
                if (PveRelicLedger.Has(playerId, Dice8))
                {
                    PveSeatChips seat = PveRelicLedger.Seat(playerId);
                    if (finalPoint == 8)
                    {
                        PveData.AddGold(playerId, 8, "50036 “8面”骰子: final move point 8 -> +8 star coins").Forget();
                        PveLog.W("[relic] 50036: final move point 8 -> +8 star coins for " + playerId);
                    }
                    if (finalPoint > 0)
                    {
                        int before = seat.TotalMovePoints;
                        seat.TotalMovePoints += finalPoint;
                        int earned = seat.TotalMovePoints / 8;
                        if (earned > seat.MoveStarsPaid)
                        {
                            int add = earned - seat.MoveStarsPaid;
                            seat.MoveStarsPaid = earned;
                            PveData.AddSalary(playerId, add, "50036 “8面”骰子: every 8 cumulative move -> +1 starlight")
                                .Forget();
                            PveLog.W("[relic] 50036: cumulative move " + before + " + " + finalPoint + " = "
                                + seat.TotalMovePoints + " -> +" + add + " starlight (" + earned + "x8)");
                        }
                    }
                }
                // 50085: the >7-layer attack bonus follows the energy value after the throw.
                await SyncEnergyChips(playerId, "after throw " + finalPoint);
            }
            catch (Exception e) { PveLog.W("[relic] 50036/50084 EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---- B2c energy batch (50084..50091): all layers land on the official
        // 10014 / Hero.EnergyNum value (PveData.AddEnergy). No local energy counter. ----

        public static async UniTask OnCurrentSwordHit(long playerId, long targetPid)
        {
            try
            {
                await PveData.AddEnergy(playerId, 2, "50085 电流剑: attack hit " + targetPid + " -> +2 energy");
                await SyncEnergyChips(playerId, "50085 after hit on " + targetPid);
            }
            catch (Exception e) { PveLog.W("[relic] 50085 hit EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50085 电流剑 "充能层数大于7时，攻击力+2": state-based, kept reversible by
        // remembering how much attack this chip currently adds (seat.EnergyAtk85).
        public static async UniTask SyncEnergyChips(long playerId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (PveRelicLedger.Has(playerId, CurrentSword))
                {
                    int energy = PveData.Energy(playerId);
                    int target = energy > 7 ? 2 : 0;
                    int delta = target - seat.EnergyAtk85;
                    if (delta != 0)
                    {
                        await PveData.AddAttr(playerId, delta, 0, "50085 电流剑 energy=" + energy
                            + " -> atk " + target + " (" + why + ")");
                        seat.EnergyAtk85 = target;
                        PveLog.W("[relic] 50085 电流剑: energy " + energy + " (>7? " + (energy > 7) + ") -> atk "
                            + target + " for " + playerId + " (" + why + ")");
                    }
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50085 sync EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50090 永动机 "回合开始时，如果自身充能层数低于6，则使充能层数变为6".
        public static async UniTask EnsureMotorEnergy(long playerId, string why)
        {
            try
            {
                int energy = PveData.Energy(playerId);
                if (energy >= 6) return;
                await PveData.AddEnergy(playerId, 6 - energy, "50090 永动机: round start energy "
                    + energy + " < 6 -> 6 (" + why + ")");
                PveLog.W("[relic] 50090 永动机: energy " + energy + " -> 6 for " + playerId + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50090 EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50087 电击手套: temporary attack (+2 per monster hit) lasts 1 round, so it is
        // removed at the next round start (never left as a permanent attribute).
        public static async UniTask ExpireGloveAtk(long playerId, int round, string why)
        {
            try
            {
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (seat.GloveAtkApplied == 0) return;
                if (seat.GloveExpireRound != 0 && round < seat.GloveExpireRound) return;
                int applied = seat.GloveAtkApplied;
                seat.GloveAtkApplied = 0;
                seat.GloveExpireRound = 0;
                await PveData.AddAttr(playerId, -applied, 0, "50087 电击手套: temporary atk expired ("
                    + why + ")");
                PveLog.W("[relic] 50087 电击手套: temporary atk +" + applied + " removed for " + playerId
                    + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50087 expire EX " + e.GetType().Name + " " + e.Message); }
        }

        // 50089 电流核心: the "this turn +1 card play" is temporary, like 50033's.
        public static async UniTask ResetBatteryCard(long playerId, string why)
        {
            try
            {
                PveSeatChips seat = PveRelicLedger.Seat(playerId);
                if (!seat.BatteryCardApplied) return;
                seat.BatteryCardApplied = false;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                int cur = pd.Property.CardMaxVailUseCount.Value;
                int next = Mathf.Max(0, cur - 1);
                await PveData.SetUseCardMax(playerId, next, "50089 temp card play reset (" + why + ")");
                PveLog.W("[relic] 50089 电流核心: temp card play removed for " + playerId
                    + " (" + cur + " -> " + next + ", " + why + ")");
            }
            catch (Exception e) { PveLog.W("[relic] 50089 reset EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // B2b 50013 手电筒-强光: attacking a monster adds floor(current starlight / 4) to that
    // attack's Atk. Text does not say "本次" or "永久"; per-attack is the literal reading
    // ("攻击怪物时") and is marked unverified. The +1 starlight on hit is applied by
    // OnBattleResolved after the attack resolves.
    public class RelicFlashlightModule : BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                if (!PveRelicLedger.Has(buff.PlayerId, PveRelics.Flashlight)) return UniTask.CompletedTask;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null || fight.battleFightData.attackerInfo == null) return UniTask.CompletedTask;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId) return UniTask.CompletedTask;
                if (fight.battleFightData.defenderInfo == null) return UniTask.CompletedTask;
                BattlePlayerData def = PveData.PD(fight.battleFightData.defenderInfo.PlayerId);
                if (def == null || def.characterType != CharacterType.Monster)
                {
                    PveLog.W("[relic] 50013: defender " + (def != null ? def.player.Id : 0L)
                        + " is not a monster -> no starlight-scaling attack bonus");
                    return UniTask.CompletedTask;
                }
                int stacks = PveData.Salary(buff.PlayerId);
                int bonus = stacks / 4;
                if (bonus > 0)
                {
                    fight.battleFightData.attackerInfo.Atk += bonus;
                    PveLog.W("[relic] 50013 手电筒-强光: starlight=" + stacks + " -> this attack Atk +" + bonus
                        + " (floor/4; per-attack reading, permanent reading unverified)"
                        + " -> " + fight.battleFightData.attackerInfo.Atk);
                }
                else
                {
                    PveLog.W("[relic] 50013: starlight=" + stacks + " <4 -> no attack bonus this attack");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50013 module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // B2a 50043 星币锤: on attack, if current star coins > 20, add 30% of the current star
    // coins to this attack, then spend 6 star coins. Runs in the live PK path (OnPKStart)
    // before DealPKPoint reads attackerInfo.Atk.
    public class RelicCoinHammerModule : BaseBuffModule
    {
        public override async UniTask Apply(party.model.Buff buff)
        {
            try
            {
                if (!PveRelicLedger.Has(buff.PlayerId, PveRelics.CoinHammer)) return;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null || fight.battleFightData.attackerInfo == null) return;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId) return;
                BattlePlayerData pd = PveData.PD(buff.PlayerId);
                if (pd == null || pd.Property == null) return;
                int gold = pd.Property.gold.Value;
                if (gold <= 20)
                {
                    PveLog.W("[relic] 50043 星币锤: attacker " + buff.PlayerId + " gold=" + gold
                        + " <=20 -> no bonus this attack");
                    return;
                }
                int bonus = Mathf.FloorToInt(gold * 0.30f);
                if (bonus > 0)
                {
                    fight.battleFightData.attackerInfo.Atk += bonus;
                    PveLog.W("[relic] 50043 星币锤: gold=" + gold + " -> Atk +" + bonus
                        + " (30%), attackerInfo.Atk=" + fight.battleFightData.attackerInfo.Atk);
                    await PveData.AddGold(buff.PlayerId, -6, "50043 星币锤: attack bonus spent 6 star coins");
                }
            }
            catch (Exception e) { PveLog.W("[relic] 50043 module EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 50101 "出牌数+1": applied once per grant. The ledger flag makes a re-add after death
    // a no-op, and the module has no OnRemove (so ClearBuff cannot drop the +1).
    public class RelicCardPlayModule : BaseBuffModule
    {
        public override async UniTask Apply(party.model.Buff buff)
        {
            try
            {
                PveChipState st = PveRelicLedger.Get(buff.PlayerId, PveRelics.FlowerHeaddress);
                if (st != null && st.CardApplied)
                {
                    PveLog.W("[relic] 50101 card +1 already applied for " + buff.PlayerId + "; OnCreate skipped");
                    return;
                }
                await PveRelics.ApplyCardPlus(buff.PlayerId, "buff OnCreate");
            }
            catch (Exception e) { PveLog.W("[relic] 50101 module EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 50100 "仪礼剑": damage +N on PK attacks initiated by this hero. Runs inside the
    // existing PK path (TutorialBoardManager.OnPKStart -> buff module) BEFORE DealPKPoint
    // reads fight.battleFightData.attackerInfo.Atk, so the +N really changes the damage.
    // PveBattle.cs is not touched. Only PK damage is covered; skill/card/event damage is
    // not (documented local approximation).
    public class RelicSwordDamageModule : BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(buff.PlayerId);
                if (pd == null) return UniTask.CompletedTask;
                if (!PveRelicLedger.Has(buff.PlayerId, PveRelics.RitualSword)) return UniTask.CompletedTask;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                if (fight.battleFightData.attackerInfo == null) return UniTask.CompletedTask;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId)
                {
                    PveLog.W("[relic] 50100 module skipped: attacker is "
                        + fight.battleFightData.attackerInfo.PlayerId + ", buff owner is " + buff.PlayerId);
                    return UniTask.CompletedTask;
                }
                int bonus = PveRelics.SwordDamageBonus(buff.PlayerId);
                if (bonus <= 0) return UniTask.CompletedTask;
                fight.battleFightData.attackerInfo.Atk += bonus;
                PveLog.W("[relic] 50100 仪礼剑: PK attacker " + buff.PlayerId + " Atk +" + bonus
                    + " (1 + knock-downs " + PveRelicLedger.Seat(buff.PlayerId).SwordDeathStacks
                    + ") -> " + fight.battleFightData.attackerInfo.Atk + " (local approximation, PK only)");
            }
            catch (Exception e) { PveLog.W("[relic] 50100 module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // 50044 鹰眼瞄具 "攻击时先施加1层标记，本次攻击增加目标标记层数×2的攻击力":
    // runs in the live PK attack-start hook, BEFORE DealPKPoint reads attackerInfo.Atk.
    // The mark is the official 10006 / Hero.MarkNum value (PveData.AddMark), not a log.
    // Reading of "目标标记层数": layers AFTER this chip's own +1 mark (text says 先施加).
    // Per-attack only: no permanent Atk is written, marks are not consumed.
    public class RelicEagleEyeModule : BaseBuffModule
    {
        public override async UniTask Apply(party.model.Buff buff)
        {
            try
            {
                if (!PveRelicLedger.Has(buff.PlayerId, PveRelics.EagleEye)) return;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null || fight.battleFightData.attackerInfo == null) return;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId) return;
                if (fight.battleFightData.defenderInfo == null) return;
                long target = fight.battleFightData.defenderInfo.PlayerId;
                BattlePlayerData def = PveData.PD(target);
                if (def == null || def.characterType != CharacterType.Monster)
                {
                    PveLog.W("[relic] 50044: defender " + target + " is not a monster -> no mark / no bonus");
                    return;
                }
                int before = PveData.Mark(target);
                await PveData.AddMark(target, 1, "50044 鹰眼瞄具: attack -> +1 mark (before this attack resolves)");
                int after = PveData.Mark(target);
                int bonus = after * 2;
                if (bonus > 0)
                {
                    fight.battleFightData.attackerInfo.Atk += bonus;
                    PveLog.W("[relic] 50044 鹰眼瞄具: monster " + target + " marks " + before + " -> " + after
                        + " -> this attack Atk +" + bonus + " (marks*2, per-attack, no consume)"
                        + " -> " + fight.battleFightData.attackerInfo.Atk);
                }
                else
                    PveLog.W("[relic] 50044 鹰眼瞄具: monster " + target + " marks " + after + " -> no bonus");
            }
            catch (Exception e) { PveLog.W("[relic] 50044 module EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 50052 普通瞄具 "攻击时施加1层标记": same PK attack-start hook. The flat Atk +2 is
    // granted once at grant time (PveData.AddAttr), so this module only adds the mark.
    public class RelicMarkOnAttackModule : BaseBuffModule
    {
        public override async UniTask Apply(party.model.Buff buff)
        {
            try
            {
                if (!PveRelicLedger.Has(buff.PlayerId, PveRelics.CommonSight)) return;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null || fight.battleFightData.attackerInfo == null) return;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId) return;
                if (fight.battleFightData.defenderInfo == null) return;
                long target = fight.battleFightData.defenderInfo.PlayerId;
                BattlePlayerData def = PveData.PD(target);
                if (def == null || def.characterType != CharacterType.Monster)
                {
                    PveLog.W("[relic] 50052: defender " + target + " is not a monster -> no mark");
                    return;
                }
                int before = PveData.Mark(target);
                await PveData.AddMark(target, 1, "50052 普通瞄具: attack -> +1 mark on the defender");
                PveLog.W("[relic] 50052 普通瞄具: attacker " + buff.PlayerId + " marked monster " + target
                    + " " + before + " -> " + PveData.Mark(target) + " (per-attack, no consume)");
            }
            catch (Exception e) { PveLog.W("[relic] 50052 module EX " + e.GetType().Name + " " + e.Message); }
        }
    }
}