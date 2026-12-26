using System;
using System.Collections.Generic;
using Core.Tutorial;
using Core.Unit;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UnityEngine;

namespace JxpdPve
{
    // Real PVE data access + local attribute / clue helpers.
    // All ids below come from cfg/*.bytes decoded into json/ and are re-checked at runtime
    // by PveData.DumpRuntime().
    public static class PveData
    {
        public const int Difficulty = 0;

        public static CharacterInfoConfigure HeroCfg(int heroId)
        {
            CharacterInfoConfigure c;
            return StaticConfigure.Character.InfoDict.TryGetValue(heroId, out c) ? c : null;
        }

        public static MonsterInfoConfigure MonsterCfg(int monsterId)
        {
            MonsterInfoConfigure c;
            return StaticConfigure.Monster.InfoDict.TryGetValue(monsterId, out c) ? c : null;
        }

        // Difficulty 0 MonsterAttributeConfigureItems (the prototype used the base
        // MonsterInfoConfigure values, which is why 1067 showed 11/4/3 instead of 9/1/1).
        public static MonsterAttributeConfigureItem MonsterAttr(int monsterId, int difficulty = Difficulty)
        {
            MonsterInfoConfigure cfg = MonsterCfg(monsterId);
            if (cfg == null) return null;
            MonsterAttributeConfigureItem item = cfg.GetMonsterAttributeConfigureByDifficulty(difficulty);
            if (item == null) item = cfg.GetMonsterAttributeConfigureByDifficulty(0);
            return item;
        }

        public static SkillInfoConfigure SkillCfg(int skillId)
        {
            SkillInfoConfigure c;
            return StaticConfigure.Skill.InfoDict.TryGetValue(skillId, out c) ? c : null;
        }

        public static CardInfoConfigure CardCfg(int cardId)
        {
            CardInfoConfigure c;
            return StaticConfigure.Card.InfoDict.TryGetValue(cardId, out c) ? c : null;
        }

        public static int Param(SkillInfoConfigure s, int index, int def = 0)
        {
            if (s == null || s.Params == null || s.Params.Count <= index) return def;
            return s.Params[index];
        }

        public static BattlePlayerData PD(long pid)
        {
            return SimpleSingletonProvider<GameLogicManager>.inst.battle.GetPlayerDataById(pid);
        }

        public static BattlePlayerData Self()
        {
            return SimpleSingletonProvider<GameLogicManager>.inst.battle.GetSelfPlayerData();
        }

        // Per-hero CRIME stacks (Buff 10013), NOT the global clue counter (RoomInfo.ClueNum).
        // Kept under the historical name Clue for the existing monster code paths.
        public static int Clue(long pid)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return 0;
            return pd.Property.CrimeNum.property.Value;
        }

