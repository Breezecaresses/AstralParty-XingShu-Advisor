using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Tutorial;
using Core.Tutorial.Buff;
using Core.Tutorial.Tools;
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
    // ------------------------------------------------------------------
    // Original Skill_* classes are presentation only (they never compute
    // damage/gold/buff values). We therefore:
    //   1) resolve the numbers locally, the same way the old AI already did;
    //   2) replay the original presentation through the original class
    //      (camera + caster perform + target highlights) in a try/catch.
    // Never route the numeric result through Cause.S=Skill: if the perform
    // asset is missing the original SkillAttrChange would swallow the result.
    // ------------------------------------------------------------------
    public static class PveSkillFx
    {
        // A change marker whose only meaning is "this player took part", used to
        // feed GetChangeAttrPlayerIds() for the original target presentation.
        public static HeroAttrEffect Marker(long playerId)
        {
            return new HeroAttrEffect { PlayerId = playerId };
        }

        public static async UniTask Play(long casterId, int skillId, List<HeroAttrEffect> targets)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                BattlePlayerData caster = PveData.PD(casterId);
                if (glm == null || caster == null || caster.CharacterInst == null) return;
                Skill skill = null;
                try { skill = glm.action.CreateSkillInst(skillId); }
                catch (Exception e) { PveLog.W("[skill-fx] create " + skillId + " EX " + e.Message); }
                if (skill == null)
                {
                    PveLog.W("[skill-fx] no GameLogic.Skill_" + skillId + ", presentation skipped");
                    return;
                }
                // SkillTrigger = camera + caster perform ("敲锣" etc.)
                try { await skill.SkillTrigger(casterId); }
                catch (Exception e) { PveLog.W("[skill-fx] trigger " + skillId + " EX " + e.GetType().Name + " " + e.Message); }
                if (targets == null || targets.Count == 0) return;
                UpdateHeroAttrS2C model = new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Skill, Id = skillId },
                    PlayerId = casterId
                };
                for (int i = 0; i < targets.Count; i++) model.EffectDatas.Add(targets[i]);
                // SkillAttrChange reads the ids from the cached attr list.
                glm.battle.RecordHeroAttr(model.EffectDatas);
                try { await skill.SkillAttrChange(model); }
                catch (Exception e) { PveLog.W("[skill-fx] attrshow " + skillId + " EX " + e.GetType().Name + " " + e.Message); }
                glm.battle.RecordHeroAttr(new RepeatedField<HeroAttrEffect>());
            }
            catch (Exception e)
            {
                PveLog.W("[skill-fx] EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    // ------------------------------------------------------------------
    // Buff insert through the original pipeline (buffManager.AddBuff).
    // party.model.Buff.InitBuffData resolves Core.Tutorial.Buff.BuffData_<id>
    // with Type.GetType, which can never see JxpdPve types, so BuffData would
    // stay null and TutorialBoardBuffManager.OnPKStart/OnPKEnd/OnRoundStart
    // would NRE on the next tick. We therefore inject a plain BuffData (Config
    // from StaticConfigure.Buff) through the private setter first.
    // ------------------------------------------------------------------
    public static class PveBuff
    {
        private static PropertyInfo _buffDataProp;

        public static UniTask Insert(long playerId, int buffId, int progress, int sourceId)
        {
            return Insert(playerId, buffId, progress, sourceId, 0);
        }

        // keepRound: 0 = removed by our own logic; >0 = the original
        // TutorialBoardBuffManager.DealBuffRound counts it down at the buff's
        // own BuffRoundCountType boundary (Action / CurrentAction / nothing).
        public static async UniTask Insert(long playerId, int buffId, int progress, int sourceId, int keepRound)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0)
                {
                    PveLog.W("[buff] skip " + buffId + " for dead/missing " + playerId);
                    return;
                }
                BuffInfoConfigure cfg;
                if (StaticConfigure.Buff.InfoDict.TryGetValue(buffId, out cfg))
                {
                    if (!cfg.IsShow || string.IsNullOrEmpty(cfg.Icon))
                        PveLog.W("[buff] WARN " + buffId + " has IsShow=" + cfg.IsShow + " icon='"
                            + cfg.Icon + "' -> the buff bar cannot draw it (config, not a code bug)");
                }
                Buff b = new Buff
                {
                    UniqueId = UIDGenerator.NextUID(),
                    BuffId = buffId,
                    PlayerId = playerId,
                    Progress = progress,
                    KeepRound = keepRound,
                    Source = new buff_source { S = buff_source.Types.source.Unknown, Id = sourceId }
                };
                if (!AttachBuffData(b, buffId))
                {
                    PveLog.W("[buff] no BuffData for " + buffId + ", insert skipped (avoid NRE)");
                    return;
                }
                await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.AddBuff(playerId, b);
                PveLog.W("[buff] insert " + buffId + " (progress=" + progress + " keep=" + keepRound
                    + " icon=" + (cfg == null ? "?" : cfg.Icon) + ") -> " + playerId);
            }
            catch (Exception e)
            {
                PveLog.W("[buff] insert " + buffId + " EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // Removes every stack of buffId and pushes the original Delete effect so the
        // buff bar icon disappears together with the local number.
        public static async UniTask Remove(long playerId, int buffId, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.player.serverPlayer == null) return;
                MapField<long, Buff> buffs = pd.player.serverPlayer.Hero.Buffs;
                List<Buff> remove = new List<Buff>();
                foreach (KeyValuePair<long, Buff> kv in buffs)
                    if (kv.Value != null && kv.Value.BuffId == buffId) remove.Add(kv.Value);
                for (int i = 0; i < remove.Count; i++)
                {
                    Buff b = remove[i];
                    if (!buffs.Remove(b.UniqueId)) continue;
                    TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                    await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                    {
                        Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                        PlayerId = playerId,
                        EffectDatas =
                        {
                            new HeroAttrEffect
                            {
                                PlayerId = playerId,
                                Buff = new HeroBuffChangeS2C
                                {
                                    PlayerId = playerId,
                                    Buff = b,
                                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                                }
                            }
                        }
                    });
                    PveLog.W("[buff] remove " + buffId + " from " + playerId + " (" + why + ")");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[buff] remove " + buffId + " EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // Changes Progress (layer count) of an existing buff and pushes the original
        // Update effect so the buff bar count follows.
        public static async UniTask<bool> UpdateProgress(long playerId, int buffId, int progress)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.player.serverPlayer == null) return false;
                MapField<long, Buff> buffs = pd.player.serverPlayer.Hero.Buffs;
                Buff b = null;
                foreach (KeyValuePair<long, Buff> kv in buffs)
                    if (kv.Value != null && kv.Value.BuffId == buffId) { b = kv.Value; break; }
                if (b == null) return false;
                b.Progress = Mathf.Max(0, progress);
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                    PlayerId = playerId,
                    EffectDatas =
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = playerId,
                            Buff = new HeroBuffChangeS2C
                            {
                                PlayerId = playerId,
                                Buff = b,
                                Op = HeroBuffChangeS2C.Types.Oper.Update
                            }
                        }
                    }
                });
                PveLog.W("[buff] update " + buffId + " progress=" + b.Progress + " -> " + playerId);
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[buff] update " + buffId + " EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        // Same as Insert, but returns the inserted Buff (for timed/removal modules) and
        // lets the caller attach an OnRemove module before the buff enters the hero.
        public static async UniTask<Buff> InsertGet(long playerId, int buffId, int progress, int sourceId, int keepRound, BaseBuffModule onRemove)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0)
                {
                    PveLog.W("[buff] skip " + buffId + " for dead/missing " + playerId);
                    return null;
                }
                BuffInfoConfigure cfg;
                if (StaticConfigure.Buff.InfoDict.TryGetValue(buffId, out cfg))
                {
                    if (!cfg.IsShow || string.IsNullOrEmpty(cfg.Icon))
                        PveLog.W("[buff] WARN " + buffId + " has IsShow=" + cfg.IsShow + " icon='"
                            + cfg.Icon + "' -> the buff bar cannot draw it (config, not a code bug)");
                }
                Buff b = new Buff
                {
                    UniqueId = UIDGenerator.NextUID(),
                    BuffId = buffId,
                    PlayerId = playerId,
                    Progress = progress,
                    KeepRound = keepRound,
                    Source = new buff_source { S = buff_source.Types.source.Unknown, Id = sourceId }
                };
                if (!AttachBuffData(b, buffId)) return null;
                if (onRemove != null) b.BuffData.OnRemove = onRemove;
                await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.AddBuff(playerId, b);
                PveLog.W("[buff] insert " + buffId + " (progress=" + progress + " keep=" + keepRound
                    + " icon=" + (cfg == null ? "?" : cfg.Icon) + ") -> " + playerId
                    + " uid=" + b.UniqueId);
                return b;
            }
            catch (Exception e)
            {
                PveLog.W("[buff] insert-get " + buffId + " EX " + e.GetType().Name + " " + e.Message);
                return null;
            }
        }

        // Remove one exact buff by UniqueId, firing its OnRemove module (attribute rollback)
        // and pushing the vanilla Delete buff event.
        public static async UniTask<bool> RemoveByUid(long playerId, long uid, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.player.serverPlayer == null || pd.player.serverPlayer.Hero == null) return false;
                MapField<long, Buff> buffs = pd.player.serverPlayer.Hero.Buffs;
                Buff b;
                if (!buffs.TryGetValue(uid, out b) || b == null) return false;
                buffs.Remove(uid);
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                    PlayerId = playerId,
                    EffectDatas =
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = playerId,
                            Buff = new HeroBuffChangeS2C
                            {
                                PlayerId = playerId,
                                Buff = b,
                                Op = HeroBuffChangeS2C.Types.Oper.Delete
                            }
                        }
                    }
                });
                if (b.BuffData != null && b.BuffData.OnRemove != null)
                    await b.BuffData.OnRemove.Apply(b);
                PveLog.W("[buff] remove-by-uid " + b.BuffId + " uid=" + uid + " from " + playerId + " (" + why + ")");
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[buff] remove-by-uid EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        private static bool AttachBuffData(Buff b, int buffId)
        {
            try
            {
                if (!StaticConfigure.Buff.InfoDict.ContainsKey(buffId))
                {
                    PveLog.W("[buff] " + buffId + " not in Buff table");
                    return false;
                }
                BuffData bd = new BuffData();
                bd.Initialize(buffId);
                if (bd.Config == null) return false;
                if (_buffDataProp == null)
                    _buffDataProp = typeof(Buff).GetProperty("BuffData", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo setter = _buffDataProp != null ? _buffDataProp.GetSetMethod(true) : null;
                if (setter == null)
                {
                    PveLog.W("[buff] Buff.BuffData has no private setter");
                    return false;
                }
                setter.Invoke(b, new object[] { bd });
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[buff] attach BuffData " + buffId + " EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        // Icon/count effect for the clue stack (buff 10013). Same numeric path as
        // PveData.AddClue (direct property write) but with the original effect data
        // so the icon and the "clue consumed" presentation stay the originals.
        public static async UniTask PushClue(long playerId, int oldValue, int newValue, int sourceId)
        {
            try
            {
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = sourceId },
                    PlayerId = playerId,
                    EffectDatas =
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = playerId,
                            CrimeNum = new HeroCrimeNumChangeS2C
                            {
                                PlayerId = playerId,
                                ChangeNum = newValue - oldValue,
                                OriNum = oldValue,
                                CurrNum = newValue
                            }
                        }
                    }
                });
            }
            catch (Exception e) { PveLog.W("[clue] s2c EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // Fake mission whose only job is to receive TutorialBoardManager.DispatchDeadEvent.
    // TutorialBoardMissionManager.DealDeadEvent already loops every IKillMonsterMission
    // in _mapMissions, so this gives a death hook without touching the original DLL.
    public class PveDeadHookMission : BaseMapMission, IKillMonsterMission
    {
        public override UniTask TryActiveMapMission() { return UniTask.CompletedTask; }

        public UniTask TryUpdateKillMonsterProgress(long playerId)
        {
            PveMonsterHooks.OnDeadSignal(playerId, "dead event");
            return UniTask.CompletedTask;
        }
    }

    // ------------------------------------------------------------------
    // 82016 monster hook layer (encounters / death passives / revive / reveal)
    // ------------------------------------------------------------------
    public static class PveMonsterHooks
    {
        // key inside TutorialBoardMissionManager._mapMissions; must not collide with
        // 321100/321110/321120/321130.
        public const int DeadHookId = 820160;

        private static bool _installed;
        private static readonly HashSet<long> _processing = new HashSet<long>();

        private static readonly Action<long> DeadListener = pid => OnDeadSignal(pid, "deadDeal signal");
        private static readonly Action<HeroHpChangeS2C, bool> HpListener = OnHpChanged;

        // ---------------- install / uninstall ----------------

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.battle == null || glm.battle.signal == null) return;
                // Primary hook is the injected mission (fires inside
                // TutorialBoardManager.DispatchDeadEvent, right after HP hits 0).
                // deadDeal is the original "death演出 finished" signal and is kept as a
                // backup in case the mission injection did not survive.
                glm.battle.signal.deadDeal.AddListener(DeadListener);
                glm.battle.signal.playerHpChange.AddListener(HpListener);
                PveLog.W("[hooks] installed monster hooks (deadDeal + playerHpChange)");
            }
            catch (Exception e) { PveLog.W("[hooks] install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.battle == null || glm.battle.signal == null) return;
                glm.battle.signal.deadDeal.RemoveListener(DeadListener);
                glm.battle.signal.playerHpChange.RemoveListener(HpListener);
            }
            catch (Exception e) { PveLog.W("[hooks] uninstall EX " + e.GetType().Name + " " + e.Message); }
            _installed = false;
        }

        // 106812 "累计受 5 伤后取消限制": every HP loss taken by a monster counts.
        private static void OnHpChanged(HeroHpChangeS2C hp, bool isFight)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(hp.PlayerId);
                if (pd == null || pd.Property == null) return;
                if (pd.characterType != CharacterType.Monster) return;
                int loss = -hp.RealChangeHp;
                if (loss <= 0) return;
                int old = PveData.DamageTaken(pd.player.Id);
                PveWorld.SetDamageTaken(pd.player.Id, old + loss);
                if (pd.player.Hero.HeroId == 1068)
                {
                    PveLog.W("[passive] 106812 看守累计受伤 " + (old + loss) + "/5");
                    // Cross the 5-damage threshold once -> attach 10681202 (official behaviour:
                    // absent at birth, appears after cumulative 5 damage).
                    if (old < 5 && old + loss >= 5)
                        PveBuff.Insert(pd.player.Id, 10681202, 1, 106812).Forget();
                }
            }
            catch (Exception e) { PveLog.W("[hooks] hp EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- encounter (monster walks onto a hero) ----------------

        // Returns true when the original PK should still start.
        public static async UniTask<bool> OnEncounter(long monsterPid, long targetPid, int mid)
        {
            BattlePlayerData monster = PveData.PD(monsterPid);
            BattlePlayerData target = PveData.PD(targetPid);
            if (monster == null || target == null) return false;
            PveWorld.SetPKOpponent(monsterPid, targetPid);
            PveWorld.SetPKOpponent(targetPid, monsterPid);

            // 10301 铁处女: 无法被挑战（buff 1030101, 1轮）
            if (PveSkillExtra.IsChallengeImmune(targetPid))
            {
                PveLog.W("[encounter] " + mid + " cannot challenge " + targetPid + " (10301 铁处女)");
                return false;
            }

            if (target.characterType != CharacterType.Hero)
            {
                PveLog.W("[encounter] " + mid + " target " + targetPid + " is not a hero, PK only");
                return true;
            }

            switch (mid)
            {
                case 1001:
                    // 100111 偷窃: original TutorialMonster_1001 steals min(4, gold) and
                    // never opens a PK (cs/Core.Tutorial/TutorialMonster_1001.cs:17-43).
                    await StealGold(monsterPid, targetPid, 4, 100111);
                    PveLog.W("[passive] 100111 小偷 steals, no PK (original tutorial behaviour)");
                    return false;
                case 1070:
                    // 107011 盗亦有道: steal 4 on passing, cumulative for the movement bonus,
                    // no PK (mechanism 10704: 不会主动攻击).
                    int stolen = await StealGold(monsterPid, targetPid, 4, 107011);
                    if (stolen > 0)
                    {
                        int total = PveData.StolenGold(monsterPid) + stolen;
                        PveData.SetStolenGold(monsterPid, total);
                        PveLog.W("[passive] 107011 stole " + stolen + " (total " + total + "), no PK");
                    }
                    return false;
                case 1069:
                    // 106911: challenging a clue holder steals 1 stack for itself.
                    if (PveData.Clue(targetPid) > 0)
                    {
                        await PveData.AddClue(targetPid, -1, "106911 罪恶渴求 steal", 106911);
                        await PveData.AddClue(monsterPid, 1, "106911 罪恶渴求 gain", 106911);
                        await SyncClueStats(monsterPid, mid);
                        PveLog.W("[passive] 106911 stole 1 clue from " + targetPid);
                    }
                    return true;
                case 1067:
                    // 106712 罪人审判: only challenge clue holders until revealed.
                    if (!PveWorld.Revealed && PveData.Clue(targetPid) <= 0)
                    {
                        PveLog.W("[passive] 106712 典狱长 ignores " + targetPid + " (no clue, not revealed)");
                        return false;
                    }
                    return true;
                case 1068:
                    // 106812 罪人搜寻: clue holders, or after 5 damage taken, or revealed.
                    if (!PveWorld.Revealed && PveData.Clue(targetPid) <= 0
                        && PveData.DamageTaken(monsterPid) < 5)
                    {
                        PveLog.W("[passive] 106812 看守 ignores " + targetPid + " (no clue, taken="
                            + PveData.DamageTaken(monsterPid) + ")");
                        return false;
                    }
                    return true;
                default:
                    return true;
            }
        }

        // Mirrors cs/Core.Tutorial/TutorialMonster_1001.cs:17-43 (two gold updates).
        private static async UniTask<int> StealGold(long thiefPid, long victimPid, int max, int causeId)
        {
            BattlePlayerData victim = PveData.PD(victimPid);
            if (victim == null || victim.Property == null) return 0;
            int gold = Mathf.Min(max, victim.Property.gold.Value);
            if (gold <= 0)
            {
                PveLog.W("[passive] " + causeId + " victim " + victimPid + " has no gold");
                return 0;
            }
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            CauseOrigin cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = causeId };
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = cause,
                PlayerId = victimPid,
                EffectDatas = { cm.GetGoldUpdate(victimPid, -gold) }
            });
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = cause,
                PlayerId = thiefPid,
                EffectDatas = { cm.GetGoldUpdate(thiefPid, gold) }
            });
            return gold;
        }

        // ---------------- death passives ----------------

        public static void OnDeadSignal(long playerId, string from)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                if (pd.characterType != CharacterType.Monster) return;
                if (pd.Property.HP.Value > 0) return;              // already revived
                if (PveWorld.DeadHandled(playerId)) return;
                if (!_processing.Add(playerId)) return;
                PveWorld.SetDeadHandled(playerId, true);
                int mid = pd.player.Hero.HeroId;
                long killer = ResolveKiller(playerId);
                BattlePlayerData killerPd = PveData.PD(killer);
                if (killerPd != null && killerPd.characterType == CharacterType.Hero)
                {
                    PveWorld.AddHeroKill(killer);
                    // 10912 回收利用: kill -> active skill cd -2
                    PvePlayerPassives.OnMonsterKilled(killer);
                }
                // 11402 虚弱印记: any defeat of the marked monster gives 蓝海晴 +3 gold.
                try { PvePlayerSkills.Handle11402Kill(playerId, "monster death " + from).Forget(); }
                catch (Exception e) { PveLog.W("[hero-skill] 11402 kill hook EX " + e.Message); }
                PveLog.W("[dead] monster " + mid + " pid=" + playerId + " killer=" + killer + " (" + from + ")");
                HandleDeath(playerId, mid, killer).Forget();
            }
            catch (Exception e) { PveLog.W("[dead] EX " + e.GetType().Name + " " + e.Message); }
        }

        private static async UniTask HandleDeath(long pid, int mid, long killer)
        {
            try
            {
                // Global clue missions advance on the kill itself (1001 典狱长 x3 /
                // 1002 看守 x1), even when the monster revives afterwards.
                await PveClues.OnKillMonster(mid);

                switch (mid)
                {
                    case 1001:
                        // Gold is moved by the original DropGold in TutorialLogic:789-798,
                        // and the stolen coins live on the thief, so nothing to add here.
                        PveLog.W("[passive] 100111 小偷被击倒：赃款走原版 DropGold，不再补发");
                        break;

                    case 1023: // 102311 热茶饮品: killer heals 2
                        if (AliveHero(killer)) await Heal(killer, 2, 102311, "102311 热茶饮品");
                        break;

                    case 1024: // 102411 变质的饮品: killer draws 1 card (3002 代理院长 immune)
                        await GiveDeathCard(killer);
                        break;

                    case 1067: // 106711 无限备用躯体
                        if (AliveHero(killer)) await PveData.AddClue(killer, 1, "106711 击倒者 +1 罪证", 106711);
                        if (!PveWorld.Revealed)
                        {
                            await ReviveSame(pid, 1, 1, 1, "106711 无限备用躯体");
                        }
                        else
                        {
                            PveLog.W("[passive] 106711 revive disabled after reveal");
                        }
                        break;

                    case 1068: // 106811 不死之躯
                        if (AliveHero(killer)) await PveData.AddClue(killer, 1, "106811 击倒者 +1 罪证", 106811);
                        // Official text: "收集2个线索后不再复活" -> global ClueNum, not the
                        // killer's personal crime stack. 106713 reveal also stops it.
                        if (!PveWorld.Revealed && PveClues.Completed < 2)
                        {
                            ScheduleRevive(pid, 1068);
                        }
                        else
                        {
                            PveLog.W("[passive] 106811 revive disabled (revealed=" + PveWorld.Revealed
                                + " clueNum=" + PveClues.Completed + "/5)");
                        }
                        break;

                    case 1069: // 106912 原罪茶饮: hand every clue stack to the killer
                    {
                        int c = PveData.Clue(pid);
                        if (c > 0)
                        {
                            PveData.SetClueRaw(pid, 0);
                            if (AliveHero(killer)) await PveData.AddClue(killer, c, "106912 原罪茶饮 transfer", 106912);
                            PveLog.W("[passive] 106912 transferred " + c + " clue(s) to " + killer);
                        }
                        break;
                    }

                    case 1070: // 107011 盗亦有道: only the extra payout, DropGold already paid
                    {
                        int stolen = PveData.StolenGold(pid);
                        if (stolen == 0 || stolen >= 12)
                        {
                            if (AliveHero(killer))
                            {
                                await PveData.AddGold(killer, 6, "107011 盗亦有道 extra 6", 107011);
                                PveLog.W("[passive] 107011 extra +6 to " + killer + " (stolen=" + stolen + ")");
                            }
                        }
                        PveData.SetStolenGold(pid, 0);
                        break;
                    }

                    default:
                        break;
                }

                // 82016 clear rule: 1067 典狱长 is the boss. 106711 revives it while the
                // real culprit is not revealed, so only a death with Revealed=true is final.
                // This mirrors the original DispatchDeadEvent boss branch (Tutorial1002)
                // without inheriting the tutorial-only manager type.
                if (mid == 1067 && PveWorld.Revealed)
                {
                    BattlePlayerData after = PveData.PD(pid);
                    if (after != null && after.Property.HP.Value <= 0)
                    {
                        PveLog.W("[win] boss 1067 final death after reveal -> SUCCESS");
                        if (PveManager.Current != null) PveManager.Current.FinishGame(true).Forget();
                    }
                }
            }
            catch (Exception e)
            {
                PveLog.W("[dead] handle " + mid + " EX " + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                _processing.Remove(pid);
            }
        }

        private static async UniTask GiveDeathCard(long killer)
        {
            if (!AliveHero(killer)) return;
            BattlePlayerData pd = PveData.PD(killer);
            if (pd.player.Hero.HeroId == 3002)
            {
                PveLog.W("[passive] 102411 代理院长(3002) absorbs the teapot, no card");
                return;
            }
            List<HandCardData> drawn = null;
            try { drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1); }
            catch (Exception e) { PveLog.W("[passive] 102411 draw EX " + e.Message); }
            if (drawn == null || drawn.Count == 0)
            {
                PveLog.W("[passive] 102411 card pool empty, fallback to 21002");
                await PveData.GiveCard(killer, 21002, "102411 变质的饮品", 102411);
                return;
            }
            pd.cardContainer._HandCards.Add(drawn[0]);
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 102411 },
                PlayerId = killer,
                EffectDatas = { cm.GetCardUpdate(killer, pd.cardContainer._CardInfos) }
            });
            PveLog.W("[passive] 102411 killer " + killer + " got card " + drawn[0].CardId);
        }

        private static async UniTask Heal(long pid, int n, int causeId, string why)
        {
            await PveData.Heal(pid, n, why, causeId);
        }

        // ---------------- revive ----------------

        public static void ScheduleRevive(long pid, int mid)
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
            int round = room == null ? 0 : room.Round;
            BattlePlayerData pd = PveData.PD(pid);
            int land = -1;
            if (pd != null && pd.CharacterInst != null && pd.CharacterInst.standLand != null)
                land = pd.CharacterInst.standLand.Id;
            if (land < 0)
            {
                int tracked;
                if (PveWorld.MonsterLand.TryGetValue(pid, out tracked)) land = tracked;
            }
            PveWorld.Revives.Add(new PveWorld.ReviveEntry
            {
                PlayerId = pid,
                MonsterId = mid,
                LandId = land,
                Round = round + 2,
                Killer = 0
            });
            PveLog.W("[passive] " + mid + " will revive in 2 rounds (round " + (round + 2) + ") at land " + land);
        }

        public static async UniTask ProcessRevives(int round)
        {
            if (PveWorld.Revives.Count == 0) return;
            List<PveWorld.ReviveEntry> due = new List<PveWorld.ReviveEntry>();
            foreach (PveWorld.ReviveEntry e in PveWorld.Revives)
                if (round >= e.Round) due.Add(e);
            foreach (PveWorld.ReviveEntry e in due)
            {
                PveWorld.Revives.Remove(e);
                // 106811: "collect 2 clues -> no more revive"; reveal also ends it.
                if (e.MonsterId == 1068 && (PveWorld.Revealed || PveClues.Completed >= 2))
                {
                    PveLog.W("[revive] 106811 pending revive cancelled (revealed=" + PveWorld.Revealed
                        + " clueNum=" + PveClues.Completed + "/5)");
                    continue;
                }
                BattlePlayerData pd = PveData.PD(e.PlayerId);
                if (pd == null)
                {
                    // Instance gone (scene reload) -> exact-land respawn of the same monster.
                    if (PveManager.Current != null) await PveManager.Current.SpawnMonsterAt(e.MonsterId, e.LandId,
                        PveBoard82016.NeighborOrSelf(e.LandId), "106811 lost-instance respawn");
                    PveLog.W("[passive] 106811 instance lost, respawned " + e.MonsterId + " at land " + e.LandId);
                    continue;
                }
                if (pd.Property.HP.Value > 0) continue;

                if (e.MonsterId == 1068)
                {
                    await ReviveNewEntity(e, pd, round);
                    continue;
                }
                // Only 1068 schedules a delayed revive in 82016 (1067 revives immediately).
                // Anything else is logged and not silently revived with invented stats.
                PveLog.W("[revive] unsupported scheduled revive monster=" + e.MonsterId
                    + " pid=" + e.PlayerId + " (not performed)");
            }
        }

        // 1068 106811: official replay 43765 -> 50855, same land/front, maxHP 23 -> 25,
        // full HP, new entity id. Old entity is removed from PlayerDatas/room lists and
        // disposed; a fresh monster is spawned at the same land and front.
        private static async UniTask ReviveNewEntity(PveWorld.ReviveEntry e, BattlePlayerData old, int round)
        {
            long oldPid = e.PlayerId;
            int land = e.LandId;
            int tracked;
            if (PveWorld.MonsterLand.TryGetValue(oldPid, out tracked)) land = tracked;
            if (old.CharacterInst != null && old.CharacterInst.standLand != null)
                land = old.CharacterInst.standLand.Id;
            int front = 0;
            if (!PveWorld.MonsterFront.TryGetValue(oldPid, out front)) front = 0;
            try
            {
                if (front == 0 && old.player != null && old.player.FrontIds != null && old.player.FrontIds.Count > 0)
                    front = old.player.FrontIds[0];
            }
            catch { }
            if (front == 0) front = PveBoard82016.NeighborOrSelf(land);
            int oldMax = old.Property != null ? old.Property.maxHP : 0;
            int oldDamage = PveData.DamageTaken(oldPid);
            int oldIndex = old.player != null && old.player.Hero != null ? old.player.Hero.MonsterIndex : -1;
            PveLog.W("[revive] 106811 NEW entity: old pid=" + oldPid + " idx=" + oldIndex
                + " max=" + oldMax + " dmgTaken=" + oldDamage + " land=" + land + " front=" + front
                + " (official entity id changes)");

            RemoveMonsterEntity(old, oldPid, "106811 new-entity revive");

            if (PveManager.Current == null)
            {
                PveLog.W("[revive] ERROR PveManager missing, cannot spawn the new 1068 entity");
                return;
            }
            await PveManager.Current.SpawnMonsterAt(e.MonsterId, land, front, "106811 new entity round " + round);
            long newPid = PveManager.Current.LastSpawnedId;
            BattlePlayerData fresh = PveData.PD(newPid);
            if (fresh == null || fresh.Property == null)
            {
                PveLog.W("[revive] ERROR new 1068 entity " + newPid + " not found after spawn");
                return;
            }
            // Official D3 replay: 1068 maxHP 23 (base) -> 25 after the 1st revive, and each
            // later revive keeps growing by +2 (2nd revive -> 27). The freshly spawned entity
            // is always rebuilt from the CONFIG BASE max (23), so passing a flat "+2" would
            // leave every revive at 25 and drop the cumulative growth. Derive the delta from
            // the old entity's max instead: newMax = oldMax + 2, full heal.
            int freshBaseMax = fresh.Property.maxHP;
            int addMax = oldMax + 2 - freshBaseMax;
            if (addMax < 2) addMax = 2;
            await PveData.AddMaxHpHeal(newPid, addMax, "106811 new entity maxHP+" + addMax
                + " (oldMax " + oldMax + " + 2 - freshBase " + freshBaseMax + ")");
            // Carry the persistent 10681101/10681201 buffs onto the new entity.
            PveBuff.Insert(newPid, 10681101, 1, 106811).Forget();
            PveBuff.Insert(newPid, 10681201, 1, 106811).Forget();
            // 106812 "cumulative 5 damage -> drop the target restriction" is a persistent
            // state: the official replay's revived entity (50855) still carries 10681202.
            // Re-attach 10681202 ONLY when the old entity had already unlocked it; a
            // partially damaged one (<5) is reset (its cross-revive behaviour is unobserved).
            if (oldDamage >= 5)
                PveBuff.Insert(newPid, 10681202, 1, 106812).Forget();
            PveWorld.SetDamageTaken(newPid, oldDamage >= 5 ? oldDamage : 0);
            PveLog.W("[revive] 106811 new entity pid=" + newPid + " at land " + land + " front " + front
                + " hp=" + fresh.Property.HP.Value + "/" + fresh.Property.maxHP
                + " (old entity id " + oldPid + " retired)");
        }

        // Removes a dead monster entity from every runtime list/dictionary before a new
        // entity takes its place. Disposal mirrors BattleLogic.DeadDeal.
        private static void RemoveMonsterEntity(BattlePlayerData old, long pid, string why)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                glm.battle.PlayerDatas.Remove(old);
                RoomInfo room = glm.room != null ? glm.room.curRoomInfo : null;
                if (room != null)
                {
                    RoomPlayer rp = room.GetPlayerById(pid);
                    if (rp != null)
                    {
                        room.Monsters.Remove(rp);
                        room.RoomActorDict.Remove(pid);
                        try { if (room.info != null) room.info.Monsters.Remove(rp.serverPlayer); } catch { }
                    }
                }
                PveWorld.DeadHandledDict.Remove(pid);
                PveWorld.PKOpponentDict.Remove(pid);
                PveWorld.ClueStatDict.Remove(pid);
                PveWorld.DamageTaken.Remove(pid);
                PveWorld.StolenGold.Remove(pid);
                PveWorld.TrueCulprit.Remove(pid);
                PveWorld.Revives.RemoveAll(x => x != null && x.PlayerId == pid);
                PveWorld.MonsterLand.Remove(pid);
                PveWorld.MonsterFront.Remove(pid);
                old.Dispose();
                PveLog.W("[revive] removed old monster entity pid=" + pid + " (" + why + ")");
            }
            catch (Exception ex) { PveLog.W("[revive] remove entity EX " + ex.GetType().Name + " " + ex.Message); }
        }

        // Keep the same BattlePlayerData (standLand, clue stacks, accumulated stats)
        // and raise max HP instead of spawning a new instance.
        public static async UniTask ReviveSame(long pid, int addMax, int addAtk, int addDef, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null)
                {
                    PveLog.W("[revive] no data for " + pid + " (" + why + ")");
                    return;
                }
                int oldHp = pd.Property.HP.Value;
                int oldMax = pd.Property.maxHP;
                int newMax = oldMax + Mathf.Max(0, addMax);
                int newHp = newMax;                     // revive to full of the new max
                // The original BattleLogic.DeadDeal disposes the monster character (and sets
                // CharacterInst=null) after the death animation, which runs BEFORE this
                // death hook. Recreate the same entity at its last known land so the revive
                // is visible and the monster can act again (1067 keeps the same entity id).
                if (pd.CharacterInst == null) RecreateMonsterCharacter(pd, why);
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
                            Hp = new HeroHpChangeS2C
                            {
                                PlayerId = pid,
                                ChangeHp = newHp - oldHp,
                                OriHp = oldHp,
                                CurrHp = newHp,
                                RealChangeHp = newHp - oldHp,
                                MaxHp = newMax
                            }
                        }
                    }
                });
                if (addAtk != 0 || addDef != 0)
                    await PveData.AddAttr(pid, addAtk, addDef, "revive bonus (" + why + ")");
                PveWorld.RemoveDeadHandled(pid);
                BattlePlayerData after = PveData.PD(pid);
                PveLog.W("[revive] " + pid + " " + why + " -> hp="
                    + (after != null ? after.Property.HP.Value + "/" + after.Property.maxHP : "?"));
            }
            catch (Exception e)
            {
                PveLog.W("[revive] " + pid + " EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // Re-instantiates a monster character that BattleLogic.DeadDeal disposed on death.
        // Same Player/BattlePlayerData (same entity id); only the visual/CharacterInst is
        // recreated from the tracked land/front.
        private static void RecreateMonsterCharacter(BattlePlayerData pd, string why)
        {
            try
            {
                if (pd == null || pd.player == null) return;
                int land;
                int front;
                if (!PveWorld.MonsterLand.TryGetValue(pd.player.Id, out land) || land < 0)
                    land = pd.player.NodeId;
                if (!PveWorld.MonsterFront.TryGetValue(pd.player.Id, out front) || front == 0)
                    front = PveBoard82016.NeighborOrSelf(land);
                if (SimpleSingletonProvider<LandManager>.inst.GetLandById(land) == null)
                {
                    PveLog.W("[revive] cannot recreate " + pd.player.Id + ": land " + land + " missing");
                    return;
                }
                pd.player.NodeId = land;
                pd.player.FrontIds.Clear();
                pd.player.FrontIds.Add(front);
                pd.InitCharacter(false);
                PveLog.W("[revive] re-instantiated disposed monster character pid=" + pd.player.Id
                    + " at land " + land + " front " + front + " (" + why + ")");
            }
            catch (Exception e)
            {
                PveLog.W("[revive] recreate character EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // ---------------- 106911 stacked stats ----------------

        public static async UniTask OnMonsterSpawned(long pid, int mid)
        {
            try
            {
                PveWorld.RemoveDeadHandled(pid);
                if (mid == 1069) await SyncClueStats(pid, mid);
                // 10681202 is NOT attached at birth. Official replay: a fresh 1068 is born
                // with only 10681101/10681201; 10681202 appears only after it has taken a
                // cumulative 5 damage (frame30->31). It is therefore inserted by
                // OnHpChanged when the 1068 crosses 5 damage, and re-attached on revive
                // (in ReviveNewEntity) only when the old entity had already unlocked it.
            }
            catch (Exception e) { PveLog.W("[spawn] hook EX " + e.GetType().Name + " " + e.Message); }
        }

        // 106911: every clue stack on the monster is +1 ATK / +1 DEF (permanent).
        // Stored as "already applied", so repeated calls only send the delta.
        public static async UniTask SyncClueStats(long pid, int mid)
        {
            if (mid != 1069) return;
            int want = PveData.Clue(pid);
            int applied = PveWorld.ClueStatApplied(pid);
            int delta = want - applied;
            if (delta == 0) return;
            await PveData.AddAttr(pid, delta, delta, "106911 罪恶渴求 clue=" + want);
            PveWorld.SetClueStatApplied(pid, want);
        }

        // ---------------- PK outcome helpers ----------------

        // The defender of the current PK is the one that can die, so the killer is
        // fight.battleFightData.attackerInfo. The local encounter record is only a
        // fallback (e.g. damage applied outside the PK chain).
        public static long ResolveKiller(long deadPid)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                BattleFightData bfd = fight != null ? fight.battleFightData : null;
                if (bfd != null && bfd.defenderInfo != null && bfd.attackerInfo != null
                    && bfd.defenderInfo.PlayerId == deadPid)
                    return bfd.attackerInfo.PlayerId;
            }
            catch (Exception e) { PveLog.W("[pk] killer EX " + e.Message); }
            return PveWorld.PKOpponent(deadPid);
        }

        // 106712 / 106812: +1 attack per clue stack on the target, applied to the
        // PK-scoped BattleRole (never to the board Property, so nothing leaks to
        // later rounds). Called from PveManager.GetPKAttackPoint.
        public static void BeforePKAttackPoint(long attackerId, long defenderId)
        {
            try
            {
                BattlePlayerData a = PveData.PD(attackerId);
                if (a == null || a.characterType != CharacterType.Monster) return;
                int mid = a.player.Hero.HeroId;
                if (mid != 1067 && mid != 1068) return;
                int clue = PveData.Clue(defenderId);
                if (clue <= 0) return;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                BattleFightData bfd = fight != null ? fight.battleFightData : null;
                if (bfd == null || bfd.attackerInfo == null) return;
                if (bfd.attackerInfo.PlayerId != attackerId) return;
                if (PveWorld.PkBonusBattle == bfd.battleId) return;   // once per PK
                PveWorld.PkBonusBattle = bfd.battleId;
                int bonus = clue;
                int before = bfd.attackerInfo.Atk;
                try { bfd.TutorialUpdatePKAtk(attackerId, bonus); }
                catch (Exception e) { PveLog.W("[pk] TutorialUpdatePKAtk EX " + e.Message); }
                if (bfd.attackerInfo.Atk == before)
                {
                    // TutorialUpdatePKAtk is a no-op unless room.MapType==10 and the
                    // attacker matches; fall back to the PK role directly (never to the
                    // board Property).
                    bfd.attackerInfo.Atk += bonus;
                    bfd.attackerInfo.MaxAtk += bonus;
                    bfd.attackerInfo.MinAtk += bonus;
                    bfd.attackerInfo.InitAtk += bonus;
                }
                PveLog.W("[pk] " + mid + " attack bonus +" + bonus + " (target clue) atk="
                    + bfd.attackerInfo.Atk);
            }
            catch (Exception e)
            {
                PveLog.W("[pk] attack bonus EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // ---------------- reveal (106713 / 106714) ----------------

        public static async UniTask Reveal(string why)
        {
            if (PveWorld.Revealed) return;
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
            int round = room == null ? 0 : room.Round;
            int difficulty = room == null ? 0 : room.Difficulty;
            int clueNum = PveClues.Completed;
            int maxClue = 0;
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            foreach (BattlePlayerData h in heroes) maxClue = Mathf.Max(maxClue, PveData.Clue(h.player.Id));
            // 106713: reveal when round>=8 OR 4 global clues collected. Personal crime
            // stacks never trigger the reveal.
            if (round < 8 && clueNum < 4) return;

            PveWorld.Revealed = true;
            PveWorld.CluesAfterReveal = 0;
            PveLog.W("=== 106713 REVEAL (round=" + round + " clueNum=" + clueNum + "/5 maxCrime=" + maxClue
                + " difficulty=" + difficulty + " why=" + why + ") ===");

            // 10671302 真凶: atk+2 / move+2 / cards+1 / damage taken+2
            foreach (BattlePlayerData h in heroes)
            {
                if (PveData.PD(h.player.Id) == null) continue;
                if (maxClue <= 0 || PveData.Clue(h.player.Id) != maxClue) continue;
                PveWorld.TrueCulprit[h.player.Id] = true;
                await PveData.AddAttr(h.player.Id, 2, 0, "10671302 真凶 atk+2");
                await AddCardUseMax(h.player.Id, 1);
                ApplyExtraDamageTaken(h.player.Id, 2);
                PveBuff.Insert(h.player.Id, 10671302, 1, 10671302).Forget();
                PveLog.W("[106713] true culprit " + h.player.Id + " (clue=" + maxClue
                    + ") got 10671302: atk+2 move+2 cards+1 dmgTaken+2");
            }

            BattlePlayerData boss = PveData.PD(PveWorld.BossId);
            if (boss != null && boss.Property.HP.Value > 0)
            {
                // difficulty 0/1 -> 106713 (+220), 2/3 -> 106714 (+256)
                int addMax = difficulty >= 2 ? 256 : 220;
                await PveData.AddMaxHpHeal(PveWorld.BossId, addMax, "106713/106714 max hp +" + addMax);
                await PveData.AddAttr(PveWorld.BossId, 3, 10, "106713 boss atk+3 def+10");
                // 106713: for every clue already collected, 20 damage / DEF-2 / move-1.
                await ApplyCluePenalty(clueNum, "clues collected before reveal");
                // 10671301: original handler plays BGM 177 + the full screen clue tip.
                PveBuff.Insert(PveWorld.BossId, 10671301, 1, 106713).Forget();
                // 10671303: boss second-stage presentation buff (Buff -> Effect 106703).
                PveBuff.Insert(PveWorld.BossId, 10671303, 1, 106713).Forget();
                PveLog.W("[106713] boss stats hp=" + boss.Property.HP.Value + "/" + boss.Property.maxHP
                    + " atk=" + boss.Property.ATK.Value + " def=" + boss.Property.DEF.Value
                    + " (using " + (difficulty >= 2 ? 106714 : 106713) + ")");
            }
            else
            {
                PveLog.W("[106713] boss not alive at reveal, only culprit buffs applied");
            }
        }

        // 106713: each collected clue deals 20 damage to the jailer, DEF-2 and move-1.
        // Move is applied at the boss turn start as base +5 minus total clues. Called
        // once for the clues already collected at reveal, then once per new clue.
        public static async UniTask ApplyCluePenalty(int count, string why)
        {
            if (count <= 0 || PveWorld.BossId == 0) return;
            PveWorld.CluesAfterReveal += count;
            await PveData.Damage(PveWorld.BossId, 20 * count, "106713 clue penalty x" + count);
            await PveData.AddAttr(PveWorld.BossId, 0, -2 * count, "106713 clue penalty x" + count);
            PveLog.W("[106713] clue penalty " + count + " (" + why + "): dmg " + (20 * count)
                + ", def -" + (2 * count) + ", move -" + count
                + " (applied at boss turn start, total clues=" + PveClues.Completed + ")");
        }

        private static async UniTask AddCardUseMax(long pid, int delta)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null) return;
                int oldMax = pd.Property.CardMaxVailUseCount.Value;
                int used = Mathf.Max(0, oldMax - pd.Property.cardUseTimes.Value);
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 10671302 },
                    PlayerId = pid,
                    EffectDatas =
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = pid,
                            UseCardNum = new HeroUseCardNumChangeS2C
                            {
                                PlayerId = pid,
                                UseCardNum = used,
                                UseCardMaxNum = oldMax + delta
                            }
                        }
                    }
                });
                PveLog.W("[10671302] " + pid + " card max " + oldMax + " -> " + (oldMax + delta));
            }
            catch (Exception e) { PveLog.W("[10671302] cards EX " + e.GetType().Name + " " + e.Message); }
        }

        // 10671302 "受伤+2": OnHitExtraDamage is stored as a negative delta and is
        // added by TutorialBoardCharacterManager.GetHpUpdate on every loss.
        private static void ApplyExtraDamageTaken(long pid, int n)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null) return;
                pd.Property.OnHitExtraDamageChange(-Mathf.Abs(n));
                PveLog.W("[10671302] " + pid + " damage taken +" + Mathf.Abs(n)
                    + " (OnHitExtraDamage=" + pd.Property.OnHitExtraDamage + ")");
            }
            catch (Exception e) { PveLog.W("[10671302] dmg EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- 10671302 death rollback ----------------

        // Official 10671302 gives atk+2 / move+2 / card-play+1 / damage-taken+2. The
        // client's death ClearBuff only removes the buff icon, not these direct values.
        // Hero death therefore has to roll the four numeric parts back explicitly. The
        // true-culprit map removal also stops the +2 move that PveCharacters adds each
        // turn and the +2 PK damage looked up by the dead PveBattle path. Once rolled
        // back it is not re-applied: reveal only happens once per run.
        public static async UniTask RollbackTrueCulpritOnHeroDeath(long playerId)
        {
            try
            {
                if (!PveWorld.TrueCulprit.Remove(playerId)) return;
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null) return;
                await PveData.AddAttr(playerId, -2, 0, "10671302 rollback on hero death: atk -2");
                int oldMax = pd.Property.CardMaxVailUseCount.Value;
                await PveData.SetUseCardMax(playerId, Mathf.Max(0, oldMax - 1),
                    "10671302 rollback on hero death: card-play -1");
                // OnHitExtraDamage was -2; +2 clamps back to 0.
                pd.Property.OnHitExtraDamageChange(2);
                PveLog.W("[10671302] hero " + playerId + " died -> rollback atk-2, card max "
                    + oldMax + "->" + Mathf.Max(0, oldMax - 1) + ", damage taken <=0, move+2 removed"
                    + " (icon cleared by the original death ClearBuff)");
            }
            catch (Exception e) { PveLog.W("[10671302] rollback EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- misc ----------------

        private static bool AliveHero(long pid)
        {
            if (pid == 0) return false;
            BattlePlayerData pd = PveData.PD(pid);
            return pd != null && pd.Property != null && pd.Property.HP.Value > 0
                && pd.characterType == CharacterType.Hero;
        }
    }
}