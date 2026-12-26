using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Net;
using Core.Tutorial;
using Core.Tutorial.SceneConfig;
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
    // Player hero: local active skill (original presentation / target UI,
    // local resolution of the server result) + passive
    // ------------------------------------------------------------------
    public static class PveHeroSetup
    {
        public static void Apply()
        {
            // Four seats: every hero gets its own local active skill instance (per-seat
            // CharacterInst.skill). P2-P4 are not skipped or AI driven.
            PvePlayerSkills.OnSceneStart();
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            PveLog.W("[hero] installing session hooks and active skills for " + heroes.Count + " seats");
            for (int i = 0; i < heroes.Count; i++) ApplyOne(heroes[i]);
        }

        private static void ApplyOne(BattlePlayerData self)
        {
            if (self == null || self.CharacterInst == null)
            {
                PveLog.W("[hero] seat without a character instance, skill not installed");
                return;
            }
            CharacterInfoConfigure cfg = PveData.HeroCfg(self.player.Hero.HeroId);
            int activeId = cfg != null ? cfg.PveActiveSkill : 0;
            try
            {
                if (PveManager.Current != null && PveManager.Current.PveConfig != null)
                {
                    int acct = PveManager.Current.PveConfig.AccountActiveSkill(self.player.Hero.HeroId, LastTalent(self));
                    if (acct != 0) activeId = acct;
                }
            }
            catch (Exception e) { PveLog.W("[acct] active skill resolve fail " + e.Message); }
            if (activeId != 0)
            {
                PveSkill skill = new PveSkill(activeId);
                skill.InitSkill(self.CharacterInst);
                self.CharacterInst.skill = skill;
                self.Property.UpdateSkillCD(0);
                PveSkillDef def = PveSkillTable.Get(activeId);
                PveLog.W("[hero] installed local active skill " + activeId + " " + PveSkillTable.NameOf(activeId)
                    + " on " + self.player.Id + " seat=" + (self.player.Slot + 1)
                    + " vanilla=" + (skill.HasVanilla ? "yes" : "no") + " ownTargetUi=" + skill.OwnsTargetUi
                    + " implemented=" + (def != null && def.Implemented)
                    + (def == null || def.Implemented ? "" : " reason=" + def.Note));
            }
            if (cfg != null)
                PveLog.W("[hero] seat=" + (self.player.Slot + 1) + " real data hero=" + cfg.Id
                    + " hp=" + self.Property.maxHP + " atk=" + self.Property.ATK.Value
                    + " def=" + self.Property.DEF.Value + " gold=" + self.Property.gold.Value
                    + " pveActive=" + cfg.PveActiveSkill + " passive=[" + string.Join(",", cfg.PvePassiveSkills) + "]"
                    + " cards=" + self.cardContainer._HandCards.Count);
            PveSkillTable.DumpHeroBook(cfg != null ? cfg.Id : self.player.Hero.HeroId);
            // Hidden PK carrier buffs are installed at the first round start
            // (PvePlayerPassives.OnRoundStart -> OnHeroReady), not during scene init.
        }

        private static int LastTalent(BattlePlayerData self)
        {
            try
            {
                PveHeroStrengthen pv = self.player.Hero.PveHeroStrengthen;
                if (pv != null && pv.Talent.Count > 0) return pv.Talent[pv.Talent.Count - 1];
            }
            catch { }
            return 0;
        }

        public static void TickRound()
        {
            // 10201's "extra event this round" must not leak into later rounds.
            if (PveWorld.ExtraEvent.Count > 0)
            {
                PveLog.W("[hero-skill] clearing unused extra-event flags at round start: " + PveWorld.ExtraEvent.Count);
                PveWorld.ExtraEvent.Clear();
            }
            // Per-seat round upkeep: every hero's own skill book, temp attrs, shields and CD.
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            for (int i = 0; i < heroes.Count; i++)
            {
                BattlePlayerData h = heroes[i];
                if (h == null || h.Property == null || h.CharacterInst == null) continue;
                try
                {
                    PvePlayerSkills.OnRoundStart(h);
                    int cd = h.Property.activeSkillCD.Value;
                    if (cd > 0)
                    {
                        h.CharacterInst.UpdateActiveSkillCD(new MapField<int, int> { { h.player.GetBattleActiveSkillId(), cd - 1 } });
                        PveLog.W("[hero] seat=" + (h.player.Slot + 1) + " skill cd -> " + (cd - 1));
                    }
                }
                catch (Exception e) { PveLog.W("[hero] TickRound seat " + (h.player.Slot + 1) + " EX " + e.GetType().Name + " " + e.Message); }
            }
        }

        // 10211 芬妮: after triggering an event, gain 3 gold.
        public static async UniTask OnEventTriggered(long playerId)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || pd.characterType != CharacterType.Hero) return;
            CharacterInfoConfigure cfg = PveData.HeroCfg(pd.player.Hero.HeroId);
            // 12112 调查发现: 事件触发后获得1张20031 (PvePlayerPassives.cs)
            PvePlayerPassives.OnEventTriggered(pd);
            if (cfg == null || !cfg.PvePassiveSkills.Contains(10211)) return;
            await PveData.AddGold(playerId, 3, "10211 passive: event triggered");
        }
    }

    // Local active skill: keeps the original skill class for presentation and target
    // selection, and resolves the release locally because there is no PVE server.
    //
    // Vanilla online path:
    //   HandCardPanel.ReleaseActiveSkill -> skill.SkillReleaseAction(CardSN)
    //   -> CardLogic.RequestReleaseSkillC2S(UseEffectCardC2S{UseSkill=true})
    //   -> server answers UseEffectCardS2C{UseSkill,SkillId,SkillCds}
    //   -> CardLogic.OnUseEffectCardS2CServerCallBack -> TriggerSkill -> SkillTrigger.
    // Offline the S2C never arrives, so the card action never ends and the hand-card
    // panel stays in ForbidOperate (skill+move clicks locked). PveSkillLocal drives the
    // same S2C callback and the same end-of-action UI restore locally.
    public class PveSkill : Skill
    {
        private readonly Skill _vanilla;
        private readonly bool _ownsTargetUi;

        public bool HasVanilla { get { return _vanilla != null; } }
        public bool OwnsTargetUi { get { return _ownsTargetUi; } }

        public PveSkill(int id)
        {
            skillId = id;
            skillConfig = PveData.SkillCfg(id);
            try
            {
                Type t = Type.GetType("GameLogic.Skill_" + id);
                if (t != null)
                {
                    _vanilla = Activator.CreateInstance(t) as Skill;
                    MethodInfo mi = t.GetMethod("SkillReleaseAction", BindingFlags.Public | BindingFlags.Instance,
                        null, new Type[] { typeof(long) }, null);
                    _ownsTargetUi = mi != null && mi.DeclaringType != typeof(Skill);
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill] vanilla impl missing for " + id + ": " + e.Message); }
        }

        public override void InitSkill(Character owner)
        {
            base.InitSkill(owner);
            if (_vanilla != null) _vanilla.InitSkill(owner);
        }

        public override void SkillReleaseAction(long actionSn)
        {
            // Player pressed the active skill button. Availability/target UI/effect is
            // decided by PvePlayerSkills (PvePlayerSkills.cs) from the hero skill book:
            // when the original Skill_<id> owns a usable target UI we let it run, otherwise
            // we open the original select-player / select-monster UI ourselves, and for
            // self-only skills the effect resolves immediately (never leaves the hand card
            // panel locked in ForbidOperate).
            PvePlayerSkills.BeginRelease(this, actionSn);
        }

        // Used by PvePlayerSkills.BeginRelease for the vanilla target UI path.
        public void VanillaRelease(long actionSn)
        {
            if (_vanilla == null) return;
            try { _vanilla.SkillReleaseAction(actionSn); }
            catch (Exception e) { PveLog.W("[hero-skill] vanilla release EX " + skillId + " " + e.Message); }
        }

        // Vanilla SkillUsable also fills the class' own curPlayerData, which its
        // SkillAttrChange presentation needs.
        public bool VanillaUsable(long playerId)
        {
            if (_vanilla == null) return false;
            try { return _vanilla.SkillUsable(playerId); }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] vanilla usable EX " + skillId + " " + e.Message);
                return false;
            }
        }

        public override void RequestReleaseSkillBySelectTarget(long actionSn, List<long> targetIds)
        {
            // Some skills need more than a target (30302 asks for 3 hand cards in the
            // original LoseCardWindow); they resolve from PveSkillRpc afterwards.
            if (PvePlayerSkills.TrySelectTargetFlow(this, actionSn, targetIds)) return;
            PveSkillLocal.Release(this, actionSn, targetIds);
        }

        public override UniTask SkillTrigger(long playerId)
        {
            PveLog.W("[hero-skill] trigger " + skillId + " player=" + playerId);
            PveSkillLocal.Present(playerId, skillConfig).Forget();
            return UniTask.CompletedTask;
        }

        public override void SkillDelete(long playerId)
        {
            PveLog.W("[hero-skill] delete " + skillId + " player=" + playerId);
            if (_vanilla != null) _vanilla.SkillDelete(playerId);
        }

        public override async UniTask SkillAttrChange(UpdateHeroAttrS2C model)
        {
            try
            {
                if (_vanilla != null)
                {
                    // presentation classes read curPlayerData, which SkillUsable sets
                    try { _vanilla.SkillUsable(model.PlayerId); } catch { }
                    await _vanilla.SkillAttrChange(model);
                    return;
                }
                if (skillConfig == null) return;
                await SimpleSingletonProvider<GameLogicManager>.inst.CreatePerform()
                    .PlayPlayerShow(model.PlayerId, skillConfig.PerformSelf, "主动技" + skillId + "属性演出");
            }
            catch (Exception e)
            {
                // A failing presentation must not swallow the numbers: the original
                // SkillShowAction caches the effects and flushes them afterwards.
                PveLog.W("[hero-skill] attr show EX " + skillId + " " + e.GetType().Name + " " + e.Message);
                await SimpleSingletonProvider<GameLogicManager>.inst.battle.UpdateOtherHeroAttr();
            }
        }

        public override float MoveEffectSpeed(long playerId)
        {
            return _vanilla != null ? _vanilla.MoveEffectSpeed(playerId) : 1f;
        }

        public override bool SkillUsable(long playerId)
        {
            return PvePlayerSkills.Usable(this, playerId);
        }
    }

    // Local resolution of a manually released active skill.
    public static class PveSkillLocal
    {
        private static bool _busy;

        public static void Release(PveSkill skill, long actionSn, List<long> targetIds)
        {
            try
            {
                BattlePlayerData self = PveData.Self();
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (skill == null || self == null || self.CharacterInst == null)
                {
                    PveLog.W("[hero-skill] release ignored: no self character");
                    return;
                }
                if (_busy)
                {
                    PveLog.W("[hero-skill] release ignored: previous release still in progress");
                    return;
                }
                if (glm.action.CardSN == 0L)
                {
                    PveLog.W("[hero-skill] release ignored: card action already over");
                    return;
                }
                if (!skill.SkillUsable(self.player.Id))
                {
                    PveLog.W("[hero-skill] release ignored: not usable cd=" + self.Property.activeSkillCD.Value);
                    return;
                }
                _busy = true;
                ReleaseAsync(skill, self, actionSn, targetIds == null ? new List<long>() : new List<long>(targetIds)).Forget();
            }
            catch (Exception e)
            {
                _busy = false;
                PveLog.W("[hero-skill] release EX " + e.GetType().Name + " " + e.Message);
            }
        }

        private static async UniTask ReleaseAsync(PveSkill skill, BattlePlayerData self, long actionSn, List<long> targets)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                long sn = actionSn != 0L ? actionSn : glm.action.CardSN;
                PveLog.W("[hero-skill] RELEASE " + skill.skillId + " player=" + self.player.Id + " sn=" + sn
                    + " cardSn=" + glm.action.CardSN + " targets=[" + string.Join(",", targets) + "]"
                    + " fsm=" + TutorialGame.GetSystem<TutorialPlayerActionFSM>().CurrentState);

                // Same housekeeping the original RequestReleaseSkillC2S does before sending.
                OperationTimer.CancelOperatTimer(sn);
                glm.battle.RecordFinishSn(sn);

                // 1) local numeric result (what the server would have decided)
                await PvePlayerSkills.ApplyEffect(skill.skillId, self, targets);

                // 2..4) original server-result callback + hand panel / turn restore
                await FinishAsync(skill, self, targets);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] RELEASE EX " + e.GetType().Name + " " + e.Message);
            }
            finally { _busy = false; }
        }

        // Entry for PveSkillRpc: the original skill UI collected extra arguments
        // (30302 selected hand cards, ...) and posted UseEffectCardC2S. The server
        // would have answered; here the same message is resolved locally.
        public static void ReleaseFromRpc(PveSkill skill, long sn, List<long> targets, PveSkillCtx ctx)
        {
            try
            {
                BattlePlayerData self = PveData.Self();
                if (skill == null || self == null || self.CharacterInst == null)
                {
                    PveLog.W("[hero-skill] rpc release ignored: no self character");
                    return;
                }
                if (_busy)
                {
                    PveLog.W("[hero-skill] rpc release ignored: previous release still in progress");
                    return;
                }
                _busy = true;
                ReleaseFromRpcAsync(skill, self, sn, targets == null ? new List<long>() : new List<long>(targets),
                    ctx == null ? new PveSkillCtx() : ctx).Forget();
            }
            catch (Exception e)
            {
                _busy = false;
                PvePlayerSkills.PendingCtx = null;
                PveLog.W("[hero-skill] rpc release EX " + e.GetType().Name + " " + e.Message);
            }
        }

        private static async UniTask ReleaseFromRpcAsync(PveSkill skill, BattlePlayerData self, long sn,
            List<long> targets, PveSkillCtx ctx)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                long realSn = sn != 0L ? sn : glm.action.CardSN;
                PveLog.W("[hero-skill] RPC RELEASE " + skill.skillId + " player=" + self.player.Id
                    + " sn=" + realSn + " cardSn=" + glm.action.CardSN
                    + " targets=[" + string.Join(",", targets) + "]"
                    + " cards=[" + string.Join(",", ctx.CardGuids) + "]");
                OperationTimer.CancelOperatTimer(realSn);
                glm.battle.RecordFinishSn(realSn);
                PvePlayerSkills.PendingCtx = ctx;
                await PvePlayerSkills.ApplyEffect(skill.skillId, self, targets);
                PvePlayerSkills.PendingCtx = null;
                await FinishAsync(skill, self, targets);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] RPC RELEASE EX " + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                PvePlayerSkills.PendingCtx = null;
                _busy = false;
            }
        }

        // Shared tail of every locally resolved release: original S2C callback
        // (CD + SkillTrigger presentation), unlock the hand panel, continue the turn.
        private static async UniTask FinishAsync(PveSkill skill, BattlePlayerData self, List<long> targets)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                int cd = skill.skillConfig != null ? Mathf.Max(1, skill.skillConfig.Round) : 3;
                // 50025 额外电池: "主动技能冷却缩减1" (local: applied when the skill is used).
                int cdDelta = PveRelics.SkillCooldownDelta(self.player.Id);
                if (cdDelta != 0)
                {
                    int before = cd;
                    cd = Mathf.Max(0, cd + cdDelta);
                    PveLog.W("[relic] 50025 额外电池: active skill cd " + before + " -> " + cd
                        + " for " + self.player.Id + " (local equivalent)");
                }
                UseEffectCardS2C s2c = new UseEffectCardS2C
                {
                    PlayerId = self.player.Id,
                    UseSkill = true,
                    SkillId = skill.skillId
                };
                for (int i = 0; i < targets.Count; i++) s2c.TargetIds.Add(targets[i]);
                s2c.SkillCds[skill.skillId] = cd;
                bool callbackRan = true;
                try
                {
                    await MonoSingletonProvider<NetManager>.inst.RPC.UseEffectCardS2C
                        .OnUseEffectCardS2CServerCallBackAsync(s2c, 0, true);
                }
                catch (Exception e)
                {
                    callbackRan = false;
                    PveLog.W("[hero-skill] s2c callback EX " + e.GetType().Name + " " + e.Message);
                }
                if (!callbackRan || self.Property.activeSkillCD.Value == 0)
                {
                    // The original callback bails out unless the battle scene / room state
                    // qualifies; keep the local result consistent in that case.
                    self.CharacterInst.UpdateActiveSkillCD(new MapField<int, int> { { self.player.GetBattleActiveSkillId(), cd } });
                    PveLog.W("[hero-skill] s2c callback skipped, cd applied locally: " + cd);
                }

                // 50089 电流核心: +1 card play this turn and (charge >=5) spend 5 for
                // active-skill cooldown -1. Run AFTER the local fallback above so a
                // cooldown reduced to 0 is not re-applied by that fallback.
                await PveRelics.OnSkillCardAndCd(self.player.Id, "active skill " + skill.skillId);

                // 3) end the card action and unlock the hand-card panel the original way
                glm.action.CardSN = 0L;
                glm.action.playerAction = PlayerActionEnum.NONE;
                glm.card.signal.cancelUse.Dispatch();

                // 4) continue the turn exactly like the local tutorial engine does from Idle:
                //    card phase again if cards remain, otherwise the dice/move phase.
                ContinueTurn(self);

                PveLog.W("[hero-skill] RELEASED " + skill.skillId + " cd=" + self.Property.activeSkillCD.Value
                    + " cardSn=" + glm.action.CardSN + " playerAction=" + glm.action.playerAction
                    + " fsm=" + TutorialGame.GetSystem<TutorialPlayerActionFSM>().CurrentState
                    + " hand=" + self.cardContainer._HandCards.Count);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] RELEASE EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // Local numeric resolution lives in PvePlayerSkills (new file): every number is
        // pushed back through UpdateHeroAttrS2C{Cause=Skill} so the vanilla Skill_<id>
        // presentation and the original attribute pipeline still run.

        private static void ContinueTurn(BattlePlayerData self)
        {
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            List<int> usable = UsableCards(self);
            bool cardsLeft = self.Property.cardUseTimes.Value < self.Property.CardMaxVailUseCount.Value;
            if (cardsLeft && usable.Count > 0)
            {
                PveLog.W("[hero-skill] turn continues: card phase usable=[" + string.Join(",", usable) + "]");
                cm.DealUseEffectCard(self.player.Id, usable);
            }
            else
            {
                PveLog.W("[hero-skill] turn continues: dice phase (usable=" + usable.Count
                    + " used=" + self.Property.cardUseTimes.Value + "/" + self.Property.CardMaxVailUseCount.Value + ")");
                cm.DealThrowDice(self.player.Id);
            }
        }

        // Mirrors TutorialPlayerIdleState.OnEnter: non A/D/quick cards that pass VailStatus.
        private static List<int> UsableCards(BattlePlayerData self)
        {
            List<int> list = new List<int>();
            List<HandCardData> hand = self.cardContainer._HandCards;
            if (hand == null) return list;
            Dictionary<int, Card> actions = SimpleSingletonProvider<GameLogicManager>.inst.card.cardActions;
            for (int i = 0; i < hand.Count; i++)
            {
                HandCardData h = hand[i];
                if (h == null || h.Config == null) continue;
                EffectType et = h.Config.EffectType;
                if (et == EffectType.Attack || et == EffectType.Defense || et == EffectType.Quick) continue;
                Card c;
                if (actions.TryGetValue(h.CardId, out c) && c != null && c.VailStatus()) list.Add(h.CardId);
            }
            return list;
        }

        // Original on-board presentation; fire-and-forget so the turn restore never waits
        // on effects. The full-screen CriWare skill movie is intentionally not played in
        // the local tutorial room (its asset bank is not guaranteed to be loaded).
        public static async UniTask Present(long playerId, SkillInfoConfigure cfg)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.CharacterInst == null) return;
                await pd.CharacterInst.SwitchCamera();
                if (cfg == null) return;
                await SimpleSingletonProvider<GameLogicManager>.inst.CreatePerform()
                    .PlayPlayerShow(playerId, cfg.PerformSelf, "本地主动技" + cfg.Id + "释放演出");
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] present EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    // ------------------------------------------------------------------
    // 82016 monster classes: one concrete local class per character id
    // ------------------------------------------------------------------
    public abstract class PveMonsterBase : TutorialBaseMonster
    {
        public readonly int MonsterId;

        protected PveMonsterBase(int monsterId)
        {
            MonsterId = monsterId;
            PveLog.W("[monster] local class PveMonster_" + monsterId + " ready");
        }

        public override bool ActionStatus()
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
            if (room == null) return false;
            return room.Round >= 2;
        }

        // Every encounter goes through the original tutorial PK chain:
        // TutorialEncounterState -> StartPK -> TutorialLogic.AskFight -> FightWindow.
        // No local silent settlement, no trigger override.
        // Per-monster encounter semantics (100111/107011 steal without PK, 106712/106812
        // target gate, 106911 clue steal) live in PveMonsterHooks.OnEncounter.
        public override async UniTask StartEncounterEvent(long playerId, long target)
        {
            bool pk = await PveMonsterHooks.OnEncounter(playerId, target, MonsterId);
            if (!pk)
            {
                PveLog.W("[encounter] " + MonsterId + " encounter with " + target + " handled without PK");
                return;
            }
            // Monster attacks a hero: that hero becomes the temporary local self so the
            // official FightWindow offers the human defence/cards (and only that seat).
            try
            {
                if (PveCoop.Active)
                {
                    BattlePlayerData defender = PveData.PD(target);
                    if (defender != null && defender.characterType == CharacterType.Hero)
                        PveCoop.SetActivePlayer(target, "monster-pk " + MonsterId);
                }
            }
            catch (Exception e) { PveLog.W("[coop] pk focus EX " + e.Message); }
            await TutorialGame.GetSystem<TutorialBoardManager>().gameManager.StartPK(playerId, target);
        }
    }

    public class PveMonster_1001 : PveMonsterBase { public PveMonster_1001() : base(1001) { } }
    public class PveMonster_1022 : PveMonsterBase { public PveMonster_1022() : base(1022) { } }
    public class PveMonster_1023 : PveMonsterBase { public PveMonster_1023() : base(1023) { } }
    public class PveMonster_1024 : PveMonsterBase { public PveMonster_1024() : base(1024) { } }
    public class PveMonster_1067 : PveMonsterBase { public PveMonster_1067() : base(1067) { } }
    public class PveMonster_1068 : PveMonsterBase { public PveMonster_1068() : base(1068) { } }
    public class PveMonster_1069 : PveMonsterBase { public PveMonster_1069() : base(1069) { } }
    public class PveMonster_1070 : PveMonsterBase { public PveMonster_1070() : base(1070) { } }
    public class PveMonster_1076 : PveMonsterBase { public PveMonster_1076() : base(1076) { } }

    // ------------------------------------------------------------------
    // Monster AI: active skills, passives, reveal, revives
    // ------------------------------------------------------------------
    public static class PveMonsterAI
    {
        public static async UniTask OnTurnStart(long playerId)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || pd.Property.HP.Value <= 0 || pd.CharacterInst == null) return;
            int mid = pd.player.Hero.HeroId;
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
            int round = room == null ? 0 : room.Round;
            MonsterAttributeConfigureItem attr = PveData.MonsterAttr(mid);

            // 100112: no character within 6 -> +3 move point
            if (mid == 1001 && attr != null && attr.PvePassiveSkills.Contains(100112))
            {
                BattlePlayerData hero = PveBoard.NearestHero(pd.CharacterInst.standLand.Id);
                int dist = hero != null && hero.CharacterInst != null ? PveBoard.Distance(pd.CharacterInst.standLand.Id, hero.CharacterInst.standLand.Id) : 9999;
                if (dist > 6)
                {
                    TutorialGame.GetSystem<TutorialBoardManager>().gameManager.moveAdditionAttribute.Add(new AdditionAttribute { MovePoint = 3 });
                    PveLog.W("[passive] 100112 no hero within 6 (dist " + dist + "), move point +3");
                }
            }

            // 107011: every 4 stolen gold -> +1 move point
            if (mid == 1070)
            {
                int stolen = PveWorld.StolenGold.ContainsKey(playerId) ? PveWorld.StolenGold[playerId] : 0;
                int bonus = stolen / 4;
                if (bonus > 0)
                {
                    TutorialGame.GetSystem<TutorialBoardManager>().gameManager.moveAdditionAttribute.Add(new AdditionAttribute { MovePoint = bonus });
                    PveLog.W("[passive] 107011 stolen=" + stolen + " move +" + bonus);
                }
            }

            // 10671302 真凶: +2 move point every turn
            if (PveWorld.TrueCulprit.ContainsKey(playerId))
            {
                TutorialGame.GetSystem<TutorialBoardManager>().gameManager.moveAdditionAttribute.Add(new AdditionAttribute { MovePoint = 2 });
            }

            // 106713 reveal: boss move +5, every clue collected afterwards -1 (floor 0).
            if (mid == 1067 && PveWorld.Revealed)
            {
                int move = Mathf.Max(0, 5 - PveWorld.CluesAfterReveal);
                if (move > 0)
                    TutorialGame.GetSystem<TutorialBoardManager>().gameManager.moveAdditionAttribute.Add(new AdditionAttribute { MovePoint = move });
                PveLog.W("[106713] boss move +" + move + " (5 - " + PveWorld.CluesAfterReveal + " clues)");
            }

            if (attr == null) return;
            int active = attr.PveActiveSkill;
            if (mid == 1067 && PveWorld.Revealed && attr.PveActiveSkillExtra.Count > 0)
                active = attr.PveActiveSkillExtra[0]; // 106702 全员有罪 unlocks after reveal
            if (active == 0) return;
            SkillInfoConfigure sk = PveData.SkillCfg(active);
            if (sk == null) return;
            int cd = PveWorld.GetCd(playerId, active);
            if (cd > 0)
            {
                PveLog.W("[ai] " + mid + " skill " + active + " cd=" + cd);
                return;
            }
            if (active == 106701 && (round < 2 || PveWorld.Revealed))
            {
                PveLog.W("[ai] 106701 not usable (round=" + round + " revealed=" + PveWorld.Revealed + ")");
                return;
            }
            if (active == 106702 && !PveWorld.Revealed) return;

            bool used = await UseActive(pd, mid, active, round);
            if (used)
            {
                int newCd = Mathf.Max(1, sk.Round);
                PveWorld.SetCd(playerId, active, newCd);
                PveLog.W("[ai] " + mid + " used active " + active + " cd=" + newCd + " params=[" + string.Join(",", sk.Params) + "]");
            }
        }

        private static async UniTask<bool> UseActive(BattlePlayerData monster, int mid, int skillId, int round)
        {
            int land = monster.CharacterInst.standLand.Id;
            long caster = monster.player.Id;
            switch (skillId)
            {
                case 102201: // 5 格内 HP 最高的角色，造成 3 点伤害
                {
                    BattlePlayerData t = PveBoard.HighestHpHeroInRange(land, 5);
                    if (t == null) { PveLog.W("[ai] 102201 no target in range 5"); return false; }
                    // Numbers stay local (Desc = 3; Params[1]=5 does not match, see report).
                    await PveData.Damage(t.player.Id, 3, "102201 敲锣");
                    await Present(caster, skillId, new long[] { t.player.Id });
                    return true;
                }
                case 106701: // 最近的角色获得 1 张 21025
                {
                    BattlePlayerData t = PveBoard.NearestHero(land);
                    if (t == null) return false;
                    await PveData.GiveCard(t.player.Id, 21025, "106701 罪证质疑", 106701);
                    await Present(caster, skillId, new long[] { t.player.Id });
                    return true;
                }
                case 106702: // 所有角色获得 1 层 10013
                {
                    List<BattlePlayerData> heroes = PveBoard.Heroes();
                    List<long> targets = new List<long>();
                    foreach (BattlePlayerData h in heroes)
                    {
                        await PveData.AddClue(h.player.Id, 1, "106702 全员有罪", 106702);
                        targets.Add(h.player.Id);
                    }
                    await Present(caster, skillId, targets.ToArray());
                    return heroes.Count > 0;
                }
                case 107001: // 6 格内星币最高的角色，夺取 4
                {
                    BattlePlayerData t = PveBoard.HighestGoldHeroInRange(land, 6);
                    if (t == null) { PveLog.W("[ai] 107001 no target in range 6"); return false; }
                    int gold = Mathf.Min(4, t.Property.gold.Value);
                    if (gold > 0)
                    {
                        await PveData.AddGold(t.player.Id, -gold, "107001 夺取星币", 107001);
                        await PveData.AddGold(monster.player.Id, gold, "107001 夺取星币", 107001);
                        PveData.SetStolenGold(monster.player.Id, PveData.StolenGold(monster.player.Id) + gold);
                    }
                    PveLog.W("[ai] 107001 stole " + gold + " from " + t.player.Id);
                    await Present(caster, skillId, new long[] { t.player.Id });
                    return true;
                }
                case 107601: // 6 格内 HP 最高角色，6 - 罪证层数，最低1
                {
                    BattlePlayerData t = PveBoard.HighestHpHeroInRange(land, 6);
                    if (t == null) { PveLog.W("[ai] 107601 no target in range 6"); return false; }
                    int dmg = Mathf.Max(1, 6 - PveData.Clue(t.player.Id));
                    await PveData.Damage(t.player.Id, dmg, "107601 (6 - clue)");
                    await Present(caster, skillId, new long[] { t.player.Id });
                    return true;
                }
                default:
                    PveLog.W("[ai] active " + skillId + " has no local implementation");
                    return false;
            }
        }

        // Original Skill_<id> presentation (camera + caster/target performs). The
        // numbers were already applied above with Cause.Unknown, so a missing perform
        // asset can never swallow the local result.
        private static async UniTask Present(long casterId, int skillId, long[] targetIds)
        {
            if (targetIds == null || targetIds.Length == 0) return;
            List<HeroAttrEffect> fx = new List<HeroAttrEffect>();
            for (int i = 0; i < targetIds.Length; i++) fx.Add(PveSkillFx.Marker(targetIds[i]));
            await PveSkillFx.Play(casterId, skillId, fx);
        }

        // LEGACY: only reachable from the retired PveBattle.Resolve silent path.
        // The live original-PK path uses PveMonsterHooks.OnDeadSignal instead
        // (injected dead-hook mission + battle.signal.deadDeal), which also runs for
        // hero-initiated PKs. Keep this in sync-ish for reference but do not wire it.
        // NOTE: no gold transfer here - the original TutorialLogic.DropGold already
        // hands the whole purse to the attacker and would double-pay.
        public static async UniTask<bool> PrepareDeath(long monsterId, long killerId)
        {
            BattlePlayerData m = PveData.PD(monsterId);
            if (m == null) return false;
            int mid = m.player.Hero.HeroId;

            bool revive = false;
            switch (mid)
            {
                case 1023: // 102311: killer heals 2
                    await PveData.Heal(killerId, 2, "102311 被击倒后恢复击倒者2生命");
                    break;
                case 1024: // 102411: killer gains 1 card
                {
                    List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                    if (drawn != null && drawn.Count > 0)
                    {
                        BattlePlayerData k = PveData.PD(killerId);
                        if (k != null)
                        {
                            k.cardContainer._HandCards.Add(drawn[0]);
                            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                            {
                                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 102411 },
                                PlayerId = killerId,
                                EffectDatas = { cm.GetCardUpdate(killerId, k.cardContainer._CardInfos) }
                            });
                            PveLog.W("[passive] 102411 killer " + killerId + " got card " + drawn[0].CardId);
                        }
                    }
                    break;
                }
                case 1067: // 106711 revive / killer clue
                    await PveData.AddClue(killerId, 1, "106711 killer gains 1 clue");
                    if (!PveWorld.Revealed)
                    {
                        await PveData.AddMaxHpHeal(monsterId, 1, "106711 revive +1 max hp");
                        await PveData.AddAttr(monsterId, 1, 1, "106711 revive +1 atk/def");
                        revive = true;
                        PveLog.W("[passive] 106711 典狱长 revives immediately (not revealed)");
                    }
                    else
                    {
                        PveLog.W("[passive] 106711 revive disabled after reveal");
                    }
                    break;
                case 1068: // 106811 revive after 2 rounds, unless 2 GLOBAL clues collected
                    await PveData.AddClue(killerId, 1, "106811 killer gains 1 clue");
                    if (PveClues.Completed < 2)
                    {
                        int land = m.CharacterInst != null && m.CharacterInst.standLand != null ? m.CharacterInst.standLand.Id : -1;
                        RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                        PveWorld.Revives.Add(new PveWorld.ReviveEntry
                        {
                            MonsterId = 1068,
                            LandId = land,
                            Round = (room == null ? 0 : room.Round) + 2,
                            Killer = killerId
                        });
                        PveLog.W("[passive] 106811 看守 will revive in 2 rounds at land " + land);
                    }
                    else
                    {
                        PveLog.W("[passive] 106811 revive disabled (clueNum=" + PveClues.Completed + "/5)");
                    }
                    break;
                case 1069: // 106912: transfer all clue stacks to killer
                {
                    int c = PveData.Clue(monsterId);
                    if (c > 0)
                    {
                        PveData.SetClueRaw(monsterId, 0);
                        await PveData.AddClue(killerId, c, "106912 transfer all clue");
                    }
                    break;
                }
                case 1070: // 107011: only the extra +6, the purse itself is dropped by
                            // the original TutorialLogic.DropGold (live path: PveMonsterHooks)
                {
                    int stolen = PveData.StolenGold(monsterId);
                    int give = (stolen == 0 || stolen >= 12) ? 6 : 0;
                    if (give > 0) await PveData.AddGold(killerId, give, "107011 extra " + stolen, 107011);
                    PveData.SetStolenGold(monsterId, 0);
                    break;
                }
                default:
                    break;
            }
            return revive;
        }

        // Delegates to PveMonsterHooks.Reveal: 106713/106714 by difficulty, 10671301
        // reveal presentation, 10671302 cards+1 / damage taken+2, true culprit icon.
        public static async UniTask CheckReveal(string why)
        {
            await PveMonsterHooks.Reveal(why);
        }

        // 106811: the same BattlePlayerData is revived (stats/clue/stand land kept),
        // max HP +2 each time, instead of spawning a brand-new instance.
        public static async UniTask ProcessRevives(int round)
        {
            await PveMonsterHooks.ProcessRevives(round);
        }

        // 0 = no restriction, otherwise only challenge heroes owning at least one clue.
        public static bool RestrictToClueHolders(int mid)
        {
            if (PveWorld.Revealed) return false;
            if (mid == 1067) return !PveWorld.Revealed;
            if (mid == 1068)
            {
                int taken = 0;
                // sum of damage taken by all 1068 instances; per-instance would need pid, use max
                foreach (KeyValuePair<long, int> kv in PveWorld.DamageTaken)
                {
                    BattlePlayerData pd = PveData.PD(kv.Key);
                    if (pd != null && pd.player.Hero.HeroId == 1068) taken = Mathf.Max(taken, kv.Value);
                }
                return taken < 5;
            }
            return false;
        }
    }

    // Board queries shared by AI and movement.
    public static class PveBoard
    {
        public static List<BattlePlayerData> Heroes()
        {
            List<BattlePlayerData> list = new List<BattlePlayerData>();
            foreach (BattlePlayerData pd in SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas)
                if (pd.characterType == CharacterType.Hero && pd.Property.HP.Value > 0) list.Add(pd);
            return list;
        }

        // Every hero seat, including HP 0 (death does not remove the seat and clue/mission
        // conditions must not skip it).
        public static List<BattlePlayerData> AllHeroes()
        {
            List<BattlePlayerData> list = new List<BattlePlayerData>();
            foreach (BattlePlayerData pd in SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas)
                if (pd.characterType == CharacterType.Hero) list.Add(pd);
            return list;
        }

        public static List<BattlePlayerData> Monsters()
        {
            List<BattlePlayerData> list = new List<BattlePlayerData>();
            foreach (BattlePlayerData pd in SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas)
                if (pd.characterType == CharacterType.Monster && pd.Property.HP.Value > 0) list.Add(pd);
            return list;
        }

        public static int Distance(int from, int to)
        {
            if (from == to) return 0;
            Dictionary<int, int> dist = new Dictionary<int, int>();
            Queue<int> q = new Queue<int>();
            dist[from] = 0;
            q.Enqueue(from);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(cur);
                if (land == null) continue;
                for (int i = 0; i < land.AdjacencyLandIds.Count; i++)
                {
                    int n = land.AdjacencyLandIds[i];
                    if (dist.ContainsKey(n)) continue;
                    dist[n] = dist[cur] + 1;
                    if (n == to) return dist[n];
                    q.Enqueue(n);
                }
            }
            return 9999;
        }

        public static BattlePlayerData NearestHero(int fromLand)
        {
            BattlePlayerData best = null;
            int bestD = 9999;
            foreach (BattlePlayerData h in Heroes())
            {
                if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                int d = Distance(fromLand, h.CharacterInst.standLand.Id);
                if (d < bestD) { bestD = d; best = h; }
            }
            return best;
        }

        public static BattlePlayerData HighestHpHeroInRange(int fromLand, int range)
        {
            BattlePlayerData best = null;
            int bestHp = -1;
            foreach (BattlePlayerData h in Heroes())
            {
                if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                if (Distance(fromLand, h.CharacterInst.standLand.Id) > range) continue;
                if (h.Property.HP.Value > bestHp) { bestHp = h.Property.HP.Value; best = h; }
            }
            return best;
        }

        public static BattlePlayerData HighestGoldHeroInRange(int fromLand, int range)
        {
            BattlePlayerData best = null;
            int bestGold = -1;
            foreach (BattlePlayerData h in Heroes())
            {
                if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                if (Distance(fromLand, h.CharacterInst.standLand.Id) > range) continue;
                if (h.Property.gold.Value > bestGold) { bestGold = h.Property.gold.Value; best = h; }
            }
            return best;
        }
    }
}