        public static void SetClueRaw(long pid, int n)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            pd.Property.CrimeNum.UpdateProperty(Mathf.Max(0, n));
        }

        public static async UniTask AddClue(long pid, int n, string why, int causeId = 0)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null || n == 0) return;
            int old = Clue(pid);
            int now = Mathf.Max(0, old + n);
            // Keep the direct write (guaranteed) and push the original crime-num
            // effect as well so the clue icon / count UI stays the vanilla one.
            pd.Property.CrimeNum.UpdateProperty(now);
            await PveBuff.PushClue(pid, old, now, causeId);
            PveLog.W("[crime] " + pid + " " + old + " -> " + now + " (" + why + ")");
            // 50092 放大镜: attack/defense mirror follows this hero's crime stacks
            // (local equivalent of the official AdditionAttribute; capped at 4).
            await PveRelics.SyncMirror(pid, "crime changed: " + why);

            // 1005 "any hero crime >=4" is a GLOBAL clue condition; the reveal condition
            // is ClueNum>=4 (or round 8), never a hero's crime stack. All clue bookkeeping
            // lives in PveClues now.
            if (pd.characterType == CharacterType.Hero)
                await PveClues.OnCrimeChanged(why);
        }

        public static async UniTask AddGold(long pid, int n, string why, int causeId = 0)
        {
            if (n == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = causeId },
                PlayerId = pid,
                EffectDatas = { cm.GetGoldUpdate(pid, n) }
            });
            PveLog.W("[gold] " + pid + " " + (n > 0 ? "+" : "") + n + " (" + why + ") -> " + pd.Property.gold.Value);
        }

        public static async UniTask SetGold(long pid, int value, string why)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            int cur = pd.Property.gold.Value;
            await AddGold(pid, value - cur, why);
        }

        public static async UniTask Heal(long pid, int n, string why, int causeId = 0)
        {
            if (n <= 0) return;
            BattlePlayerData before = PD(pid);
            int beforeHp = before == null ? 0 : before.Property.HP.Value;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = causeId },
                PlayerId = pid,
                EffectDatas = { cm.GetHpUpdate(pid, n) }
            });
            int afterHp = PD(pid).Property.HP.Value;
            // 12302 白泽赐福 needs the healing overflow (requested - effective) of the round.
            int overflow = n - Mathf.Max(0, afterHp - beforeHp);
            if (overflow > 0) PveSkillExtra.NoteHealingOverflow(pid, overflow);
            // 30412 交际花: 恢复生命时获得1层3041201 (最多5层)
            if (afterHp > beforeHp)
            {
                BattlePlayerData healed = PD(pid);
                if (healed != null && PvePlayerPassives.Has(healed, 30412))
                {
                    int st = PveSkillExtra.BuffProgress(pid, 3041201);
                    if (st < 5)
                        PveSkillExtra.AddBuffStack(pid, 3041201, 1, 30412, 0).Forget();
                }
            }
            PveLog.W("[heal] " + pid + " +" + n + " (" + why + ") -> " + afterHp
                + (overflow > 0 ? " overflow=" + overflow : ""));
        }

        public static async UniTask Damage(long pid, int n, string why)
        {
            if (n <= 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            // 30613 挚友守护: 305 takes 1 less damage near 306 (non-PK paths)
            int reduced = PvePlayerSkills.ReduceIncomingDamage(pid, n);
            if (reduced != n) PveLog.W("[passive] 30613 damage " + n + " -> " + reduced + " for " + pid);
            n = reduced;
            if (n <= 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            HeroAttrEffect hp = cm.GetHpUpdate(pid, -n);
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas = { hp }
            });
            PveLog.W("[dmg] " + pid + " -" + n + " (" + why + ") -> " + pd.Property.HP.Value);
            if (pd.Property.HP.Value <= 0 && pd.characterType == CharacterType.Hero)
                await AddClue(pid, -1, "hero defeated: lose 1 clue (buff 10013)");
        }

        // 50101 花型头饰 / official 50028-style "card play +N" goes through the same
        // UpdateHeroAttrS2C -> BattleProperty.OnCardCountChanged chain the client uses.
        // 星光 (wiki/Dex "星光") = Hero.SalaryNum / Property.SalaryCount (buff 10005).
        // The chip texts use the icon 0b2; the official STRRelic text and the wiki call it
        // 星光, NOT 星币 (Gold). All B2a salary effects go through this chain.
        public static async UniTask AddSalary(long pid, int n, string why)
        {
            if (n == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.SalaryCount.property.Value;
            int now = Mathf.Max(0, old + n);
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        SalaryNum = new HeroSalaryNumChangeS2C
                        {
                            PlayerId = pid,
                            ChangeNum = n,
                            OriNum = old,
                            CurrNum = now
                        }
                    }
                }
            });
            PveLog.W("[salary] " + pid + " " + old + " -> " + now + " (" + why + ")");
        }

        public static int Salary(long pid)
        {
            BattlePlayerData pd = PD(pid);
            return pd == null || pd.Property == null ? 0 : pd.Property.SalaryCount.property.Value;
        }

        // 治愈 (Cure) layers: 10004 / Hero.CureNum.
        public static async UniTask AddCure(long pid, int n, string why)
        {
            if (n == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.CureCount.property.Value;
            int now = Mathf.Max(0, old + n);
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        CureNum = new HeroCureNumChangeS2C
                        {
                            PlayerId = pid,
                            ChangeNum = n,
                            OriNum = old,
                            CurrNum = now
                        }
                    }
                }
            });
            PveLog.W("[cure] " + pid + " " + old + " -> " + now + " (" + why + ")");
        }

        public static int Cure(long pid)
        {
            BattlePlayerData pd = PD(pid);
            return pd == null || pd.Property == null ? 0 : pd.Property.CureCount.property.Value;
        }

        // 标记 (Mark) layers on a monster: 10006 / Hero.MarkNum.
        public static async UniTask AddMark(long pid, int n, string why)
        {
            if (n == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.MarkCount.property.Value;
            int now = Mathf.Max(0, old + n);
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        MarkNum = new HeroMarkNumChangeS2C
                        {
                            PlayerId = pid, ChangeNum = n, OriNum = old, CurrNum = now
                        }
                    }
                }
            });
            PveLog.W("[mark] " + pid + " " + old + " -> " + now + " (" + why + ")");
        }

        public static int Mark(long pid)
        {
            BattlePlayerData pd = PD(pid);
            return pd == null || pd.Property == null ? 0 : pd.Property.MarkCount.property.Value;
        }

        // 充能 (Energy): 10014 / Hero.EnergyNum.
        // 2026-10-15 official balance update: the charge-layer cap is 15 (was 10).
        // This is the same update that introduced current 50087 / 50088 text.
        public const int MaxEnergy = 15;

        public static async UniTask AddEnergy(long pid, int n, string why)
        {
            if (n == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.EnergyNum.property.Value;
            int now = Mathf.Clamp(old + n, 0, MaxEnergy);
            if (now == old) return;
            int change = now - old;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        EnergyNum = new HeroEnergyNumChangeS2C
                        {
                            PlayerId = pid, ChangeNum = change, OriNum = old, CurrNum = now
                        }
                    }
                }
            });
            PveLog.W("[energy] " + pid + " " + old + " -> " + now + " (" + why + ")");
        }

        public static int Energy(long pid)
        {
            BattlePlayerData pd = PD(pid);
            return pd == null || pd.Property == null ? 0 : pd.Property.EnergyNum.property.Value;
        }

        // 50066 探天卫星: all effect-card range +3. Uses the existing
        // CardDistanceChangeS2C -> BattleProperty.OnCardDistanceChanged chain; the local
        // 12102 skill restore path adds the chip bonus so it is not wiped.
        public static async UniTask AddCardDistance(long pid, int add, string why)
        {
            if (add == 0) return;
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.CardAddDistance.Value;
            int now = Mathf.Max(0, old + add);
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        CardDistance = new CardDistanceChangeS2C { PlayerId = pid, CurrDistance = now }
                    }
                }
            });
            PveLog.W("[carddist] " + pid + " " + old + " -> " + now + " (" + why + ")");
        }

        public static async UniTask SetUseCardMax(long pid, int value, string why)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null || pd.Property == null) return;
            int old = pd.Property.CardMaxVailUseCount.Value;
            if (old == value)
            {
                PveLog.W("[cardmax] " + pid + " already " + value + " (" + why + ")");
                return;
            }
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.HeroBuff, Id = 0L },
                PlayerId = pid,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = pid,
                        UseCardNum = new HeroUseCardNumChangeS2C
                        {
                            PlayerId = pid,
                            UseCardMaxNum = value,
                            UseCardNum = Mathf.Max(0, value - pd.Property.cardUseTimes.Value)
                        }
                    }
                }
            });
            // Keep the serialized Hero field in sync too (old local module wrote it directly;
            // the official client reads CardMaxVailUseCount for the hand UI).
            pd.player.Hero.UseCardMaxNum = value;
            PveLog.W("[cardmax] " + pid + " " + old + " -> " + value + " (" + why + ")");
        }

        public static async UniTask AddAttr(long pid, int atk, int def, string why)
        {
            if (atk == 0 && def == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            UpdateHeroAttrS2C msg = new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid
            };
            if (atk != 0) msg.EffectDatas.Add(cm.GetAtkUpdate(pid, atk));
            if (def != 0) msg.EffectDatas.Add(cm.GetDefUpdate(pid, def));
            await cm.CreateUpdateAttrData(msg);
            BattlePlayerData pd = PD(pid);
            PveLog.W("[attr] " + pid + " atk" + (atk >= 0 ? "+" : "") + atk + " def" + (def >= 0 ? "+" : "") + def
                + " (" + why + ") -> " + pd.Property.ATK.Value + "/" + pd.Property.DEF.Value);
        }

        // Raise max HP and restore the unit to the NEW full value. Official replay:
        // 1067 reveal 15/15 -> 271/271, then the clue penalty deals 100 -> 171/271.
        // (Healing only +addMax would leave 135/271 and is contradicted by the replay.)
        public static async UniTask AddMaxHpHeal(long pid, int addMax, string why)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null || addMax <= 0) return;
            int oldHp = pd.Property.HP.Value;
            int oldMax = pd.Property.maxHP;
            int newMax = oldMax + addMax;
            int newHp = newMax;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            HeroAttrEffect effect = new HeroAttrEffect
            {
                PlayerId = pid,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = pid,
                    ChangeHp = addMax,
                    OriHp = oldHp,
                    CurrHp = newHp,
                    RealChangeHp = newHp - oldHp,
                    MaxHp = newMax
                }
            };
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas = { effect }
            });
            PveLog.W("[maxhp] " + pid + " +" + addMax + " (" + why + ") -> " + newHp + "/" + newMax);
            await PveRelics.SyncMaxHpChip(pid, "max hp changed: " + why);
        }

        public static async UniTask SetHp(long pid, int value, string why)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            int cur = pd.Property.HP.Value;
            HeroAttrEffect hp = cm.GetHpUpdate(pid, value - cur);
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = pid,
                EffectDatas = { hp }
            });
            PveLog.W("[hp] " + pid + " -> " + pd.Property.HP.Value + " (" + why + ")");
        }

        public static async UniTask GiveCard(long pid, int cardId, string why, int causeId = 0)
        {
            BattlePlayerData pd = PD(pid);
            if (pd == null) return;
            // 12612 (1261204 up) / 12812 conversions apply to cards gained this way too.
            cardId = PvePlayerPassives.TransformCard(pid, cardId);
            pd.cardContainer._HandCards.Add(HandCardData.GetTutorialHandCardData(cardId));
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = causeId != 0 ? causeId : cardId },
                PlayerId = pid,
                EffectDatas = { cm.GetCardUpdate(pid, pd.cardContainer._CardInfos) }
            });
            PveLog.W("[card] " + pid + " gets " + cardId + " (" + why + ") hand=" + pd.cardContainer._HandCards.Count);
        }

        // ---- local PVE monster state accessors (PveMonsterHooks) ----
        public static int StolenGold(long pid) { return PveWorld.GetStolenGold(pid); }
        public static void SetStolenGold(long pid, int v) { PveWorld.SetStolenGold(pid, v); }
        public static int DamageTaken(long pid) { return PveWorld.GetDamageTaken(pid); }

        // Runtime data-version check: the prototype read 1067 base stats and event
        // trigger params from an older asset bundle. Log what THIS build actually has.
        public static void DumpRuntime()
        {
            try
            {
                MapInfoConfigure map = StaticConfigure.Map.InfoDict[82016];
                PveLog.W("[cfg] map82016 Mids=[" + string.Join(",", map.Mids) + "] specialCards=[" + string.Join(",", map.MapSpecialCard) + "] preload=[" + string.Join(",", map.PreloadCharacterIds) + "]");
                foreach (int mid in map.Mids)
                {
                    MapSceneConfigure scene;
                    string asset = StaticConfigure.Map.SceneDict.TryGetValue(mid, out scene) ? scene.AssetName : "?";
                    PveLog.W("[cfg] Mid " + mid + " -> " + asset);
                }
                int[] evIds = new int[] { 32121, 32122, 32123, 32124 };
                foreach (int ev in evIds)
                {
                    MapEventInfoConfigure cfg;
                    if (StaticConfigure.MapEvent.InfoDict.TryGetValue(ev, out cfg))
                        PveLog.W("[cfg] event " + ev + " Triggerparams=[" + string.Join(",", cfg.Triggerparams) + "] effects=" + cfg.MapEventEffectConfigs.Count);
                }
                int[] misIds = new int[] { 321100, 321110, 321120, 321130 };
                foreach (int mi in misIds)
                {
                    PVEMissionInfoConfigure cfg;
                    if (StaticConfigure.PVEMission.InfoDict.TryGetValue(mi, out cfg))
                        PveLog.W("[cfg] mission " + mi + " trigger=" + string.Join(",", cfg.Triggerparams) + " targets=" + cfg.MissionTargetConfigs.Count);
                }
                foreach (int mid in new int[] { 1001, 1067, 1068, 1069, 1070, 1076, 1022, 1023, 1024 })
                {
                    MonsterAttributeConfigureItem a = MonsterAttr(mid);
                    PveLog.W("[cfg] monster " + mid + " diff0 hp=" + (a == null ? -1 : a.Blood) + " atk=" + (a == null ? -1 : a.Attack)
                        + " def=" + (a == null ? -1 : a.Defense) + " active=" + (a == null ? 0 : a.PveActiveSkill)
                        + " extra=[" + (a == null ? "" : string.Join(",", a.PveActiveSkillExtra)) + "]"
                        + " passive=[" + (a == null ? "" : string.Join(",", a.PvePassiveSkills)) + "]");
                }
                CharacterInfoConfigure hero = HeroCfg(102);
                if (hero != null)
                    PveLog.W("[cfg] hero102 hp=" + hero.Blood + " atk=" + hero.Attack + " def=" + hero.Defense
                        + " pveActive=" + hero.PveActiveSkill + " pvePassive=[" + string.Join(",", hero.PvePassiveSkills) + "]");
                CardInfoConfigure card = CardCfg(21025);
                if (card != null)
                    PveLog.W("[cfg] card21025 type=" + card.EffectType + " params=[" + string.Join(",", card.Params) + "]");
            }
            catch (Exception e)
            {
                PveLog.W("[cfg] dump fail " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    // Cross-cutting PVE combat state (kept out of the Unity component so it survives
    // monster respawns and scene reloads).
    public static class PveWorld
    {
        public static bool Revealed = false;
        public static long BossId = 0;
        public static readonly Dictionary<string, int> SkillCd = new Dictionary<string, int>();
        public static readonly Dictionary<long, int> StolenGold = new Dictionary<long, int>();
        public static readonly Dictionary<long, int> DamageTaken = new Dictionary<long, int>();
        public static readonly Dictionary<long, bool> TrueCulprit = new Dictionary<long, bool>();
        public static readonly Dictionary<long, bool> ExtraEvent = new Dictionary<long, bool>();
        public static readonly List<ReviveEntry> Revives = new List<ReviveEntry>();
        public static int LastClueCardRound = -1;

        // monster hook state (PveMonsterHooks)
        public static readonly Dictionary<long, bool> DeadHandledDict = new Dictionary<long, bool>();
        public static readonly Dictionary<long, long> PKOpponentDict = new Dictionary<long, long>();
        public static readonly Dictionary<long, int> ClueStatDict = new Dictionary<long, int>();
        public static int CluesAfterReveal = 0;
        public static long PkBonusBattle = 0;
        // Official progress model (82016): progress = round - ProgressPenalty + DeathProgress.
        // ProgressPenalty counts RewardConfigs{3:[-1]} ("进度-1", applied at round end);
        // DeathProgress counts hero deaths (one per death edge, +1 each).
        public static int ProgressPenalty = 0;
        public static int DeathProgress = 0;
        // MaxProgress in GameProgressChangeS2C is the high-water mark actually reached,
        // NOT the configured ProgressLimit.
        public static int ProgressHighWater = 0;
        // Map events 32121..32124 fire once when GameProgress reaches their trigger.
        public static readonly HashSet<int> EventsFired = new HashSet<int>();
        public static readonly Dictionary<long, int> HeroKills = new Dictionary<long, int>();
        // Last known land/front of every monster. Local movement updates Character.standLand
        // but not RoomPlayer.NodeId, and BattleLogic.DeadDeal disposes the character on
        // death, so a revive needs this tracked position to re-instantiate the entity.
        public static readonly Dictionary<long, int> MonsterLand = new Dictionary<long, int>();
        public static readonly Dictionary<long, int> MonsterFront = new Dictionary<long, int>();

        public class ReviveEntry
        {
            public long PlayerId;
            public int MonsterId;
            public int LandId;
            public int Round;
            public long Killer;
        }

        public static void Reset()
        {
            Revealed = false;
            BossId = 0;
            SkillCd.Clear();
            StolenGold.Clear();
            DamageTaken.Clear();
            TrueCulprit.Clear();
            ExtraEvent.Clear();
            Revives.Clear();
            LastClueCardRound = -1;
            DeadHandledDict.Clear();
            PKOpponentDict.Clear();
            ClueStatDict.Clear();
            CluesAfterReveal = 0;
            PkBonusBattle = 0;
            ProgressPenalty = 0;
            DeathProgress = 0;
            ProgressHighWater = 0;
            EventsFired.Clear();
            HeroKills.Clear();
            MonsterLand.Clear();
            MonsterFront.Clear();
        }

        public static void AddHeroKill(long pid)
        {
            int v;
            HeroKills[pid] = (HeroKills.TryGetValue(pid, out v) ? v : 0) + 1;
        }

        public static int GetHeroKills(long pid)
        {
            int v;
            return HeroKills.TryGetValue(pid, out v) ? v : 0;
        }

        public static int GetStolenGold(long pid)
        {
            int v;
            return StolenGold.TryGetValue(pid, out v) ? v : 0;
        }

        public static void SetStolenGold(long pid, int v)
        {
            StolenGold[pid] = v;
        }

        public static int GetDamageTaken(long pid)
        {
            int v;
            return DamageTaken.TryGetValue(pid, out v) ? v : 0;
        }

        public static void SetDamageTaken(long pid, int v)
        {
            DamageTaken[pid] = v;
        }

        public static bool DeadHandled(long pid)
        {
            return DeadHandledDict.ContainsKey(pid);
        }

        public static void SetDeadHandled(long pid, bool v)
        {
            DeadHandledDict[pid] = v;
        }

        public static void RemoveDeadHandled(long pid)
        {
            DeadHandledDict.Remove(pid);
        }

        public static long PKOpponent(long pid)
        {
            long v;
            return PKOpponentDict.TryGetValue(pid, out v) ? v : 0L;
        }

        public static void SetPKOpponent(long pid, long other)
        {
            PKOpponentDict[pid] = other;
        }

        public static int ClueStatApplied(long pid)
        {
            int v;
            return ClueStatDict.TryGetValue(pid, out v) ? v : 0;
        }

        public static void SetClueStatApplied(long pid, int v)
        {
            ClueStatDict[pid] = v;
        }

        public static int GetCd(long pid, int skillId)
        {
            int v;
            return SkillCd.TryGetValue(pid + "_" + skillId, out v) ? v : 0;
        }

        public static void SetCd(long pid, int skillId, int cd)
        {
            SkillCd[pid + "_" + skillId] = cd;
        }

        public static void TickCd()
        {
            List<string> keys = new List<string>(SkillCd.Keys);
            foreach (string k in keys)
                if (SkillCd[k] > 0) SkillCd[k] = SkillCd[k] - 1;
        }
    }
}