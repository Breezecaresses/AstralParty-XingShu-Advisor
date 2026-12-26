using System;
using System.Collections.Generic;
using Core;
using Core.Tutorial;
using Core.Unit;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    // ------------------------------------------------------------------
    // Player (hero) active / passive skills for the local 82016 room.
    //
    // Data basis (all ids come from json/Character.json + json/Skill.json +
    // json/STRSkill.json and are re-checked at runtime):
    //   hero    -> CharacterInfoConfigure.PveActiveSkill / PvePassiveSkills
    //   skill   -> SkillInfoConfigure{Round, Params, PerformSelfs, BuffId...}
    //   text    -> STRSkill (id.GetLocal(UIStringType.Skill))
    // Numbers are NOT in the client: every Skill_<id> class only does camera /
    // perform / target selection and then sends UseEffectCardC2S. In the local
    // room there is no server answer, so this file plays the server part:
    // it resolves the effect and pushes it back through the original
    // UpdateHeroAttrS2C{ Cause.S=Skill, Cause.Id=skillId } path
    // (cs/GameLogic/ActionLogic.cs SkillShowAction -> SkillAttrChange ->
    //  battle.UpdateOtherHeroAttr), which keeps the original presentation and
    // the original attribute pipeline.
    // ------------------------------------------------------------------

    public enum PveSkillKind
    {
        Self = 0,          // no target needed, resolves immediately
        HeroTarget = 1,    // original select-player UI (card.signal.selectPlayer)
        MonsterTarget = 2, // original monster-select UI (battleSelectMonster)
        LandTarget = 3     // original land-select UI (cardWindow.RefreshSkill_SelectLand)
    }

    public class PveSkillDef
    {
        public int Id;
        public PveSkillKind Kind;
        public bool Implemented;
        public string Note;
        public int TargetCount = 1;
        // -1: no distance limit (whole board)
        public int Range = -1;
        // true: ignore the vanilla SkillReleaseAction and open our own target UI.
        // Needed when the vanilla class opens a UI whose target count / range
        // contradicts the skill text, or when it would fall through to the
        // server request (e.g. Skill_10801 calls base.SkillReleaseAction).
        public bool OwnTargetUi;

        public string Name
        {
            get { return PveSkillTable.NameOf(Id); }
        }
    }

    // Full 82016 hero skill book: every PveActiveSkill of the 38 heroes is listed,
    // implemented or explicitly unavailable with a reason, so no generic empty
    // implementation can pretend to be a working skill.
    public static class PveSkillTable
    {
        private static Dictionary<int, PveSkillDef> _defs;

        private static void Add(Dictionary<int, PveSkillDef> d, int id, PveSkillKind kind,
            bool implemented, string note, int count = 1, int range = -1, bool ownUi = false)
        {
            d[id] = new PveSkillDef
            {
                Id = id,
                Kind = kind,
                Implemented = implemented,
                Note = note,
                TargetCount = count,
                Range = range,
                OwnTargetUi = ownUi
            };
        }

        private static Dictionary<int, PveSkillDef> Build()
        {
            Dictionary<int, PveSkillDef> d = new Dictionary<int, PveSkillDef>();

            // ---------------- implemented actives ----------------
            // 102 芬妮「麻烦制造者」: 本回合停留后，额外触发1次事件 (10201, Round 3, no Params)
            Add(d, 10201, PveSkillKind.Self, true, "本回合停留后额外触发1次事件");

            // 107 游戏大师「熊孩子特权」: 指定一名角色获得1张卡牌并获得鼠鼠护盾
            // (10702, Params=[2142202,197] constants not present in client tables ->
            //  implemented from the STRSkill text: +1 card, next damage -99)
            Add(d, 10702, PveSkillKind.HeroTarget, true, "目标获得1张卡牌+鼠鼠护盾(下次受伤-99)", 1, -1);

            // 104「忍术连击」: 本回合出牌数+1 (10401, Params=[2])
            Add(d, 10401, PveSkillKind.Self, true, "本回合出牌数+1");

            // 106「嘬你一口」: HP>50% 时自身受3伤；本回合战斗造成伤害后回复50%
            Add(d, 10601, PveSkillKind.Self, true, "HP>50%自伤3；本回合战斗伤害回复50%");

            // 108「商品补货」: 丢弃全部手牌，获得原手牌数+1张
            Add(d, 10801, PveSkillKind.Self, true, "丢弃全部手牌，抽原数量+1");

            // 110「大吃特吃」: 随机获得 20002 或 20014
            Add(d, 11002, PveSkillKind.Self, true, "随机获得20002/20014");

            // 112「治愈粘液」: 指定10格内一个角色获得3层治愈
            // vanilla Skill_11202 asks for Params[1]=2 targets and excludes self; the
            // skill text says one character -> own UI, range 10 (from text).
            Add(d, 11202, PveSkillKind.HeroTarget, true, "目标获得3层治愈(10格)", 1, 10, true);

            // 113「运功」: 回复2生命；若有养精蓄锐(1131201)本回合攻击+4
            Add(d, 11302, PveSkillKind.Self, true, "回复2生命；有1131201时本回合攻+4");

            // 114「虚弱印记」: 指定一个怪物，受到伤害+1，击倒+3星币，持续2回合
            // vanilla Skill_11402 asks for Params[0]=2 targets -> own UI, one monster.
            Add(d, 11402, PveSkillKind.MonsterTarget, true, "目标怪物受伤+1(2回合)，击倒+3星币", 1, -1, true);

            // 115「樱花裂空斩」: 4格内一个怪物 2 点伤害 + 1 层剑气(1150101)
            // vanilla Skill_11502 uses Params[0]=8 range / Params[1]=2 targets -> own UI.
            Add(d, 11502, PveSkillKind.MonsterTarget, true, "4格内怪物2伤+1层剑气", 1, 4, true);

            // 116「女王特权」: 获得3张临时卡牌(回合结束丢弃)
            Add(d, 11601, PveSkillKind.Self, true, "获得3张临时卡牌");

            // 121「活体书页」: 获得20031；效果牌射程+3持续1回合
            Add(d, 12102, PveSkillKind.Self, true, "获得20031，效果牌射程+3(1回合)");

            // 122「轨道轰炸」: 丢弃所有卡牌，每2张对6格内随机怪物造成一次3伤
            Add(d, 12202, PveSkillKind.Self, true, "丢全部手牌，每2张对6格内随机怪物3伤");

            // 126「连锁反应」: 自身获得10012，5格内友方获得1张(手牌<4则+1)
            Add(d, 12602, PveSkillKind.Self, true, "获得10012+1张卡牌(手牌<4再+1)");

            // 127「隐匿行动」: 指定一个怪物施加1270201+1层标记，获得标记层数*2星币
            Add(d, 12702, PveSkillKind.MonsterTarget, true, "标记怪物，星币=标记层数*2");

            // 101「网络购物」: 远程打开商店，购买卡牌
            // Vanilla Skill_10101 has no local UI: the shop window is opened from the
            // server's PVEShopBuyC2S. We build the same data a PVE shop tile builds
            // (TutorialLandPveshop) and answer the buy C2S locally (PveShopRpc).
            Add(d, 10101, PveSkillKind.Self, true, "远程商店(本地PVE商店数据+本地购买)");

            // 103「铁处女」: 无法被挑战并免疫陷阱1轮 (buff 1030101 铁壁)
            // Trap immunity cannot be modelled: this room has no LandType.Trap and no
            // trap land handler, so only the "cannot be challenged" half is hooked.
            Add(d, 10301, PveSkillKind.Self, true, "1轮无法被挑战；本地无陷阱链(已记录)");

            // 105「真的生气了」: 被动取最大值，持续1轮
            // 10511 毫无主见 fluctuates atk/def/move by -2..+2 each round; the active
            // forces the fluctuation to its maximum (+2/+2/+2) for this round.
            Add(d, 10501, PveSkillKind.Self, true, "本回合10511被动强制取最大值(+2/+2/+2)");

            // 109「过来吧你」: 拉取7格内的一个怪物到自身所在格，造成5点伤害
            Add(d, 10902, PveSkillKind.MonsterTarget, true, "7格拉怪到身边+5伤", 1, 7, true);

            // 117「能量过载」: 防御-3，移动速度+3，持续1轮
            Add(d, 11701, PveSkillKind.Self, true, "本回合防御-3、移动+3");

            // 120「远程侵入」: 远程挑战一个怪物（被动弃牌/距离>2不反击两段本地无对应钩子）
            Add(d, 12002, PveSkillKind.MonsterTarget, true, "远程发起挑战(两段细则本地无钩子)", 1, -1, true);

            // 123「白泽赐福」: 指定角色获得1230201，攻击力=治疗溢出量；获得20027并把20029转为20027
            Add(d, 12302, PveSkillKind.HeroTarget, true, "治疗溢出转攻击(1回合)+20027转化", 1, -1, true);

            // 124「降神」: 指定一个角色施加1240202，本轮自身增加目标50%攻防
            // Vanilla Skill_12402 excludes self and offline only self exists, so the own
            // UI path is used and self is selectable (推断: "指定一个角色" includes self).
            // The chase attack (1241201 consumed after the target attacks) needs a PK
            // attack hook and is not modelled.
            Add(d, 12402, PveSkillKind.HeroTarget, true, "目标50%攻防加到自身(1回合)+1240202图标", 1, -1, true);

            // 125「弱点反击」: 指定怪物施加破绽(1250201)；与摩西交战时攻防骰点变0，
            // 挑战摩西时摩西强制反击（本地 PK 骰点/反击钩子已接）。
            Add(d, 12502, PveSkillKind.MonsterTarget, true, "施加破绽：与摩西交战骰点0；挑战摩西被反击");

            // 301「网络天使」: 星币=1+新粉丝数(上限7)，粉丝>=3回复3
            Add(d, 30102, PveSkillKind.Self, true, "6格怪物变粉丝，星币1+新粉丝(<=7)，3粉丝回3");

            // 302「感情过量摄入」: 回复3021101层数生命、获得等量移动速度，回合结束-4层
            Add(d, 30201, PveSkillKind.Self, true, "按3021101层数回血+移动，回合结束-4层");

            // 303「调制饮料」: 选3张手牌按类型给一个角色效果，然后丢弃并抽等量
            Add(d, 30302, PveSkillKind.HeroTarget, true, "选3张手牌按类型回血/攻/防+换牌", 1, -1);

            // 305「飘浮魔法」: 获得3050101(移动+2，不触发陷阱/路障/战斗)
            // Only the move +2 and the buff icon are local; the trigger immunities have
            // no hook in this room (same reason as 10301).
            Add(d, 30502, PveSkillKind.Self, true, "1轮移动+2+3050101图标(触发免疫无钩子)");

            // 307「正义审判」: 6格内怪物3次1伤，获得1层3071301；目标有3071402则远程挑战
            Add(d, 30702, PveSkillKind.MonsterTarget, true, "6格怪物3x1伤+1层3071301(+追击)", 1, 6, true);

            // 119「无可阻挡」: 本回合移动骰变2d6，移动不触发战斗，经过怪物受2+自身攻击力
            // Moves: the dice is replaced in PveCoop's ThrowDiceS2C wrapper, the arrival
            // PK is suppressed and traversed monsters are hit from the MoveS2C wrapper.
            Add(d, 11902, PveSkillKind.Self, true, "本回合2d6移动、不触发战斗、经过怪物受2+攻");

            // 118「强者怜悯」: 选择1-3张手牌给予一个友方角色，获得给予牌数量的星币
            // Target = vanilla selectPlayer (excludes self); the card choice is the
            // original ShowBestowCard UI, confirmed through UseEffectCardC2S (PveSkillRpc).
            Add(d, 11802, PveSkillKind.HeroTarget, true, "选1-3张手牌给友方，获得等量星币", 1, -1);

            // 304「真正的我」: 传送至友方角色位置并双方回1血；3041201满5层则消耗并
            // 本回合攻击+当前防御。经过友方+1攻由 MoveS2C 钩子落地（每对每回合一次）。
            Add(d, 30402, PveSkillKind.HeroTarget, true, "传送到友方+双方回1血+5层防御转攻击", 1, -1, true);

            // 308「可能性」: 发现3张随机卡选1给目标；战斗牌->攻+2/伤害+1，效果牌->回2血/移动+2
            // Target = vanilla selectPlayer; then the original SelectCard UI (3 cards,
            // 1 pick) is opened and answered locally by PveSelectCardRpc.
            Add(d, 30802, PveSkillKind.HeroTarget, true, "发现3张随机卡选1给目标，按类型结算", 1, -1);

            // 306「怪力投掷」: 3格内所有怪物扔向7格内的一个地块，该地块怪物受2伤
            // LandTarget: our own land-select UI with range 7 (text) instead of the
            // vanilla Params[1]=14; the chosen node arrives as TargetNodeIds (PveSkillRpc).
            Add(d, 30602, PveSkillKind.LandTarget, true, "3格内怪物扔向7格内地块，落地怪物受2伤", 1, 7, true);

            // ---------------- summon-dependent actives (v8) ----------------
            // 11102 暗影融合: vanilla Skill_11102 opens the summon-target UI using
            // Params[0]=22222. PveSummons installs 22222 as an alias of 11111, so the
            // original UI and GetSummonById both see the shadows. Each absorbed shadow
            // gives +1 ATK for this round.
            Add(d, 11102, PveSkillKind.MonsterTarget, true, "选影子传送并吸收全部影子，每个攻击+1(本回合)", 1, -1);

            // 12902 魔域转化: land-target UI (text says 4, vanilla uses Params[0]=8).
            Add(d, 12902, PveSkillKind.LandTarget, true, "4格内生成触须并转化2格魔渊区域，激活区域内触须", 1, 4, true);

            // 13002 把酒言欢: land-target UI (text says 10, vanilla uses Params[0]=20).
            Add(d, 13002, PveSkillKind.LandTarget, true, "10格内放置葫芦饮/仙酿，自身获得1层反击", 1, 10, true);

            // ---------------- not implemented (explicitly unavailable) ----------------
            Add(d, 12802, PveSkillKind.Self, false, "冲锋移动/挟持怪物需移动链改造");

            return d;
        }

        public static PveSkillDef Get(int id)
        {
            if (_defs == null) _defs = Build();
            PveSkillDef v;
            return _defs.TryGetValue(id, out v) ? v : null;
        }

        public static bool IsImplemented(int id)
        {
            PveSkillDef v = Get(id);
            return v != null && v.Implemented;
        }

        public static string NameOf(int id)
        {
            try
            {
                string s = id.GetLocal(UIStringType.Skill);
                if (!string.IsNullOrEmpty(s)) return s;
            }
            catch { }
            return "skill" + id;
        }

        public static string DescOf(int skillId)
        {
            try
            {
                SkillInfoConfigure cfg = PveData.SkillCfg(skillId);
                if (cfg != null)
                {
                    string s = cfg.DescID.GetLocal(UIStringType.Skill);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            return "";
        }

        // Logs the whole hero book so the device log proves what is/isn't available.
        public static void DumpHeroBook(int heroId)
        {
            CharacterInfoConfigure cfg = PveData.HeroCfg(heroId);
            if (cfg == null) return;
            PveSkillDef active = Get(cfg.PveActiveSkill);
            PveLog.W("[hero-book] hero=" + heroId + " active=" + cfg.PveActiveSkill + " " + NameOf(cfg.PveActiveSkill)
                + " -> " + (active == null ? "not-in-book" : (active.Implemented ? "IMPLEMENTED" : "UNAVAILABLE: " + active.Note))
                + " | kind=" + (active == null ? "-" : active.Kind.ToString()));
            RepeatedField<int> passives = cfg.PvePassiveSkills;
            for (int i = 0; i < passives.Count; i++)
            {
                PveLog.W("[hero-book] hero=" + heroId + " passive=" + passives[i] + " " + NameOf(passives[i])
                    + " -> " + (PvePlayerPassives.IsImplemented(passives[i])
                        ? "IMPLEMENTED"
                        : "UNAVAILABLE: " + PvePlayerPassives.NoteOf(passives[i])));
            }
        }
    }

    // ------------------------------------------------------------------
    // Skill effect output: every number goes through the original
    // UpdateHeroAttrS2C{ Cause=Skill } path so the vanilla Skill_<id>
    // presentation (SkillAttrChange) still runs.
    // ------------------------------------------------------------------
    public static class PvePlayerSkillFx
    {
        public static UpdateHeroAttrS2C New(long casterId, int skillId)
        {
            return new UpdateHeroAttrS2C
            {
                PlayerId = casterId,
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Skill, Id = skillId }
            };
        }

        public static void Hp(UpdateHeroAttrS2C msg, long pid, int change, int skillId, string why)
        {
            if (msg == null || change == 0) return;
            if (change < 0)
            {
                int reduced = PvePlayerSkills.ReduceIncomingDamage(pid, -change);
                if (reduced != -change)
                {
                    PveLog.W("[passive] 30613 skill damage " + (-change) + " -> " + reduced + " for " + pid);
                    change = -reduced;
                    if (change == 0) return;
                }
            }
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetHpUpdate(pid, change));
            PveLog.W("[skill-fx] " + skillId + " hp " + pid + " " + (change > 0 ? "+" : "") + change + " (" + why + ")");
        }

        public static void Gold(UpdateHeroAttrS2C msg, long pid, int change, int skillId, string why)
        {
            if (msg == null || change == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetGoldUpdate(pid, change));
            PveLog.W("[skill-fx] " + skillId + " gold " + pid + " " + (change > 0 ? "+" : "") + change + " (" + why + ")");
        }

        public static void Atk(UpdateHeroAttrS2C msg, long pid, int change, int skillId, string why)
        {
            if (msg == null || change == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetAtkUpdate(pid, change));
            PveLog.W("[skill-fx] " + skillId + " atk " + pid + " " + (change > 0 ? "+" : "") + change + " (" + why + ")");
        }

        public static void Def(UpdateHeroAttrS2C msg, long pid, int change, int skillId, string why)
        {
            if (msg == null || change == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetDefUpdate(pid, change));
            PveLog.W("[skill-fx] " + skillId + " def " + pid + " " + (change > 0 ? "+" : "") + change + " (" + why + ")");
        }

        public static void Cure(UpdateHeroAttrS2C msg, long pid, int change, int skillId, string why)
        {
            if (msg == null || change == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetCureUpdate(pid, change));
            PveLog.W("[skill-fx] " + skillId + " cure " + pid + " " + (change > 0 ? "+" : "") + change + " (" + why + ")");
        }

        public static void Card(UpdateHeroAttrS2C msg, long pid, int cardId, bool temp, int skillId, string why)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (msg == null || pd == null || cardId == 0) return;
            // 12612 (10012->10013 in 真龙形态) / 12812 (20010->20033): every card-gain
            // path, including skill-granted cards, must run the owner's conversion.
            cardId = PvePlayerPassives.TransformCard(pid, cardId);
            pd.cardContainer._HandCards.Add(HandCardData.GetTutorialHandCardData(cardId, temp));
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetCardUpdate(pid, pd.cardContainer._CardInfos));
            PveLog.W("[skill-fx] " + skillId + " card " + pid + " +" + cardId + (temp ? "(temp)" : "") + " (" + why + ")");
        }

        public static void Cards(UpdateHeroAttrS2C msg, long pid, List<int> cardIds, bool temp, int skillId, string why)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (msg == null || pd == null || cardIds == null || cardIds.Count == 0) return;
            for (int i = 0; i < cardIds.Count; i++)
            {
                int cid = PvePlayerPassives.TransformCard(pid, cardIds[i]);
                pd.cardContainer._HandCards.Add(HandCardData.GetTutorialHandCardData(cid, temp));
            }
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetCardUpdate(pid, pd.cardContainer._CardInfos));
            PveLog.W("[skill-fx] " + skillId + " cards " + pid + " +" + cardIds.Count + " (" + why + ")");
        }

        // Same as Card/Cards but the hand was already mutated by the caller.
        public static void CardFromHand(UpdateHeroAttrS2C msg, long pid, int skillId, string why)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (msg == null || pd == null) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            msg.EffectDatas.Add(cm.GetCardUpdate(pid, pd.cardContainer._CardInfos));
            PveLog.W("[skill-fx] " + skillId + " hand-sync " + pid + " hand=" + pd.cardContainer._HandCards.Count + " (" + why + ")");
        }

        // Sends the message through the original callback. If the callback refused to
        // apply (scene/room guard) the numbers are forced through UpdateAllHeroAttr so a
        // locally resolved skill can never silently do nothing.
        public static async UniTask Send(UpdateHeroAttrS2C msg, int skillId, string why)
        {
            if (msg == null || msg.EffectDatas.Count == 0)
            {
                PveLog.W("[skill-fx] " + why + " no effect data");
                return;
            }
            try
            {
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                await cm.CreateUpdateAttrData(msg);
                await EnsureApplied(msg, skillId, why);
            }
            catch (Exception e)
            {
                PveLog.W("[skill-fx] " + skillId + " send EX " + e.GetType().Name + " " + e.Message);
                try
                {
                    await SimpleSingletonProvider<GameLogicManager>.inst.battle.UpdateAllHeroAttr(msg.EffectDatas);
                    await SimpleSingletonProvider<GameLogicManager>.inst.battle.UpdateOtherHeroAttr();
                }
                catch (Exception e2) { PveLog.W("[skill-fx] force apply EX " + e2.Message); }
            }
        }

        private static async UniTask EnsureApplied(UpdateHeroAttrS2C msg, int skillId, string why)
        {
            bool ok = true;
            for (int i = 0; i < msg.EffectDatas.Count; i++)
            {
                HeroAttrEffect e = msg.EffectDatas[i];
                BattlePlayerData pd = PveData.PD(e.PlayerId);
                if (pd == null) continue;
                if (e.Hp != null && pd.Property.HP.Value != e.Hp.CurrHp) ok = false;
                else if (e.Gold != null && pd.Property.gold.Value != e.Gold.CurrGold) ok = false;
                else if (e.Atk != null && pd.Property.ATK.Value != e.Atk.CurrAtk) ok = false;
                else if (e.Def != null && pd.Property.DEF.Value != e.Def.CurrDef) ok = false;
                else if (e.Card != null && pd.cardContainer._HandCards.Count != e.Card.Cards.Count) ok = false;
            }
            if (ok) return;
            PveLog.W("[skill-fx] " + skillId + " original callback skipped (" + why + "), forcing attribute apply");
            BattleLogic battle = SimpleSingletonProvider<GameLogicManager>.inst.battle;
            await battle.UpdateAllHeroAttr(msg.EffectDatas);
            await battle.UpdateOtherHeroAttr();
        }
    }

    // ------------------------------------------------------------------
    // Active skill runtime: availability, target UI, local resolution.
    // ------------------------------------------------------------------
    public static class PvePlayerSkills
    {
        // 10601 嘬你一口: round the lifesteal was armed in
        private static readonly Dictionary<long, int> LifestealRound = new Dictionary<long, int>();
        // 11402 虚弱印记: monster -> round the +1 damage mark expires
        private static readonly Dictionary<long, int> MarkExpireRound = new Dictionary<long, int>();
        // 11402: monster -> hero who applied the weak-point mark (kill reward goes to 蓝海晴)
        private static readonly Dictionary<long, long> WeakMarkSource = new Dictionary<long, long>();
        private static readonly Dictionary<long, int> LastDec125Round = new Dictionary<long, int>();
        // 11502 剑气 stacks (1150101), atk +1 each, max 3
        private static readonly Dictionary<long, int> SlashStacks = new Dictionary<long, int>();
        // 10702 / 10712 鼠鼠护盾: player -> def bonus currently applied
        private static readonly Dictionary<long, int> ShieldDef = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> ShieldRound = new Dictionary<long, int>();
        // shield -> buff id that must be removed together with the number (icon fix)
        private static readonly Dictionary<long, int> ShieldBuff = new Dictionary<long, int>();
        // temporary attributes armed by a skill for "this round"
        private static readonly Dictionary<long, int> TempAtkDelta = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> TempAtkRound = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> TempDefDelta = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> TempDefRound = new Dictionary<long, int>();
        // 10401 出牌数+1 / 12102 射程+3: original value to restore at round start
        private static readonly Dictionary<long, int> BaseCardMax = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> BaseCardDist = new Dictionary<long, int>();
        // 11212 治愈层数 (only to log), 11312 养精蓄锐 stack
        private static readonly Dictionary<long, int> CalmStacks = new Dictionary<long, int>();
        // passive bookkeeping
        private static readonly Dictionary<long, int> LastDamageRound = new Dictionary<long, int>();
        private static readonly Dictionary<long, bool> NoDamageAtk = new Dictionary<long, bool>();
        private static readonly Dictionary<long, bool> LowHpAtk = new Dictionary<long, bool>();
        private static readonly Dictionary<long, int> MoveAccum = new Dictionary<long, int>();
        private static readonly Dictionary<long, bool> MoveAlternate = new Dictionary<long, bool>();
        private static readonly Dictionary<long, bool> ChallengedLastRound = new Dictionary<long, bool>();
        private static readonly Dictionary<long, bool> ChallengeThisRound = new Dictionary<long, bool>();

        private static readonly HashSet<int> NotifiedUnimplemented = new HashSet<int>();

        // Extra arguments collected by the original skill UI (PveSkillRpc), only valid
        // while ApplyEffect resolves that release.
        public static PveSkillCtx PendingCtx;

        // 30802 可能性: the original SelectCard UI (3 random cards, pick 1) is opened
        // after the target confirm; the chosen card id arrives through PveSelectCardRpc.
        public static PveSkill PendingDiscoverSkill;
        public static long PendingDiscoverSn;
        public static List<long> PendingDiscoverTargets;
        public static int PendingDiscoverCard;

        // 11902 无可阻挡: round in which the buff is active (also read by PveCoop's
        // ThrowDiceS2C / MoveS2C wrappers). 0 = inactive.
        public static readonly Dictionary<long, int> UnstoppableRound = new Dictionary<long, int>();

        // 30201: round in which 4 stacks of 3021101 must be removed (text: 回合结束时)
        private static readonly Dictionary<long, int> Pending30201Dec = new Dictionary<long, int>();
        // 12002 远程侵入: attacker -> target while the remote challenge is resolving.
        // Only used to implement the two clauses that differ from a normal challenge:
        //   * 12012's "discard after own challenge" is suppressed for this battle;
        //   * when the target is more than 2 lands away, FightBack is forced off.
        private static readonly Dictionary<long, long> Remote12002Target = new Dictionary<long, long>();
        private static readonly HashSet<string> Remote12002NoCounter = new HashSet<string>();

        private static bool _hooked;
        private static bool _active;
        private static bool _guardExtraDamage;

        public const int ShieldBuffSkill = 1071102;   // 10702 鼠鼠护盾 icon (client Buff table)
        public const int ShieldBuffPassive = 1071101; // 10712 鼠鼠护盾 icon
        public const int SlashBuff = 1150101;         // 剑气
        public const int CalmBuff = 1131201;          // 养精蓄锐
        public const int ShieldValue = 99;            // STRSkill 107020: 下次受到伤害 -99

        public static bool Active { get { return _active; } }

        // Current room round (PveSkillExtra / passives need it too).
        public static int RoundNow { get { return Round(); } }

        // Book lookup without touching the state machine (used by the C2S bridge).
        public static bool IsBookImplemented(int skillId) { return PveSkillTable.IsImplemented(skillId); }

        public static void BeginRemote12002(long attacker, long target, bool noCounter)
        {
            Remote12002Target[attacker] = target;
            if (noCounter) Remote12002NoCounter.Add(attacker + ":" + target);
        }

        public static void EndRemote12002(long attacker, long target)
        {
            long cur;
            if (Remote12002Target.TryGetValue(attacker, out cur) && cur == target)
                Remote12002Target.Remove(attacker);
            Remote12002NoCounter.Remove(attacker + ":" + target);
        }

        public static bool IsRemote12002Active(long attacker, long target)
        {
            long cur;
            return Remote12002Target.TryGetValue(attacker, out cur) && cur == target;
        }

        public static bool ConsumeRemote12002NoCounter(long attacker, long target)
        {
            return Remote12002NoCounter.Remove(attacker + ":" + target);
        }

        private static readonly Action<HeroHpChangeS2C, bool> HpListener = OnHpChanged;
        private static readonly Action<long, int, int, bool> DiceListener = OnDice;

        // ---------------- lifecycle ----------------

        public static void OnSceneStart()
        {
            ResetState();
            _active = true;
            InstallHooks();
            PvePlayerPassives.ResetState();
            PveSkillExtra.Reset();
            PveSummons.Reset();
            // Local "server" bridges: skills whose original UI posts extra arguments
            // (hand cards / land ids / dice) and the PVE shop buy request.
            PveSkillRpc.Install();
            PveShopRpc.Install();
            PveSelectCardRpc.Install();
            PveCardHook.Install();
        }

        public static void ResetState()
        {
            LifestealRound.Clear();
            MarkExpireRound.Clear();
            WeakMarkSource.Clear();
            LastDec125Round.Clear();
            SlashStacks.Clear();
            ShieldDef.Clear();
            ShieldRound.Clear();
            ShieldBuff.Clear();
            TempAtkDelta.Clear();
            TempAtkRound.Clear();
            TempDefDelta.Clear();
            TempDefRound.Clear();
            BaseCardMax.Clear();
            BaseCardDist.Clear();
            CalmStacks.Clear();
            LastDamageRound.Clear();
            NoDamageAtk.Clear();
            LowHpAtk.Clear();
            MoveAccum.Clear();
            MoveAlternate.Clear();
            ChallengedLastRound.Clear();
            ChallengeThisRound.Clear();
            NotifiedUnimplemented.Clear();
            PendingCtx = null;
            Pending30201Dec.Clear();
            Remote12002Target.Clear();
            Remote12002NoCounter.Clear();
            PendingDiscoverSkill = null;
            PendingDiscoverSn = 0L;
            PendingDiscoverTargets = null;
            PendingDiscoverCard = 0;
            UnstoppableRound.Clear();
            _guardExtraDamage = false;
            _active = false;
        }

        public static void InstallHooks()
        {
            if (_hooked) return;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.battle == null || glm.battle.signal == null) return;
                glm.battle.signal.playerHpChange.AddListener(HpListener);
                glm.battle.signal.ThrowDice.AddListener(DiceListener);
                _hooked = true;
                PveLog.W("[hero-hooks] installed player skill hooks (playerHpChange + ThrowDice)");
            }
            catch (Exception e) { PveLog.W("[hero-hooks] install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void UninstallHooks()
        {
            if (!_hooked) return;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm != null && glm.battle != null && glm.battle.signal != null)
                {
                    glm.battle.signal.playerHpChange.RemoveListener(HpListener);
                    glm.battle.signal.ThrowDice.RemoveListener(DiceListener);
                }
            }
            catch (Exception e) { PveLog.W("[hero-hooks] uninstall EX " + e.Message); }
            _hooked = false;
        }

        private static int Round()
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
            return room == null ? 0 : room.Round;
        }

        // ---------------- availability ----------------

        public static bool Usable(PveSkill skill, long playerId)
        {
            if (!_active || skill == null) return false;
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return false;
            PveSkillDef def = PveSkillTable.Get(skill.skillId);
            if (def == null || !def.Implemented)
            {
                if (_active) NotifyUnavailable(skill.skillId, def);
                return false;
            }
            if (pd.Property.activeSkillCD.Value != 0) return false;
            if (def.Kind == PveSkillKind.Self) return true;
            if (def.Kind == PveSkillKind.LandTarget)
            {
                if (def.Id != 30602) return true;
                // 30602 needs at least one monster within 3 lands to throw.
                int selfLand = pd.CharacterInst != null && pd.CharacterInst.standLand != null
                    ? pd.CharacterInst.standLand.Id : -1;
                foreach (BattlePlayerData m in PveBoard.Monsters())
                {
                    if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                    if (m.Property.HP.Value <= 0) continue;
                    if (selfLand >= 0 && PveBoard.Distance(selfLand, m.CharacterInst.standLand.Id) <= 3) return true;
                }
                return false;
            }

            if (!def.OwnTargetUi && skill.HasVanilla && skill.OwnsTargetUi)
            {
                // The vanilla class knows its own range/count filter; trust it so the
                // target list it opens itself is never empty.
                try { return skill.VanillaUsable(playerId); }
                catch (Exception e)
                {
                    PveLog.W("[hero-skill] vanilla usable EX " + skill.skillId + " " + e.Message);
                    return false;
                }
            }
            return Candidates(def, pd).Count > 0;
        }

        private static void NotifyUnavailable(int skillId, PveSkillDef def)
        {
            if (NotifiedUnimplemented.Contains(skillId)) return;
            NotifiedUnimplemented.Add(skillId);
            string name = PveSkillTable.NameOf(skillId);
            string note = def == null ? "未收录" : def.Note;
            string text = "本英雄主动技「" + name + "」本地未实现：" + note + "（本局不可用）";
            PveLog.W("[hero-skill] " + text);
            try { SimpleSingletonProvider<UIManager>.inst.systemTips.ShowTips(text, 4f); }
            catch (Exception e) { PveLog.W("[hero-skill] tip fail " + e.Message); }
        }

        private static List<long> Candidates(PveSkillDef def, BattlePlayerData self)
        {
            List<long> list = new List<long>();
            if (def.Kind == PveSkillKind.HeroTarget)
            {
                list.AddRange(PvePlayerTargets.Heroes(self, def));
            }
            else if (def.Kind == PveSkillKind.MonsterTarget)
            {
                list.AddRange(PvePlayerTargets.Monsters(self, def));
            }
            return list;
        }

        // ---------------- release ----------------

        // Called from PveSkill.SkillReleaseAction (player pressed the skill button).
        public static void BeginRelease(PveSkill skill, long actionSn)
        {
            try
            {
                // keep the local C2S bridges installed even if the RPC manager was not
                // ready during scene start (idempotent).
                PveSkillRpc.Install();
                PveShopRpc.Install();
                PveSelectCardRpc.Install();
                PveCardHook.Install();
                if (skill == null || !_active)
                {
                    PveLog.W("[hero-skill] release ignored: skill frame not active");
                    SafeRestoreCardPhase();
                    return;
                }
                PveSkillDef def = PveSkillTable.Get(skill.skillId);
                if (def == null || !def.Implemented)
                {
                    NotifyUnavailable(skill.skillId, def);
                    SafeRestoreCardPhase();
                    return;
                }
                BattlePlayerData self = PveData.Self();
                if (self == null || self.CharacterInst == null)
                {
                    PveLog.W("[hero-skill] release ignored: no self character");
                    SafeRestoreCardPhase();
                    return;
                }
                PveLog.W("[hero-skill] press " + skill.skillId + " " + def.Name
                    + " kind=" + def.Kind + " ownUi=" + def.OwnTargetUi
                    + " vanilla=" + (skill.HasVanilla ? "yes" : "no") + "/" + (skill.OwnsTargetUi ? "ui" : "no-ui")
                    + " sn=" + actionSn);

                if (def.Kind != PveSkillKind.Self && !def.OwnTargetUi && skill.HasVanilla && skill.OwnsTargetUi)
                {
                    PveLog.W("[hero-skill] " + skill.skillId + " opens original target ui");
                    skill.VanillaRelease(actionSn);
                    return;
                }
                if (def.Kind == PveSkillKind.Self)
                {
                    PveSkillLocal.Release(skill, actionSn, null);
                    return;
                }
                if (def.Kind == PveSkillKind.LandTarget)
                {
                    OpenLandSelect(skill, self, actionSn, Mathf.Max(1, def.Range));
                    return;
                }

                List<long> targets = Candidates(def, self);
                if (targets.Count == 0)
                {
                    PveLog.W("[hero-skill] " + skill.skillId + " no candidate target");
                    try { SimpleSingletonProvider<UIManager>.inst.systemTips.ShowTips("没有可选目标", 2f); } catch { }
                    SafeRestoreCardPhase();
                    return;
                }
                RepeatedField<long> field = new RepeatedField<long>();
                for (int i = 0; i < targets.Count; i++) field.Add(targets[i]);
                if (def.Kind == PveSkillKind.HeroTarget)
                {
                    SimpleSingletonProvider<GameLogicManager>.inst.action.playerAction = PlayerActionEnum.CHOOSETARGET_SKILL;
                    SimpleSingletonProvider<GameLogicManager>.inst.card.signal.selectPlayer
                        .Dispatch(skill.skillId, field, Mathf.Max(1, def.TargetCount));
                    PveLog.W("[hero-skill] " + skill.skillId + " hero target ui candidates=[" + string.Join(",", targets) + "]");
                }
                else
                {
                    SimpleSingletonProvider<UIManager>.inst.battleSelectMonster
                        .ShowSkillVailMonsterTarget(field, skill.skillId, Mathf.Max(1, def.TargetCount), actionSn);
                    PveLog.W("[hero-skill] " + skill.skillId + " monster target ui candidates=[" + string.Join(",", targets) + "]");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] begin EX " + e.GetType().Name + " " + e.Message);
                SafeRestoreCardPhase();
            }
        }

        // The hand panel is locked by HandCardPanel.ForbidOperate before
        // SkillReleaseAction. On every "cannot release" path the original reset
        // signal is dispatched so the card phase (and the move button) come back.
        private static void SafeRestoreCardPhase()
        {
            try
            {
                SimpleSingletonProvider<GameLogicManager>.inst.card.signal.resetCardList.Dispatch();
                SimpleSingletonProvider<GameLogicManager>.inst.card.signal.closeSelectPlayer.Dispatch();
                SimpleSingletonProvider<GameLogicManager>.inst.action.playerAction = PlayerActionEnum.NONE;
                PveLog.W("[hero-skill] card phase restored");
            }
            catch (Exception e) { PveLog.W("[hero-skill] restore EX " + e.Message); }
        }

        // Land-target skills (30602): open the original land selection window with the
        // range from the skill TEXT. The confirmed node id comes back through
        // UseEffectCardC2S.TargetNodeIds (PveSkillRpc).
        private static void OpenLandSelect(PveSkill skill, BattlePlayerData self, long actionSn, int range)
        {
            try
            {
                SimpleSingletonProvider<GameLogicManager>.inst.action.playerAction = PlayerActionEnum.CHOOSETARGET_SKILL;
                OpenLandSelectAsync(skill.skillId, actionSn, range).Forget();
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] land ui EX " + skill.skillId + " " + e.GetType().Name + " " + e.Message);
                SafeRestoreCardPhase();
            }
        }

        private static async UniTask OpenLandSelectAsync(int skillId, long actionSn, int range)
        {
            try
            {
                await SimpleSingletonProvider<UIManager>.inst.cardWindow.ShowCard();
                SimpleSingletonProvider<UIManager>.inst.cardWindow
                    .RefreshSkill_SelectLand(skillId, 1, range, actionSn);
                PveLog.W("[hero-skill] " + skillId + " land target ui range=" + range + " sn=" + actionSn);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] land ui async EX " + skillId + " " + e.GetType().Name + " " + e.Message);
                SafeRestoreCardPhase();
            }
        }

        // ---------------- effects ----------------

        public static async UniTask ApplyEffect(int skillId, BattlePlayerData self, List<long> targets)
        {
            try
            {
                PveSkillDef def = PveSkillTable.Get(skillId);
                long me = self.player.Id;
                List<long> t = targets == null ? new List<long>() : targets;
                PveLog.W("[hero-skill] apply " + skillId + " self=" + me + " targets=[" + string.Join(",", t) + "]");
                // 11313 心意相连: 使用主动技能时，姬梦朝(113)获得1张20027
                if (PvePlayerPassives.Has(self, 11313))
                {
                    PveLog.W("[passive] 11313 active skill used -> card 20027 for " + me);
                    PveData.GiveCard(me, 20027, "11313 心意相连", 11313).Forget();
                }
                switch (skillId)
                {
                    case 10201: // 本回合停留后额外触发1次事件
                        PveWorld.ExtraEvent[me] = true;
                        PveLog.W("[hero-skill] 10201 armed extra event for " + me);
                        break;

                    case 10702: // 目标获得1张卡牌 + 鼠鼠护盾
                        await Do10702(self, t);
                        break;

                    case 10401: // 本回合出牌数+1
                        await Do10401(self);
                        break;

                    case 10601: // HP>50% 自伤3；本回合战斗伤害回复50%
                        await Do10601(self);
                        break;

                    case 10801: // 丢弃全部手牌，抽原数量+1
                        await DoDiscardAndDraw(self, 10801);
                        break;

                    case 11002: // 随机获得 20002 / 20014
                    {
                        int[] pool = new int[] { 20002, 20014 };
                        int cardId = pool[UnityEngine.Random.Range(0, pool.Length)];
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Card(msg, me, cardId, false, skillId, "大吃特吃随机卡");
                        await PvePlayerSkillFx.Send(msg, skillId, "11002");
                        Tip("大吃特吃：获得卡牌 " + cardId);
                        break;
                    }

                    case 11202: // 目标 +3 层治愈
                    {
                        long target = PickTarget(t, me);
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Cure(msg, target, 3, skillId, "治愈粘液");
                        await PvePlayerSkillFx.Send(msg, skillId, "11202");
                        Tip("治愈粘液：目标获得3层治愈");
                        break;
                    }

                    case 11302: // 回复2生命；有养精蓄锐时本回合攻击+4
                    {
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Hp(msg, me, 2, skillId, "运功回血");
                        int calm = Stack(CalmStacks, me);
                        if (calm > 0)
                        {
                            PvePlayerSkillFx.Atk(msg, me, 4, skillId, "运功+养精蓄锐");
                            ArmTempAtk(me, 4);
                        }
                        await PvePlayerSkillFx.Send(msg, skillId, "11302");
                        Tip("运功：回复2生命" + (calm > 0 ? "，本回合攻击+4" : ""));
                        break;
                    }

                    case 11402: // 指定怪物：受伤+1 持续2回合，击倒+3星币
                    {
                        long m = PickTarget(t, me);
                        if (m == 0) { PveLog.W("[hero-skill] 11402 no monster target"); break; }
                        MarkExpireRound[m] = Round() + 2;
                        WeakMarkSource[m] = me;
                        // The official skill grants buff 1140102 (also the visible icon).
                        // Its "+1 damage taken / +3 gold to 蓝海晴 on defeat" is resolved by
                        // OnMonsterDamaged + Handle11402Kill.
                        await PveBuff.Remove(m, 1140102, "11402 重新施加");
                        await PveBuff.Insert(m, 1140102, 1, 11402, 0);
                        Tip("虚弱印记：目标受伤+1（2回合），击倒后蓝海晴+3星币");
                        PveLog.W("[hero-skill] 11402 mark monster " + m + " until round " + MarkExpireRound[m]
                            + " source=" + me + " buff=1140102");
                        break;
                    }

                    case 11502: // 4格内怪物 2 伤 + 1 层剑气
                    {
                        long m = PickTarget(t, me);
                        if (m == 0) { PveLog.W("[hero-skill] 11502 no monster target"); break; }
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Hp(msg, m, -2, skillId, "樱花裂空斩");
                        int slashDelta = AddSlashLayer(me);
                        if (slashDelta > 0)
                            PvePlayerSkillFx.Atk(msg, me, slashDelta, skillId, "剑气新增层攻击");
                        await PvePlayerSkillFx.Send(msg, skillId, "11502");
                        // icon: 剑气 1150101 (UT_Buff_115) with the real stack count
                        if (slashDelta > 0)
                            await PveSkillExtra.AddBuffStack(me, SlashBuff, 1, 11502, 0);
                        Tip("樱花裂空斩：2点伤害，剑气 " + Stack(SlashStacks, me) + " 层");
                        break;
                    }

                    case 11601: // 3 张临时卡牌
                    {
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(3);
                        List<int> ids = new List<int>();
                        for (int i = 0; i < drawn.Count; i++) ids.Add(drawn[i].CardId);
                        PvePlayerSkillFx.Cards(msg, me, ids, true, skillId, "女王特权临时牌");
                        await PvePlayerSkillFx.Send(msg, skillId, "11601");
                        Tip("女王特权：获得3张临时卡牌");
                        break;
                    }

                    case 12102: // 获得 20031；效果牌射程+3
                    {
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Card(msg, me, 20031, false, skillId, "活体书页");
                        int baseDist = self.player.Hero.CardDistance;
                        if (!BaseCardDist.ContainsKey(me)) BaseCardDist[me] = baseDist;
                        int cur = self.Property.CardAddDistance.Value;
                        msg.EffectDatas.Add(new HeroAttrEffect
                        {
                            PlayerId = me,
                            CardDistance = new CardDistanceChangeS2C { PlayerId = me, CurrDistance = cur + 3 }
                        });
                        PveLog.W("[skill-fx] 12102 card distance " + cur + " -> " + (cur + 3));
                        await PvePlayerSkillFx.Send(msg, skillId, "12102");
                        Tip("活体书页：获得20031，射程+3（本回合）");
                        break;
                    }

                    case 12202: // 丢弃所有卡牌，每2张对6格内随机怪物3伤
                        await Do12202(self);
                        break;

                    case 12602: // 自身获得10012；5格内所有友方角色各获得1张，手牌<4则再+1
                    {
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        // 12612: while 1261204 (真龙形态) is up, gained 10012 becomes 10013.
                        int selfCard = PvePlayerPassives.TransformCard(me, 10012);
                        PvePlayerSkillFx.Card(msg, me, selfCard, false, skillId, "连锁反应专属牌");
                        int selfLand = self.CharacterInst != null && self.CharacterInst.standLand != null
                            ? self.CharacterInst.standLand.Id : -1;
                        List<BattlePlayerData> recipients = new List<BattlePlayerData>();
                        foreach (BattlePlayerData h in PveBoard.Heroes())
                        {
                            if (h == null || h.cardContainer == null) continue;
                            if (selfLand >= 0)
                            {
                                if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                                if (PveBoard.Distance(selfLand, h.CharacterInst.standLand.Id) > 5) continue;
                            }
                            recipients.Add(h);
                        }
                        int granted = 0;
                        foreach (BattlePlayerData h in recipients)
                        {
                            long tp = h.player.Id;
                            int before = h.cardContainer._HandCards.Count;
                            int draws = 1 + (before < 4 ? 1 : 0);
                            for (int i = 0; i < draws; i++)
                            {
                                List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>()
                                    .cardManager.TryGetCards(1);
                                if (drawn.Count == 0) break;
                                int cid = PvePlayerPassives.TransformCard(tp, drawn[0].CardId);
                                PvePlayerSkillFx.Card(msg, tp, cid, false, skillId, "连锁反应");
                                if (tp != me) PvePlayerPassives.OnCardGiven(me, tp, cid, "12602");
                                granted++;
                            }
                        }
                        await PvePlayerSkillFx.Send(msg, skillId, "12602");
                        Tip("连锁反应：获得" + selfCard + "，5格内" + recipients.Count
                            + "名友方获得" + granted + "张卡牌");
                        break;
                    }

                    case 12702: // 标记怪物 + 星币=标记层数*2
                    {
                        long m = PickTarget(t, me);
                        if (m == 0) { PveLog.W("[hero-skill] 12702 no monster target"); break; }
                        BattlePlayerData mp = PveData.PD(m);
                        int old = mp.Property.MarkCount.property.Value;
                        int now = old + 1;
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        msg.EffectDatas.Add(new HeroAttrEffect
                        {
                            PlayerId = m,
                            MarkNum = new HeroMarkNumChangeS2C
                            {
                                PlayerId = m, ChangeNum = 1, OriNum = old, CurrNum = now
                            }
                        });
                        mp.Property.MarkCount.UpdateProperty(now);
                        PvePlayerSkillFx.Gold(msg, me, now * 2, skillId, "隐匿行动标记换星币");
                        await PvePlayerSkillFx.Send(msg, skillId, "12702");
                        Tip("隐匿行动：标记 " + now + " 层，获得 " + (now * 2) + " 星币");
                        break;
                    }

                    // ---------------- batch 2 (PvePlayerSkillsExtra.cs) ----------------

                    case 10101: // 网络购物: 远程打开商店
                        await PveSkillExtra.OpenRemoteShop(self);
                        break;

                    case 10301: // 铁处女: 1轮无法被挑战；未触发被动时额外获得被动效果
                        PveSkillExtra.ArmIronMaiden(me);
                        await PveBuff.Insert(me, 1030101, 1, 10301, 1);
                        if (PvePlayerPassives.Has(self, 10311))
                        {
                            bool applied;
                            NoDamageAtkMap.TryGetValue(me, out applied);
                            if (!applied)
                            {
                                NoDamageAtkMap[me] = true;
                                PveData.AddAttr(me, 3, 0, "10301 铁处女额外获得鼓起勇气").Forget();
                                await PveBuff.Insert(me, 1031101, 1, 10301, 0);
                                PveLog.W("[hero-skill] 10301 passive not active -> +3 atk (1031101)");
                            }
                            else
                            {
                                PveLog.W("[hero-skill] 10301 passive already active (1031101)");
                            }
                        }
                        Tip("铁处女：1轮内无法被挑战");
                        break;

                    case 10501: // 真的生气了: 被动取最大值
                        PveSkillExtra.ArmFluxMax(me);
                        PveSkillExtra.ApplyFlux(me, true, "10501 真的生气了");
                        // 1050101 has no Icon/IsShow in the official Buff table -> the icon
                        // cannot be drawn; see skillwork/技能补全-交接.md.
                        PveLog.W("[hero-skill] 10501 buff 1050101 has no official icon, icon skipped");
                        Tip("真的生气了：本回合被动浮动取最大值(+2/+2/+2)");
                        break;

                    case 10902: // 过来吧你
                    {
                        long m = PickTarget(t, me);
                        if (m == 0 || m == me) { PveLog.W("[hero-skill] 10902 no monster target"); break; }
                        await PveSkillExtra.PullMonster(self, m, 5);
                        break;
                    }

                    case 11701: // 能量过载: 防御-3 移动+3
                    {
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Def(msg, me, -3, skillId, "能量过载");
                        await PvePlayerSkillFx.Send(msg, skillId, "11701");
                        ArmTempAttr(me, 0, -3);
                        PveSkillExtra.AddMovePointThisRound(me, 3, "11701 能量过载");
                        // 1170101 has no official Icon -> icon cannot be drawn.
                        Tip("能量过载：防御-3，移动速度+3（本回合）");
                        break;
                    }

                    case 12002: // 远程侵入: 远程挑战一个怪物
                    {
                        long m = PickTarget(t, me);
                        if (m == 0 || m == me) { PveLog.W("[hero-skill] 12002 no monster target"); break; }
                        await PveSkillExtra.RemoteChallenge(me, m, "12002 远程侵入", true);
                        Tip("远程侵入：发起远程挑战");
                        break;
                    }

                    case 12302: // 白泽赐福
                    {
                        long target = PickTarget(t, me);
                        await PveBuff.Insert(target, 1230201, 1, 12302, 1);
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        PvePlayerSkillFx.Card(msg, me, 20027, false, skillId, "白泽赐福");
                        int converted = ConvertHandCard(self, 20029, 20027);
                        if (converted > 0)
                            PvePlayerSkillFx.CardFromHand(msg, me, skillId, "20029->20027 x" + converted);
                        await PvePlayerSkillFx.Send(msg, skillId, "12302");
                        PveSkillExtra.ApplyOverflowBonus(target, "白泽赐福");
                        Tip("白泽赐福：获得20027，转化" + converted + "张20029，溢出治疗转攻击");
                        break;
                    }

                    case 12402: // 降神
                    {
                        long target = PickTarget(t, me);
                        await PveSkillExtra.Do12402(self, target);
                        break;
                    }

                    case 12502: // 破绽: 与摩西交战时攻防骰点变0，挑战摩西时被反击
                    {
                        long m = PickTarget(t, me);
                        if (m == 0) { PveLog.W("[hero-skill] 12502 no monster target"); break; }
                        await PveBuff.Insert(m, 1250201, 1, 12502, 0);
                        Tip("弱点反击：目标获得破绽");
                        PveLog.W("[hero-skill] 12502 破绽 applied to monster " + m);
                        break;
                    }

                    case 30102: // 网络天使
                        await PveSkillExtra.Do30102(self);
                        break;

                    case 30201: // 感情过量摄入
                    {
                        int stacks = Mathf.Max(0, PveSkillExtra.BuffProgress(me, 3021101));
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
                        if (stacks > 0)
                            PvePlayerSkillFx.Hp(msg, me, stacks, skillId, "感情过量摄入回血");
                        if (msg.EffectDatas.Count > 0)
                            await PvePlayerSkillFx.Send(msg, skillId, "30201");
                        if (stacks > 0)
                        {
                            PveSkillExtra.AddMovePointThisRound(me, stacks, "30201 感情过量摄入");
                            Pending30201Dec[me] = Round();
                        }
                        Tip("感情过量摄入：按" + stacks + "层回血并获得等量移动");
                        break;
                    }

                    case 30302: // 调制饮料
                    {
                        long target = PickTarget(t, me);
                        PveSkillCtx ctx = PendingCtx;
                        if (ctx == null || ctx.CardGuids.Count == 0)
                        {
                            PveLog.W("[hero-skill] 30302 missing selected hand cards");
                            break;
                        }
                        await PveSkillExtra.Do30302(self, target, ctx.CardGuids);
                        break;
                    }

                    case 30502: // 飘浮魔法
                        await PveBuff.Insert(me, 3050101, 1, 30502, 1);
                        PveSkillExtra.ArmFloat(me);
                        PveSkillExtra.AddMovePointThisRound(me, 2, "30502 飘浮魔法");
                        Tip("飘浮魔法：移动+2，获得飘浮（1轮）");
                        break;

                    case 30702: // 正义审判
                    {
                        long m = PickTarget(t, me);
                        if (m == 0 || m == me) { PveLog.W("[hero-skill] 30702 no monster target"); break; }
                        await PveSkillExtra.Do30702(self, m);
                        break;
                    }

                    case 11902: // 无可阻挡: 本回合移动骰2d6，不触发战斗，经过怪物受伤
                        UnstoppableRound[me] = Round();
                        await PveBuff.Insert(me, 1190102, 1, 11902, 1);
                        Tip("无可阻挡：本回合移动改为2d6，不触发战斗，经过怪物受2+攻击力伤害");
                        PveLog.W("[hero-skill] 11902 unstoppable armed for " + me + " round=" + Round());
                        break;

                    case 30602: // 怪力投掷: 3格内怪物扔向选中地块，落地怪物2伤
                    {
                        PveSkillCtx ctx = PendingCtx;
                        if (ctx == null || ctx.LandIds.Count == 0)
                        {
                            PveLog.W("[hero-skill] 30602 no selected land");
                            break;
                        }
                        await PveSkillExtra.Do30602(self, ctx.LandIds[0]);
                        break;
                    }

                    case 11102: // 暗影融合: teleport to a shadow and absorb every shadow
                    {
                        await PveSummons.Do11102(self, t);
                        break;
                    }

                    case 12902: // 魔域转化: tentacle + 2-radius region, activate region tentacles
                    {
                        PveSkillCtx ctx = PendingCtx;
                        if (ctx == null || ctx.LandIds.Count == 0)
                        {
                            PveLog.W("[hero-skill] 12902 no selected land");
                            break;
                        }
                        PveSummons.Do12902(self, ctx.LandIds[0]);
                        break;
                    }

                    case 13002: // 把酒言欢: place gourd/wine + one counter
                    {
                        PveSkillCtx ctx = PendingCtx;
                        if (ctx == null || ctx.LandIds.Count == 0)
                        {
                            PveLog.W("[hero-skill] 13002 no selected land");
                            break;
                        }
                        PveSummons.Do13002(self, ctx.LandIds[0]);
                        break;
                    }

                    case 11802: // 强者怜悯: 选1-3张手牌给友方，获得等量星币
                    {
                        long target = PickTarget(t, me);
                        PveSkillCtx ctx = PendingCtx;
                        if (target == 0 || target == me || ctx == null || ctx.CardGuids.Count == 0)
                        {
                            PveLog.W("[hero-skill] 11802 missing target/selected cards");
                            break;
                        }
                        await PveSkillExtra.Do11802(self, target, ctx.CardGuids);
                        break;
                    }

                    case 30402: // 真正的我: 传送到友方 + 双方回1血 (+5层防御转攻击)
                    {
                        long target = PickTarget(t, me);
                        if (target == 0 || target == me)
                        {
                            PveLog.W("[hero-skill] 30402 no ally target");
                            break;
                        }
                        await PveSkillExtra.Do30402(self, target);
                        break;
                    }

                    case 30802: // 可能性: 发现3张随机卡选1给目标
                    {
                        long target = PickTarget(t, me);
                        int cardId = PendingDiscoverCard;
                        PendingDiscoverCard = 0;
                        if (cardId == 0 || target == 0)
                        {
                            PveLog.W("[hero-skill] 30802 missing choice/target card=" + cardId + " target=" + target);
                            break;
                        }
                        await PveSkillExtra.Do30802(self, target, cardId);
                        break;
                    }

                    default:
                        PveLog.W("[hero-skill] " + skillId + " reached ApplyEffect without implementation");
                        Tip("「" + PveSkillTable.NameOf(skillId) + "」本地未实现");
                        break;
                }
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] apply EX " + skillId + " " + e.GetType().Name + " " + e.Message);
            }
        }

        // 10702 熊孩子特权: 「指定一名角色获取1张卡牌并获得鼠鼠护盾。鼠鼠护盾会使目标
        // 下次受到伤害-99。」
        // Params [2142202, 197] are server-side ids (absent from Card/Buff tables),
        // the effect is taken from the skill text. The shield is applied as a temporary
        // DEF bonus so the original PK damage formula (TutorialLogic.RequestBattleChoiceC2S:
        // min(-1, def - atk)) really absorbs it; the vanilla formula keeps a floor of 1
        // damage. It is removed again on the next damage (OnHpChanged) or after 2 rounds.
        private static async UniTask Do10702(BattlePlayerData self, List<long> targets)
        {
            long me = self.player.Id;
            long target = targets.Count > 0 ? targets[0] : me;
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 10702);

            List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
            if (drawn.Count > 0)
            {
                int given = PvePlayerPassives.TransformCard(target, drawn[0].CardId);
                PvePlayerSkillFx.Card(msg, target, given, false, 10702, "熊孩子特权送牌");
                if (target != me) PvePlayerPassives.OnCardGiven(me, target, given, "10702");
            }

            await ApplyShield(msg, target, ShieldValue, ShieldBuffSkill, "10702 鼠鼠护盾");

            // passive 10712 鼠鼠救我！: 对友方使用主动技时，目标HP<=50% 则自身也获得护盾和1张卡牌
            BattlePlayerData tp = PveData.PD(target);
            if (tp != null && tp.Property.HP.Value * 2 <= tp.Property.maxHP && PvePlayerPassives.IsImplemented(10712))
            {
                List<HandCardData> extra = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                if (extra.Count > 0)
                    PvePlayerSkillFx.Card(msg, me, extra[0].CardId, false, 10712, "10712 鼠鼠救我送牌");
                await ApplyShield(msg, me, ShieldValue, ShieldBuffPassive, "10712 鼠鼠救我护盾");
                PveLog.W("[passive] 10712 triggered for " + me + " (target " + target + " hp<=50%)");
            }

            await PvePlayerSkillFx.Send(msg, 10702, "10702");
            Tip("熊孩子特权：目标获得1张卡牌 + 鼠鼠护盾（下次受伤-99）");
        }

        private static async UniTask ApplyShield(UpdateHeroAttrS2C msg, long target, int value, int buffId, string why)
        {
            int old;
            ShieldDef.TryGetValue(target, out old);
            if (old == 0)
                PvePlayerSkillFx.Def(msg, target, value, msg.Cause != null ? (int)msg.Cause.Id : 0, why);
            ShieldDef[target] = value;
            ShieldRound[target] = Round();
            // remember which icon buff belongs to the shield so the icon can be removed
            // together with the number (1071102 skill / 1071101 passive).
            ShieldBuff[target] = buffId;
            try { await PveBuff.Insert(target, buffId, 1, 0); }
            catch (Exception e) { PveLog.W("[skill-fx] shield icon EX " + e.Message); }
        }

        private static void RemoveShield(long target, string why)
        {
            int value;
            if (!ShieldDef.TryGetValue(target, out value) || value == 0) return;
            ShieldDef.Remove(target);
            ShieldRound.Remove(target);
            int buffId;
            if (ShieldBuff.TryGetValue(target, out buffId))
            {
                ShieldBuff.Remove(target);
                // icon fix: the shield icon must disappear when the shield is consumed,
                // otherwise the buff bar keeps showing 鼠鼠护盾 for the rest of the room.
                PveBuff.Remove(target, buffId, why).Forget();
            }
            try
            {
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(target, 10702);
                PvePlayerSkillFx.Def(msg, target, -value, 10702, why);
                PvePlayerSkillFx.Send(msg, 10702, why).Forget();
            }
            catch (Exception e) { PveLog.W("[skill-fx] shield remove EX " + e.Message); }
        }

        // 10401 忍术连击: 本回合出牌数+1 (Round 3, Params=[2])
        private static async UniTask Do10401(BattlePlayerData self)
        {
            long me = self.player.Id;
            int max = self.Property.CardMaxVailUseCount.Value;
            if (!BaseCardMax.ContainsKey(me)) BaseCardMax[me] = max;
            int used = self.Property.cardUseTimes.Value;
            int newMax = max + 1;
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 10401);
            msg.EffectDatas.Add(new HeroAttrEffect
            {
                PlayerId = me,
                UseCardNum = new HeroUseCardNumChangeS2C
                {
                    PlayerId = me,
                    UseCardNum = Mathf.Max(0, newMax - used),
                    UseCardMaxNum = newMax
                }
            });
            await PvePlayerSkillFx.Send(msg, 10401, "10401");
            PveLog.W("[hero-skill] 10401 card play max " + max + " -> " + newMax + " (used=" + used + ")");
            Tip("忍术连击：本回合出牌数+1");
        }

        // 10601 嘬你一口: HP>50% 时自身受3伤；本回合战斗伤害后回复50%
        private static async UniTask Do10601(BattlePlayerData self)
        {
            long me = self.player.Id;
            int hp = self.Property.HP.Value;
            int max = self.Property.maxHP;
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 10601);
            if (hp * 2 > max)
                PvePlayerSkillFx.Hp(msg, me, -3, 10601, "嘬你一口自伤");
            LifestealRound[me] = Round();
            if (msg.EffectDatas.Count > 0)
                await PvePlayerSkillFx.Send(msg, 10601, "10601");
            PveLog.W("[hero-skill] 10601 hp=" + hp + "/" + max + " lifesteal armed round=" + Round());
            Tip("嘬你一口：本回合战斗造成伤害后回复50%" + (hp * 2 > max ? "（先受3伤）" : ""));
        }

        // 10801 商品补货 / 12202 轨道轰炸: discard helper
        private static async UniTask<int> DoDiscardAndDraw(BattlePlayerData self, int skillId)
        {
            long me = self.player.Id;
            List<HandCardData> hand = self.cardContainer._HandCards;
            int count = hand.Count;
            int combat = 0;
            for (int i = 0; i < count; i++)
            {
                HandCardData h = hand[i];
                if (h == null) continue;
                if (h.Config != null && (h.Config.CardType == CardType.Attack || h.Config.CardType == CardType.Defend)) combat++;
            }
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, skillId);
            hand.Clear();
            List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(count + 1);
            List<int> ids = new List<int>();
            for (int i = 0; i < drawn.Count; i++) ids.Add(drawn[i].CardId);
            PvePlayerSkillFx.Cards(msg, me, ids, false, skillId, "商品补货抽牌");
            await PvePlayerSkillFx.Send(msg, skillId, "10801 discard " + count + " draw " + ids.Count);
            PveLog.W("[hero-skill] " + skillId + " discarded=" + count + " combat=" + combat + " drew=" + ids.Count);
            // passive 10811 过期回收: 每丢弃1张战斗牌 +1 星币
            if (combat > 0 && PvePlayerPassives.IsImplemented(10811))
            {
                await PveData.AddGold(me, combat, "10811 过期回收", 10811);
                PveLog.W("[passive] 10811 discarded " + combat + " combat cards -> +" + combat + " gold");
            }
            Tip("商品补货：丢弃" + count + "张，获得" + ids.Count + "张");
            return count;
        }

        // 12202 轨道轰炸: 丢弃所有卡牌，每2张对6格内随机怪物造成3伤；
        // 丢弃的卡牌中每3点费用，伤害+1。
        private static async UniTask Do12202(BattlePlayerData self)
        {
            long me = self.player.Id;
            List<HandCardData> hand = self.cardContainer._HandCards;
            int count = hand.Count;
            int cost = 0;
            for (int i = 0; i < count; i++)
            {
                HandCardData h = hand[i];
                if (h != null && h.Config != null) cost += Mathf.Max(0, h.Config.Cost);
            }
            int shots = count / 2;
            int dmg = 3 + (cost / 3);
            PveLog.W("[hero-skill] 12202 discard=" + count + " cost=" + cost + " shots=" + shots + " dmg=" + dmg);

            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 12202);
            hand.Clear();
            PvePlayerSkillFx.CardFromHand(msg, me, 12202, "轨道轰炸丢弃");
            await PvePlayerSkillFx.Send(msg, 12202, "12202 discard-all");

            if (shots <= 0)
            {
                Tip("轨道轰炸：没有可丢弃的卡牌");
                return;
            }
            int startLand = self.CharacterInst == null || self.CharacterInst.standLand == null
                ? -1 : self.CharacterInst.standLand.Id;
            for (int i = 0; i < shots; i++)
            {
                BattlePlayerData m = PvePlayerTargets.RandomMonsterInRange(startLand, 6);
                if (m == null) break;
                await PveData.Damage(m.player.Id, dmg, "12202 轨道轰炸");
                PveLog.W("[hero-skill] 12202 shot " + (i + 1) + "/" + shots + " -> " + m.player.Id + " for " + dmg);
            }
            Tip("轨道轰炸：丢弃" + count + "张，轰击" + shots + "次，每次" + dmg + "伤害");
        }

        // ---------------- shared helpers ----------------

        private static long PickTarget(List<long> targets, long fallback)
        {
            if (targets != null && targets.Count > 0) return targets[0];
            return fallback;
        }

        private static int Stack(Dictionary<long, int> dict, long key)
        {
            int v;
            return dict.TryGetValue(key, out v) ? v : 0;
        }

        // 1150101: every layer grants +1 ATK; at 3 layers it grants another +2.
        private static int SlashAtkBonus(int stacks)
        {
            return stacks + (stacks >= 3 ? 2 : 0);
        }

        // Adds one layer (max 3) and returns the ATK delta that must be pushed to the
        // stat pipeline. The caller owns the attribute message so active 11502 can put
        // the damage and the new ATK into the same UpdateHeroAttrS2C.
        private static int AddSlashLayer(long pid)
        {
            int old = Stack(SlashStacks, pid);
            if (old >= 3)
            {
                PveLog.W("[hero-skill] 剑气 " + pid + " already 3 stacks");
                return 0;
            }
            int now = old + 1;
            SlashStacks[pid] = now;
            int delta = SlashAtkBonus(now) - SlashAtkBonus(old);
            PveLog.W("[hero-skill] 剑气 " + pid + " " + old + " -> " + now
                + " atk+" + delta + " (total " + SlashAtkBonus(now) + ")");
            return delta;
        }

        // 11511: 被击倒后清空所有剑气层数（同时删图标并回退出全部攻击加成）
        public static void ClearSlash(long pid, string why)
        {
            int had = Stack(SlashStacks, pid);
            SlashStacks.Remove(pid);
            PveBuff.Remove(pid, SlashBuff, why).Forget();
            int atk = SlashAtkBonus(had);
            if (atk > 0) PveData.AddAttr(pid, -atk, 0, "11511 剑气清除回退").Forget();
            PveLog.W("[passive] 11511 slash cleared (" + had + " stacks, atk-" + atk + ", " + why + ")");
        }

        // 11511: real battle signal -- attacker hit or defender dodge success.
        public static void AddSlashFromCombat(long pid, string why)
        {
            int delta = AddSlashLayer(pid);
            if (delta == 0) return;
            PveData.AddAttr(pid, delta, 0, "11511 剑气(" + why + ")").Forget();
            PveSkillExtra.AddBuffStack(pid, SlashBuff, 1, 11511, 0).Forget();
        }

        private static void ArmTempAtk(long pid, int delta)
        {
            TempAtkDelta[pid] = Stack(TempAtkDelta, pid) + delta;
            TempAtkRound[pid] = Round();
        }

        // Records a "this round only" atk/def bonus that the caller already applied
        // through the attribute pipeline, so OnRoundStart can take it back.
        public static void ArmTempAttr(long pid, int atk, int def)
        {
            if (atk != 0) ArmTempAtk(pid, atk);
            if (def != 0)
            {
                TempDefDelta[pid] = Stack(TempDefDelta, pid) + def;
                TempDefRound[pid] = Round();
            }
        }

        // 12302: replace every cardIdFrom in hand with cardIdTo (flow/card conversion).
        private static int ConvertHandCard(BattlePlayerData self, int cardIdFrom, int cardIdTo)
        {
            int n = 0;
            List<HandCardData> hand = self.cardContainer._HandCards;
            for (int i = 0; i < hand.Count; i++)
            {
                HandCardData h = hand[i];
                if (h == null || h.CardId != cardIdFrom) continue;
                hand[i] = HandCardData.GetTutorialHandCardData(cardIdTo, h.IsTemp);
                n++;
            }
            if (n > 0) PveLog.W("[hero-skill] 12302 converted " + n + " x" + cardIdFrom + " -> " + cardIdTo);
            return n;
        }

        // Skills whose original UI needs more than a player target (30302 asks for
        // three hand cards) take over here; the confirmed request comes back through
        // PveSkillRpc instead of the plain target release.
        public static bool TrySelectTargetFlow(PveSkill skill, long actionSn, List<long> targets)
        {
            if (skill == null) return false;
            if (skill.skillId == 30302)
            {
                try
                {
                    int count = 3; // STRSkill 303020: 选择3张手牌
                    PveLog.W("[hero-skill] 30302 open original mix-card ui count=" + count
                        + " targets=[" + string.Join(",", targets) + "]");
                    SimpleSingletonProvider<UI.UIManager>.inst.loseCard
                        .ShowMixCard(actionSn, 30302, count, targets).Forget();
                    return true;
                }
                catch (Exception e)
                {
                    PveLog.W("[hero-skill] 30302 mix ui EX " + e.GetType().Name + " " + e.Message);
                    return false;
                }
            }
            if (skill.skillId == 11802)
            {
                try
                {
                    PveLog.W("[hero-skill] 11802 open original bestow-card ui targets=["
                        + string.Join(",", targets) + "]");
                    SimpleSingletonProvider<UI.UIManager>.inst.loseCard
                        .ShowBestowCard(actionSn, 11802, 1, 3, targets).Forget();
                    return true;
                }
                catch (Exception e)
                {
                    PveLog.W("[hero-skill] 11802 bestow ui EX " + e.GetType().Name + " " + e.Message);
                    return false;
                }
            }
            if (skill.skillId == 30802)
            {
                try
                {
                    List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>()
                        .cardManager.TryGetCards(3);
                    if (drawn == null || drawn.Count == 0)
                    {
                        PveLog.W("[hero-skill] 30802 no discovery cards");
                        PvePlayerSkills.Tip("可能性：卡池为空");
                        return false;
                    }
                    List<int> ids = new List<int>();
                    for (int i = 0; i < drawn.Count; i++) ids.Add(drawn[i].CardId);
                    PendingDiscoverSkill = skill;
                    PendingDiscoverSn = actionSn;
                    PendingDiscoverTargets = targets == null ? new List<long>() : new List<long>(targets);
                    PendingDiscoverCard = 0;
                    SelectCardC2S req = new SelectCardC2S();
                    req.CardIds.AddRange(ids);
                    party.model.Action action = new party.model.Action
                    {
                        Id = 30802,
                        PlayerId = PveData.Self() != null ? PveData.Self().player.Id : 0L,
                        Sn = actionSn,
                        Data = Google.Protobuf.ByteString.CopyFrom(req.ToByteArray())
                    };
                    PveLog.W("[hero-skill] 30802 open discover ui cards=[" + string.Join(",", ids)
                        + "] targets=[" + string.Join(",", PendingDiscoverTargets) + "] sn=" + actionSn);
                    SimpleSingletonProvider<UI.UIManager>.inst.loseCard.ShowSelectCard(action).Forget();
                    return true;
                }
                catch (Exception e)
                {
                    PveLog.W("[hero-skill] 30802 discover ui EX " + e.GetType().Name + " " + e.Message);
                    return false;
                }
            }
            return false;
        }

        // Called by PveSelectCardRpc after the player picks one of the 3 discovery cards.
        public static void Resolve30802(int[] cardIds, int index)
        {
            try
            {
                if (PendingDiscoverSkill == null || PendingDiscoverSn == 0L)
                {
                    PveLog.W("[hero-skill] 30802 choice without pending skill");
                    return;
                }
                if (cardIds == null || index < 0 || index >= cardIds.Length)
                {
                    PveLog.W("[hero-skill] 30802 invalid choice idx=" + index);
                    return;
                }
                int chosen = cardIds[index];
                PveSkill skill = PendingDiscoverSkill;
                long sn = PendingDiscoverSn;
                List<long> targets = PendingDiscoverTargets == null ? new List<long>() : PendingDiscoverTargets;
                PendingDiscoverSkill = null;
                PendingDiscoverSn = 0L;
                PendingDiscoverTargets = null;
                PendingDiscoverCard = chosen;
                PveLog.W("[hero-skill] 30802 chose " + chosen + " idx=" + index
                    + " from=[" + string.Join(",", cardIds) + "]");
                PveSkillLocal.ReleaseFromRpc(skill, sn, targets, new PveSkillCtx());
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] 30802 resolve EX " + e.GetType().Name + " " + e.Message);
            }
        }

        public static void Tip(string text)
        {
            try { SimpleSingletonProvider<UIManager>.inst.systemTips.ShowTips(text, 3f); }
            catch (Exception e) { PveLog.W("[hero-skill] tip EX " + e.Message); }
        }

        // ---------------- per-round upkeep ----------------

        public static void OnRoundStart(BattlePlayerData self)
        {
            if (!_active || self == null) return;
            long me = self.player.Id;
            int round = Round();

            // 10401 出牌数+1 / 12102 射程+3 are "this round only"
            int baseMax;
            if (BaseCardMax.TryGetValue(me, out baseMax))
            {
                BaseCardMax.Remove(me);
                RestoreCardMax(me, baseMax);
            }
            int baseDist;
            if (BaseCardDist.TryGetValue(me, out baseDist))
            {
                BaseCardDist.Remove(me);
                RestoreCardDistance(me, baseDist);
            }
            int tempAtk = Stack(TempAtkDelta, me);
            int atkRound;
            if (tempAtk != 0 && TempAtkRound.TryGetValue(me, out atkRound) && round > atkRound)
            {
                TempAtkDelta.Remove(me);
                TempAtkRound.Remove(me);
                PveLog.W("[hero-skill] temp atk expired -" + tempAtk + " for " + me);
                PveData.AddAttr(me, -tempAtk, 0, "临时攻击加成到期").Forget();
            }
            int tempDef = Stack(TempDefDelta, me);
            int defRound;
            if (tempDef != 0 && TempDefRound.TryGetValue(me, out defRound) && round > defRound)
            {
                TempDefDelta.Remove(me);
                TempDefRound.Remove(me);
                PveLog.W("[hero-skill] temp def expired -" + tempDef + " for " + me);
                PveData.AddAttr(me, 0, -tempDef, "临时防御加成到期").Forget();
            }

            // batch 2 upkeep
            PveSkillExtra.ClearMoveBonus(me, "回合开始移动加成到期");
            PveSkillExtra.ResetOverflowBonus(me, "回合开始");
            PveSkillExtra.EndRoundOverflow();
            bool ironExpired = PveSkillExtra.IronMaidenExpired(me);
            bool floatExpired = PveSkillExtra.FloatExpired(me);
            PveSkillExtra.ClearImmunity(me);
            if (ironExpired)
                PveBuff.Remove(me, 1030101, "10301 铁处女到期").Forget();
            if (floatExpired)
                PveBuff.Remove(me, 3050101, "30502 飘浮到期").Forget();

            // 10511 毫无主见: re-roll the passive fluctuation each round (10501 forces max)
            if (PvePlayerPassives.Has(self, 10511))
            {
                bool max = PveSkillExtra.FluxMaxArmed(me);
                PveSkillExtra.ApplyFlux(me, max, max ? "10501 生效回合" : "回合浮动");
            }

            // 30201: 回合结束时扣除4层 3021101
            int decRound;
            if (Pending30201Dec.TryGetValue(me, out decRound) && round > decRound)
            {
                Pending30201Dec.Remove(me);
                int stacks = PveSkillExtra.BuffProgress(me, 3021101);
                int left = Mathf.Max(0, stacks - 4);
                PvePlayerPassives.SetLoveStacks(me, left, "30201 回合结束扣4层");
                PveLog.W("[hero-skill] 30201 stacks " + stacks + " -> " + left + " (round end -4)");
            }

            // 12512 精密技巧: 1251201 回合结束减少1层 (在下一回合开始结算)
            int st125 = PveSkillExtra.BuffProgress(me, 1251201);
            int lastDec125;
            if (st125 > 0 && (!LastDec125Round.TryGetValue(me, out lastDec125) || lastDec125 < round))
            {
                LastDec125Round[me] = round;
                int left125 = st125 - 1;
                PveBuff.UpdateProgress(me, 1251201, left125).Forget();
                PveData.AddAttr(me, -2, 0, "12512 回合结束减1层").Forget();
                if (left125 <= 0) PveBuff.Remove(me, 1251201, "12512 层数归零").Forget();
                PveLog.W("[passive] 12512 1251201 stacks " + st125 + " -> " + left125 + " (round end -1)");
            }

            // 10702 shield safety expiry (should be consumed by damage first)
            int shieldRound;
            if (ShieldDef.ContainsKey(me) && ShieldRound.TryGetValue(me, out shieldRound) && round > shieldRound + 1)
            {
                PveLog.W("[hero-skill] shield expired without being hit");
                RemoveShield(me, "护盾2回合未触发到期");
            }

            // 11601 temporary cards are dropped at the round boundary
            int dropped = DiscardTempCards(self);

            // 11402 marks expire after 2 rounds
            List<long> expired = new List<long>();
            foreach (KeyValuePair<long, int> kv in MarkExpireRound)
                if (round > kv.Value) expired.Add(kv.Key);
            for (int i = 0; i < expired.Count; i++)
            {
                MarkExpireRound.Remove(expired[i]);
                WeakMarkSource.Remove(expired[i]);
                PveBuff.Remove(expired[i], 1140102, "11402 虚弱印记到期").Forget();
                PveLog.W("[hero-skill] 11402 mark expired on " + expired[i]);
            }

            // 10601 lifesteal expires with the round
            int lsRound;
            if (LifestealRound.TryGetValue(me, out lsRound) && round > lsRound)
            {
                LifestealRound.Remove(me);
                PveLog.W("[hero-skill] 10601 lifesteal expired");
            }

            PvePlayerPassives.OnRoundStart(self, round, dropped);
        }

        public static void RestoreCardMax(long me, int value, string why = "10401")
        {
            try
            {
                BattlePlayerData pd = PveData.PD(me);
                if (pd == null) return;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                UpdateHeroAttrS2C msg = new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                    PlayerId = me
                };
                msg.EffectDatas.Add(new HeroAttrEffect
                {
                    PlayerId = me,
                    UseCardNum = new HeroUseCardNumChangeS2C
                    {
                        PlayerId = me,
                        UseCardNum = Mathf.Max(0, value - pd.Property.cardUseTimes.Value),
                        UseCardMaxNum = value
                    }
                });
                cm.CreateUpdateAttrData(msg).Forget();
                PveLog.W("[hero-skill] " + why + " card play max set to " + value);
            }
            catch (Exception e) { PveLog.W("[hero-skill] restore card max EX " + e.Message); }
        }

        private static void RestoreCardDistance(long me, int value)
        {
            try
            {
                // 50066 探天卫星: the chip's +3 is persistent; the local 12102 "this turn +3"
                // restore must not wipe it.
                value += PveRelics.CardDistanceBonus(me);
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                UpdateHeroAttrS2C msg = new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                    PlayerId = me
                };
                msg.EffectDatas.Add(new HeroAttrEffect
                {
                    PlayerId = me,
                    CardDistance = new CardDistanceChangeS2C { PlayerId = me, CurrDistance = value }
                });
                cm.CreateUpdateAttrData(msg).Forget();
                PveLog.W("[hero-skill] 12102 card distance restored to " + value);
            }
            catch (Exception e) { PveLog.W("[hero-skill] restore distance EX " + e.Message); }
        }

        private static int DiscardTempCards(BattlePlayerData self)
        {
            try
            {
                List<HandCardData> hand = self.cardContainer._HandCards;
                int removed = 0;
                for (int i = hand.Count - 1; i >= 0; i--)
                {
                    if (hand[i] != null && hand[i].IsTemp) { hand.RemoveAt(i); removed++; }
                }
                if (removed == 0) return 0;
                long me = self.player.Id;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                    PlayerId = me,
                    EffectDatas = { cm.GetCardUpdate(me, self.cardContainer._CardInfos) }
                }).Forget();
                PveLog.W("[hero-skill] dropped " + removed + " temporary cards for " + me);
                return removed;
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] temp discard EX " + e.Message);
                return 0;
            }
        }

        // ---------------- signal hooks (damage / dice) ----------------

        private static void OnHpChanged(HeroHpChangeS2C hp, bool isFight)
        {
            if (!_active) return;
            try
            {
                BattlePlayerData pd = PveData.PD(hp.PlayerId);
                if (pd == null || pd.Property == null) return;
                int loss = -hp.RealChangeHp;
                if (loss <= 0) return;
                long pid = pd.player.Id;

                if (pd.characterType == CharacterType.Hero)
                {
                    LastDamageRound[pid] = Round();
                    if (Stack(ShieldDef, pid) > 0)
                        RemoveShield(pid, "护盾抵挡本次伤害(" + loss + ")");
                    PvePlayerPassives.OnHeroDamaged(pd, loss);
                }
                else
                {
                    PveSummons.OnMonsterHpLoss(pid, loss);
                    OnMonsterDamaged(pd, loss, isFight);
                }
            }
            catch (Exception e) { PveLog.W("[hero-hooks] hp EX " + e.GetType().Name + " " + e.Message); }
        }

        private static void OnMonsterDamaged(BattlePlayerData monster, int loss, bool isFight)
        {
            long mid = monster.player.Id;

            // 10601 lifesteal: the player's combat damage heals 50%
            BattlePlayerData self = PveData.Self();
            if (self != null)
            {
                long me = self.player.Id;
                if (LifestealRound.ContainsKey(me))
                {
                    int heal = Mathf.Max(1, loss / 2);
                    PveLog.W("[hero-skill] 10601 lifesteal " + me + " +" + heal + " (dealt " + loss + ")");
                    PveData.Heal(me, heal, "10601 嘬你一口吸血").Forget();
                }
                // any player-initiated combat counts as "challenged someone" (11312)
                if (isFight)
                {
                    ChallengeThisRound[me] = true;
                    int calm = Stack(CalmStacks, me);
                    if (calm > 0)
                    {
                        CalmStacks[me] = Mathf.Max(0, calm - 1);
                        PveLog.W("[passive] 11312 stack consumed by own fight -> " + CalmStacks[me]);
                    }
                }
            }

            // 11402 虚弱印记: +1 damage while marked
            int expire;
            if (MarkExpireRound.TryGetValue(mid, out expire) && Round() <= expire && !_guardExtraDamage)
            {
                _guardExtraDamage = true;
                PveLog.W("[hero-skill] 11402 mark extra damage on " + mid);
                ExtraMarkDamage(mid).Forget();
            }
        }

        private static async UniTask ExtraMarkDamage(long mid)
        {
            try { await PveData.Damage(mid, 1, "11402 虚弱印记额外伤害"); }
            catch (Exception e) { PveLog.W("[hero-skill] 11402 extra EX " + e.Message); }
            finally { _guardExtraDamage = false; }
        }

        // 11402 虚弱印记: "击倒该怪物使蓝海晴获得3星币". Called from
        // PveMonsterHooks.OnDeadSignal for every monster death while the mark exists.
        public static async UniTask Handle11402Kill(long monsterPid, string why)
        {
            try
            {
                long source;
                if (!WeakMarkSource.TryGetValue(monsterPid, out source)) return;
                MarkExpireRound.Remove(monsterPid);
                WeakMarkSource.Remove(monsterPid);
                await PveBuff.Remove(monsterPid, 1140102, "11402 击倒结算");
                if (source != 0L)
                {
                    await PveData.AddGold(source, 3, "11402 虚弱印记击倒奖励", 11402);
                    PveLog.W("[hero-skill] 11402 marked monster " + monsterPid + " defeated -> 蓝海晴 "
                        + source + " +3 gold (" + why + ")");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill] 11402 kill reward EX " + e.GetType().Name + " " + e.Message);
            }
        }

        private static void OnDice(long playerId, int points, int movePoint, bool controlled)
        {
            if (!_active) return;
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.characterType != CharacterType.Hero) return;
                long pid = pd.player.Id;
                PvePlayerPassives.OnHeroDice(pd, points, movePoint);
            }
            catch (Exception e) { PveLog.W("[hero-hooks] dice EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- 12502 破绽 (PK dice / counter) ----------------

        private const int WeakPointBuff = 1250201;

        private static bool HasBuff(BattlePlayerData pd, int buffId)
        {
            return pd != null && pd.buffContainer != null && pd.buffContainer.Contain(buffId);
        }

        // 12502 破绽: "与摩西交战时，攻击和防御骰点变为0".
        // The local PK rolls go through MapGimmickManager_Tutorial.GetPKAttackPoint /
        // GetPKDefendPoint (overridden in PveManager). attackRoll=true handles the
        // marked monster attacking Moses; attackRoll=false handles the marked monster
        // defending in Moses' counterattack.
        public static int AdjustPKBuffDice(long attackerId, long defenderId, bool attackRoll, int value)
        {
            try
            {
                if (!_active) return value;
                BattlePlayerData a = PveData.PD(attackerId);
                BattlePlayerData d = PveData.PD(defenderId);
                if (a == null || d == null) return value;
                if (attackRoll)
                {
                    if (a.characterType == CharacterType.Monster && d.characterType == CharacterType.Hero
                        && d.player.Hero.HeroId == 125 && HasBuff(a, WeakPointBuff))
                    {
                        PveLog.W("[hero-skill] 12502 破绽: monster " + a.player.Hero.HeroId
                            + " attack dice " + value + " -> 0 vs Moses");
                        return 0;
                    }
                }
                else
                {
                    if (d.characterType == CharacterType.Monster && a.characterType == CharacterType.Hero
                        && a.player.Hero.HeroId == 125 && HasBuff(d, WeakPointBuff))
                    {
                        PveLog.W("[hero-skill] 12502 破绽: monster " + d.player.Hero.HeroId
                            + " defense dice " + value + " -> 0 vs Moses");
                        return 0;
                    }
                    // 12512 精密技巧: each 1251201 layer raises the minimum dodge die by 1.
                    if (d.characterType == CharacterType.Hero && d.player.Hero.HeroId == 125
                        && HasBuff(d, 1251201))
                    {
                        int stacks = PveSkillExtra.BuffProgress(d.player.Id, 1251201);
                        int min = 1 + Mathf.Max(0, stacks);
                        if (value < min)
                        {
                            PveLog.W("[passive] 12512 dodge minimum die " + min
                                + " (1251201 x" + stacks + "): " + value + " -> " + min);
                            return min;
                        }
                    }
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill] 12502 dice EX " + e.GetType().Name + " " + e.Message); }
            return value;
        }

        // 12502 破绽: "如果拥有破绽的怪物挑战摩西，则摩西将进行反击".
        // Called from PveCoop.WrappedBattle BEFORE the original BattleS2C handler; the
        // original RequestBattleChoiceC2S reads this same Battle object's FightBack to
        // start the counter battle (本地教程 PK 的 FightBack 字段).
        public static void OnBattleS2C(BattleS2C model)
        {
            try
            {
                if (!_active || model == null || model.Battle == null || !model.Battle.IsEnd) return;
                BattleRole atk = model.Battle.Attacker;
                BattleRole def = model.Battle.Defender;
                if (atk == null || def == null) return;
                BattlePlayerData a = PveData.PD(atk.PlayerId);
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (a == null || d == null) return;

                // 13002/13012 反击 (buff 10008): a hero with counter stacks may counter
                // once when attacked. This must modify the final Battle object before the
                // original callback, exactly like 12502 below.
                PveSummons.OnBattlePre(model);

                // 12502 破绽: marked monster challenges Moses -> Muse counterattacks.
                if (!model.Battle.FightBack
                    && a.characterType == CharacterType.Monster && d.characterType == CharacterType.Hero
                    && d.player.Hero.HeroId == 125 && HasBuff(a, WeakPointBuff)
                    && d.Property != null && d.Property.HP.Value > 0)
                {
                    model.Battle.FightBack = true;
                    PveLog.W("[hero-skill] 12502 破绽: monster " + a.player.Hero.HeroId
                        + " challenges Moses -> counterattack armed");
                }

                // 12002 远程侵入: "如果目标距离南希露超过2格，则本次交战不会被反击".
                // Must run after PveSummons.OnBattlePre, which may arm FightBack from
                // counter stacks; the remote-challenge clause takes precedence.
                if (a.characterType == CharacterType.Hero && a.player.Hero.HeroId == 120
                    && d.characterType == CharacterType.Monster
                    && ConsumeRemote12002NoCounter(a.player.Id, d.player.Id))
                {
                    if (model.Battle.FightBack)
                        PveLog.W("[hero-skill] 12002 target " + d.player.Id
                            + " is more than 2 lands away -> FightBack disabled");
                    model.Battle.FightBack = false;
                }

                // 12512 精密技巧: 闪避成功 -> +1 层 1251201 (真实 Dodge/骰点判定，
                // 与 PveRelics 50065 同一成功条件)。
                if (d.characterType == CharacterType.Hero && PvePlayerPassives.Has(d, 12512)
                    && def.Dodge && !(atk.Point >= def.Point && def.Point != 6))
                {
                    PveLog.W("[passive] 12512 dodge success: defender=" + def.PlayerId
                        + " atkPoint=" + atk.Point + " defPoint=" + def.Point);
                    PvePlayerPassives.OnDodgeOrCounter(def.PlayerId, "dodge");
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill] 12502 battle EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- passives ----------------

        public static Dictionary<long, int> CalmStackMap { get { return CalmStacks; } }

        public static void NoteCalmStack(long pid, int value) { CalmStacks[pid] = value; }

        public static int CalmStack(long pid) { return Stack(CalmStacks, pid); }

        // 30613 挚友守护: if 305(远野汉娜) is within 4 of a 306(橘雪莉) with this passive,
        // damage taken by 305 is -1. Used by the non-PK damage paths; PK uses the module.
        public static int ReduceIncomingDamage(long pid, int amount)
        {
            try
            {
                if (amount <= 0) return amount;
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.characterType != CharacterType.Hero) return amount;
                if (pd.player == null || pd.player.Hero.HeroId != 305) return amount;
                if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) return amount;
                foreach (BattlePlayerData h in PveBoard.AllHeroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 306) continue;
                    if (!PvePlayerPassives.Has(h, 30613)) continue;
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    if (PveBoard.Distance(pd.CharacterInst.standLand.Id, h.CharacterInst.standLand.Id) > 4) continue;
                    return Mathf.Max(0, amount - 1);
                }
            }
            catch (Exception e) { PveLog.W("[passive] 30613 reduce EX " + e.GetType().Name + " " + e.Message); }
            return amount;
        }

        public static Dictionary<long, int> MoveAccumMap { get { return MoveAccum; } }

        public static bool ToggleMoveAlternate(long pid)
        {
            bool next;
            MoveAlternate.TryGetValue(pid, out next);
            MoveAlternate[pid] = !next;
            return next; // true -> ATK, false -> DEF
        }

        public static void MarkChallenged(long pid) { ChallengeThisRound[pid] = true; }

        public static void MarkChallengedReset() { ChallengeThisRound.Clear(); }

        public static bool IsChallengedThisRound(long pid)
        {
            bool v;
            return ChallengeThisRound.TryGetValue(pid, out v) && v;
        }

        public static Dictionary<long, bool> NoDamageAtkMap { get { return NoDamageAtk; } }
        public static Dictionary<long, bool> LowHpAtkMap { get { return LowHpAtk; } }
        public static Dictionary<long, int> LastDamageRoundMap { get { return LastDamageRound; } }
        public static Dictionary<long, bool> ChallengedLastRoundMap { get { return ChallengedLastRound; } }
    }

    // Original target filters for the fallback UI (only used when the vanilla
    // Skill_<id>.SkillReleaseAction cannot be trusted for this skill).
    public static class PvePlayerTargets
    {
        public static List<long> Heroes(BattlePlayerData self, PveSkillDef def)
        {
            List<long> list = new List<long>();
            int selfLand = self.CharacterInst != null && self.CharacterInst.standLand != null
                ? self.CharacterInst.standLand.Id : -1;
            foreach (BattlePlayerData pd in SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas)
            {
                if (pd.characterType != CharacterType.Hero || pd.CharacterInst == null) continue;
                if (pd.Property.HP.Value <= 0) continue;
                if (pd.player.Id == self.player.Id && def.Id == 11202)
                {
                    // 11202 text allows any character, self included (only one hero offline)
                }
                // "友方角色" targets exclude the caster (same filter as the vanilla classes).
                if (pd.player.Id == self.player.Id && (def.Id == 11802 || def.Id == 30402)) continue;
                if (def.Range > 0 && selfLand >= 0 && pd.CharacterInst.standLand != null
                    && PveBoard.Distance(selfLand, pd.CharacterInst.standLand.Id) > def.Range) continue;
                list.Add(pd.player.Id);
            }
            return list;
        }

        public static List<long> Monsters(BattlePlayerData self, PveSkillDef def)
        {
            List<long> list = new List<long>();
            int selfLand = self.CharacterInst != null && self.CharacterInst.standLand != null
                ? self.CharacterInst.standLand.Id : -1;
            foreach (BattlePlayerData pd in SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas)
            {
                if (pd.characterType != CharacterType.Monster || pd.CharacterInst == null) continue;
                if (pd.Property.HP.Value <= 0 || pd.Property.NotSelect.Value) continue;
                if (def.Range > 0 && selfLand >= 0 && pd.CharacterInst.standLand != null
                    && PveBoard.Distance(selfLand, pd.CharacterInst.standLand.Id) > def.Range) continue;
                list.Add(pd.player.Id);
            }
            return list;
        }

        public static BattlePlayerData RandomMonsterInRange(int fromLand, int range)
        {
            List<BattlePlayerData> all = new List<BattlePlayerData>();
            foreach (BattlePlayerData pd in PveBoard.Monsters())
            {
                if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) continue;
                if (fromLand >= 0 && PveBoard.Distance(fromLand, pd.CharacterInst.standLand.Id) > range) continue;
                all.Add(pd);
            }
            if (all.Count == 0) return null;
            return all[UnityEngine.Random.Range(0, all.Count)];
        }
    }

    // ------------------------------------------------------------------
    // Player passives (PvePassiveSkills of the hero in play).
    // Only passives whose numeric semantics can be read from the client data
    // are implemented; the rest are listed as unavailable.
    // ------------------------------------------------------------------
    public static class PvePlayerPassives
    {
        // 30112 / 30113 / 30213 shared status ids and the normal PVE love cap.
        public const int FanBuff = 3010102;
        public const int LoveBuff = 3021101;
        public const int LoveMax = 4;

        private static readonly Dictionary<int, string> Notes = new Dictionary<int, string>
        {
            { 10111, "" },
            { 10211, "" },
            { 10311, "" },
            { 10411, "" },
            { 10511, "" },
            { 10611, "" },
            { 10712, "" },
            { 10811, "" },
            { 10912, "" },
            { 11012, "" },
            { 11111, "" },
            { 11212, "" },
            { 11312, "" },
            { 11313, "" },
            { 11411, "" },
            { 11511, "" },
            { 11611, "" },
            { 11711, "" },
            { 11812, "" },
            { 11912, "" },
            { 12012, "" },
            { 12112, "" },
            { 12211, "回合结束抽牌(以回合开始近似)" },
            { 12312, "" },
            { 12313, "" },
            { 12412, "" },
            { 12512, "" },
            { 12612, "" },
            { 12613, "" },
            { 12712, "事件池/标记加成部分未接" },
            { 12812, "卡牌转换(20010->20033)未落地" },
            { 12912, "" },
            { 13012, "" },
            { 13013, "" },
            { 30112, "" },
            { 30113, "" },
            { 30211, "" },
            { 30213, "" },
            { 30412, "" },
            { 30512, "" },
            { 30513, "" },
            { 30612, "" },
            { 30613, "" },
            { 30713, "" },
            { 30714, "" },
            { 30715, "" },
            { 30812, "" },
            { 30813, "" }
        };

        private static readonly HashSet<int> Implemented = new HashSet<int>
        {
            10111, 10211, 10311, 10411, 10511, 10611, 10712, 10811, 10912, 11012, 11111, 11212, 11312, 11313, 11411, 11511, 11611, 11711, 11812, 11912, 12012, 12112, 12211, 12312, 12313, 12412, 12512, 12612, 12613, 12912, 13012, 13013, 30112, 30113, 30211, 30213, 30311, 30412, 30512, 30513, 30612, 30613, 30713, 30714, 30715, 30812, 30813
        };

        public static bool IsImplemented(int passiveId) { return Implemented.Contains(passiveId); }

        public static string NoteOf(int passiveId)
        {
            string s;
            return Notes.TryGetValue(passiveId, out s) ? s : "未实现(无客户端数值实现)";
        }

        public static bool Has(BattlePlayerData pd, int passiveId)
        {
            if (pd == null) return false;
            CharacterInfoConfigure cfg = PveData.HeroCfg(pd.player.Hero.HeroId);
            return cfg != null && cfg.PvePassiveSkills.Contains(passiveId);
        }

        public static BattlePlayerData HeroById(int heroId, bool aliveOnly)
        {
            foreach (BattlePlayerData h in PveBoard.AllHeroes())
            {
                if (h == null || h.player == null || h.player.Hero == null) continue;
                if (h.player.Hero.HeroId != heroId) continue;
                if (aliveOnly && (h.Property == null || h.Property.HP.Value <= 0)) continue;
                return h;
            }
            return null;
        }

        // 30112 (301) or 30113+30213 (糖糖 with 超天酱 alive) can apply/benefit
        // from 【粉丝】. Only local PVE exists in this room, so no server-side gate
        // is needed; 301 being knocked down immediately disables 302's shared fan.
        public static bool IsFanEligibleOwner(BattlePlayerData owner)
        {
            if (owner == null || owner.player == null || owner.player.Hero == null) return false;
            int heroId = owner.player.Hero.HeroId;
            if (heroId == 301) return Has(owner, 30112);
            if (heroId != 302 || !Has(owner, 30213)) return false;
            BattlePlayerData angel = HeroById(301, true);
            return angel != null && Has(angel, 30112) && Has(angel, 30113);
        }

        // 30113+30213: damage to 301 gives the paired, alive 302 one 【爱】 stack.
        // Checked even on the lethal hit; 301's fan removal is handled separately.
        private static BattlePlayerData LoveTargetFor301Damage(BattlePlayerData pd)
        {
            if (pd == null || pd.player == null || pd.player.Hero == null) return null;
            if (pd.player.Hero.HeroId != 301 || !Has(pd, 30113)) return null;
            BattlePlayerData tang = HeroById(302, false);
            if (tang == null || tang.Property == null || tang.Property.HP.Value <= 0
                || !Has(tang, 30213)) return null;
            return tang;
        }

        // 3021101 update path: keep the visible buff and its real +1 ATK / -1 DEF
        // per stack in sync. All love gains/losses go through this one helper so a
        // 30201 end-of-round -4 can never leave stale attributes behind.
        public static void SetLoveStacks(long pid, int target, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null) return;
                int old = PveSkillExtra.BuffProgress(pid, LoveBuff);
                int targetClamped = Mathf.Clamp(target, 0, LoveMax);
                // 3021101 is cleared by the original death ClearBuff; do not re-add
                // its ATK/DEF to a dead hero (rollback uses target 0 below).
                if (targetClamped > 0 && pd.Property.HP.Value <= 0)
                {
                    PveLog.W("[passive] 3021101 skip love " + old + " -> " + targetClamped + " for dead " + pid);
                    return;
                }
                if (old == targetClamped) return;
                bool hasBuff = pd.buffContainer != null && pd.buffContainer.Contain(LoveBuff);
                if (targetClamped <= 0)
                {
                    if (hasBuff) PveBuff.Remove(pid, LoveBuff, why).Forget();
                }
                else if (!hasBuff)
                {
                    PveBuff.Insert(pid, LoveBuff, targetClamped, 30211, 0).Forget();
                }
                else
                {
                    PveBuff.UpdateProgress(pid, LoveBuff, targetClamped).Forget();
                }
                int delta = targetClamped - old;
                PveData.AddAttr(pid, delta, -delta,
                    "3021101 爱 " + old + "->" + targetClamped + " " + why).Forget();
                PveLog.W("[passive] 3021101 love " + old + " -> " + targetClamped + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[passive] set love EX " + e.GetType().Name + " " + e.Message); }
        }

        // 30112: 超天酱被击倒时，场上所有【粉丝】立即消失（包括糖糖施加的粉丝）。
        public static void RemoveAllFans(string why)
        {
            try
            {
                foreach (BattlePlayerData m in PveBoard.Monsters())
                {
                    if (m == null || m.buffContainer == null || !m.buffContainer.Contain(FanBuff)) continue;
                    PveLog.W("[passive] 30112 downed -> remove fan " + FanBuff + " from " + m.player.Id);
                    PveBuff.Remove(m.player.Id, FanBuff, why).Forget();
                }
            }
            catch (Exception e) { PveLog.W("[passive] remove fans EX " + e.GetType().Name + " " + e.Message); }
        }

        // 10411 复制忍者: effect cards used per hero / last effect card id
        private static readonly Dictionary<long, int> EffectCardCount = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> LastEffectCard = new Dictionary<long, int>();
        // 30412/30512/30513: per-move pass pairs (avoid double counting one pass)
        private static readonly HashSet<string> PassHealPairs = new HashSet<string>();
        // 30813 挚友的信任: applied once per session
        private static bool _bondApplied;
        // 11912 蓄势待发: round in which the once-per-round safe-point CD reduction fired
        private static readonly Dictionary<long, int> Pass11912Round = new Dictionary<long, int>();
        // 30812 线索分享: previous card-play max before this round's +1 (restored next round)
        private static readonly Dictionary<long, int> Pass30812BaseMax = new Dictionary<long, int>();
        // 12112 调查发现: completed uses of 20031 -> permanent +1 damage on later uses
        private static readonly Dictionary<long, int> Card12112Uses = new Dictionary<long, int>();

        public static void ResetState()
        {
            EffectCardCount.Clear();
            LastEffectCard.Clear();
            PassHealPairs.Clear();
            _bondApplied = false;
            Pass11912Round.Clear();
            Pass30812BaseMax.Clear();
            Card12112Uses.Clear();
        }

        // ---------------- round start ----------------

        public static void OnRoundStart(BattlePlayerData self, int round, int droppedTempCards)
        {
            long me = self.player.Id;
            try
            {
                // 30812 线索分享: 回合开始时若手牌数大于5，本回合出牌数+1.
                // The previous round's +1 is restored first, so this never leaks.
                if (Has(self, 30812))
                {
                    int baseMax;
                    if (Pass30812BaseMax.TryGetValue(me, out baseMax))
                    {
                        Pass30812BaseMax.Remove(me);
                        PvePlayerSkills.RestoreCardMax(me, baseMax, "30812 restore");
                    }
                    int hand = self.cardContainer != null ? self.cardContainer._HandCards.Count : 0;
                    if (hand > 5)
                    {
                        int curMax = self.Property.CardMaxVailUseCount.Value;
                        Pass30812BaseMax[me] = curMax;
                        PvePlayerSkills.RestoreCardMax(me, curMax + 1, "30812 hand>5");
                        PveLog.W("[passive] 30812 hand=" + hand + " >5 -> card play max "
                            + curMax + " -> " + (curMax + 1));
                    }
                }

                // 10311 鼓起勇气！: 上个回合没有受到伤害 -> 攻击力+3（受伤后清除）
                if (Has(self, 10311))
                {
                    int lastDamage;
                    bool hurtLastRound = PvePlayerSkills.LastDamageRoundMap.TryGetValue(me, out lastDamage)
                        && lastDamage >= round - 1;
                    bool applied;
                    PvePlayerSkills.NoDamageAtkMap.TryGetValue(me, out applied);
                    if (!hurtLastRound && !applied)
                    {
                        PvePlayerSkills.NoDamageAtkMap[me] = true;
                        PveLog.W("[passive] 10311 no damage last round -> atk +3");
                        PveData.AddAttr(me, 3, 0, "10311 鼓起勇气").Forget();
                        PveBuff.Insert(me, 1031101, 1, 10311, 0).Forget();
                    }
                    else if (hurtLastRound && applied)
                    {
                        PvePlayerSkills.NoDamageAtkMap[me] = false;
                        PveLog.W("[passive] 10311 damaged last round -> atk -3");
                        PveData.AddAttr(me, -3, 0, "10311 受到伤害清除").Forget();
                        PveBuff.Remove(me, 1031101, "10311 上个回合受伤").Forget();
                    }
                }

                // 10611 可爱即正义: HP<=50% -> 攻击力+3
                if (Has(self, 10611))
                    Evaluate10611(self, "round start");

                // 11312 养精蓄锐: 本回合未挑战别人 -> 回合结束获得1层(最多1层)
                if (Has(self, 11312))
                {
                    bool challenged;
                    PvePlayerSkills.ChallengedLastRoundMap.TryGetValue(me, out challenged);
                    if (!challenged && PvePlayerSkills.CalmStack(me) < 1)
                    {
                        PvePlayerSkills.NoteCalmStack(me, 1);
                        PveLog.W("[passive] 11312 calm stack -> 1");
                        TryPushCalmBuff(me);
                    }
                    PvePlayerSkills.ChallengedLastRoundMap[me] = PvePlayerSkills.IsChallengedThisRound(me);
                    PvePlayerSkills.MarkChallengedReset();
                }

                // 30211 无法承受的爱: 开局2层3021101，受到伤害时+1层(最多4层)
                if (Has(self, 30211))
                {
                    int stacks = PveSkillExtra.BuffProgress(me, 3021101);
                    if (stacks <= 0)
                    {
                        PveLog.W("[passive] 30211 initial 3021101 stacks = 2");
                        SetLoveStacks(me, 2, "30211 开局2层");
                    }
                }

                // 12211 物资补充: 回合结束时手牌<6 抽1张（以回合开始近似）
                if (Has(self, 12211))
                {
                    int handCount = self.cardContainer._HandCards.Count;
                    if (handCount < 6)
                    {
                        List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                        if (drawn.Count > 0)
                        {
                            PveData.GiveCard(me, drawn[0].CardId, "12211 物资补充", 12211).Forget();
                            PveLog.W("[passive] 12211 hand=" + handCount + " <6 -> draw " + drawn[0].CardId);
                        }
                    }
                }

                // 12012 被动防火墙: 回合开始时 2 格内没有怪物 -> 获得1张战斗牌 +
                // 1201202 (攻+2/防+2，1轮)
                if (Has(self, 12012))
                {
                    int selfLand = self.CharacterInst != null && self.CharacterInst.standLand != null
                        ? self.CharacterInst.standLand.Id : -1;
                    bool near = false;
                    foreach (BattlePlayerData m in PveBoard.Monsters())
                    {
                        if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                        if (m.Property.HP.Value <= 0) continue;
                        if (selfLand >= 0 && PveBoard.Distance(selfLand, m.CharacterInst.standLand.Id) <= 2)
                        {
                            near = true;
                            break;
                        }
                    }
                    if (!near)
                    {
                        int combat = PveSkillExtra.FindCombatCard();
                        if (combat != 0)
                            PveData.GiveCard(me, combat, "12012 被动防火墙", 12012).Forget();
                        PveBuff.Insert(me, 1201202, 1, 12012, 1).Forget();
                        PveData.AddAttr(me, 2, 2, "12012 被动防火墙攻防+2").Forget();
                        PvePlayerSkills.ArmTempAttr(me, 2, 2);
                        PveLog.W("[passive] 12012 no monster within 2 -> combat card " + combat
                            + " + 1201202 (atk/def +2 this round)");
                    }
                    else
                    {
                        PveLog.W("[passive] 12012 monster within 2 -> no effect");
                    }
                }

                // 30612 侦探出击 (3061101) / 30813 grants 3061101 and 3061201:
                // each stack is +1 atk, one stack drops at round start.
                int st306 = PveSkillExtra.BuffProgress(me, 3061201);
                if (st306 > 0)
                {
                    PveBuff.UpdateProgress(me, 3061201, st306 - 1).Forget();
                    PveData.AddAttr(me, -1, 0, "30612 回合结束减1层").Forget();
                    PveLog.W("[passive] 30612 stack " + st306 + " -> " + (st306 - 1));
                }
                int st306b = PveSkillExtra.BuffProgress(me, 3061101);
                if (st306b > 0)
                {
                    PveBuff.UpdateProgress(me, 3061101, st306b - 1).Forget();
                    PveData.AddAttr(me, -1, 0, "3061101 回合结束减1层").Forget();
                    PveLog.W("[passive] 3061101 stack " + st306b + " -> " + (st306b - 1));
                }

                // 30813 挚友的信任: 游戏开始时按队伍成员分发开局层数
                if (Has(self, 30813) && !_bondApplied)
                {
                    _bondApplied = true;
                    Apply30813(self, me);
                }

                Revive30713(self).Forget();

                // Re-attach hidden PK carrier buffs (death ClearBuff drops them).
                OnHeroReady(self);
            }
            catch (Exception e) { PveLog.W("[passive] round start EX " + e.GetType().Name + " " + e.Message); }
        }

        // 30813 挚友的信任: 开局给队里的希罗/橘雪莉/远野汉娜分发层数
        private static void Apply30813(BattlePlayerData self, long me)
        {
            try
            {
                foreach (BattlePlayerData h in PveBoard.AllHeroes())
                {
                    if (h == null || h.player == null) continue;
                    int hid = h.player.Hero.HeroId;
                    long pid = h.player.Id;
                    if (hid == 307)
                    {
                        PveBuff.Insert(pid, 3071301, 1, 30813, 0).Forget();
                        PveLog.W("[passive] 30813 gave 3071301 x1 to hero 307 pid=" + pid);
                    }
                    else if (hid == 306)
                    {
                        PveBuff.Insert(pid, 3061101, 2, 30813, 0).Forget();
                        PveData.AddAttr(pid, 2, 0, "30813 3061101 x2").Forget();
                        PveLog.W("[passive] 30813 gave 3061101 x2 (+2 atk) to hero 306 pid=" + pid);
                    }
                    else if (hid == 305)
                    {
                        PveBuff.Insert(pid, 3051201, 1, 30813, 0).Forget();
                        PveLog.W("[passive] 30813 gave 3051201 x1 to hero 305 pid=" + pid);
                    }
                }
            }
            catch (Exception e) { PveLog.W("[passive] 30813 EX " + e.GetType().Name + " " + e.Message); }
        }

        private static async UniTask Revive30713(BattlePlayerData self)
        {
            long me = self.player.Id;
            try
            {
                if (!Has(self, 30713) || self.Property.HP.Value > 0) return;
                int stacks = PveSkillExtra.BuffProgress(me, 3071301);
                if (stacks < 1) return;
                PveBuff.UpdateProgress(me, 3071301, stacks - 1).Forget();
                int maxHp = self.Property.maxHP + 1;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                HeroAttrEffect hp = cm.GetHpUpdate(me, self.Property.maxHP);
                hp.Hp.MaxHp = maxHp;
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Skill, Id = 30713 },
                    PlayerId = me,
                    EffectDatas = { hp }
                });
                PveData.AddAttr(me, 1, 0, "30713 从头开始").Forget();
                foreach (BattlePlayerData m in PveBoard.Monsters())
                {
                    if (m == null || m.Property == null || m.Property.HP.Value <= 0) continue;
                    if (m.buffContainer != null && m.buffContainer.Contain(3071402)) continue;
                    PveBuff.Insert(m.player.Id, 3071402, 1, 30713, 0).Forget();
                }
                PveWorld.ProgressPenalty += 1;
                if (PveManager.Current != null) PveManager.Current.PushProgressAfterDeath();
                PveLog.W("[passive] 30713 downed at round start, stack " + stacks + " -> " + (stacks - 1)
                    + ": revive, atk+1, maxHp+1, mark all monsters, progress-1");
            }
            catch (Exception e) { PveLog.W("[passive] 30713 EX " + e.GetType().Name + " " + e.Message); }
        }

        // Called once per hero at scene start (PveHeroSetup.ApplyOne): install hidden
        // carrier buffs whose BuffData modules implement PK-time passives.
        public static void OnHeroReady(BattlePlayerData self)
        {
            if (self == null) return;
            try
            {
                if (Has(self, 11611)) EnsureCarrier(self, 1161101).Forget();
                if (Has(self, 12512)) EnsureCarrier(self, 1251101).Forget();
                if (Has(self, 30714)) EnsureCarrier(self, 3071401).Forget();
                if (Has(self, 30112)) EnsureCarrier(self, 3011201).Forget();
                if (Has(self, 12912)) EnsureCarrier(self, 1291201).Forget();
                // 30213 一心同体 (糖糖 side): the same fan PK carrier, eligible only
                // while 301 is alive and has 30112+30113.
                if (Has(self, 30213)) EnsureCarrier(self, 3011201).Forget();
                // 30613 挚友守护: 305(远野汉娜) is the damage beneficiary; the carrier sits on 305.
                if (self.player != null && self.player.Hero.HeroId == 305)
                    EnsureCarrier(self, 3061301).Forget();
            }
            catch (Exception e) { PveLog.W("[passive] ready EX " + e.GetType().Name + " " + e.Message); }
        }

        private static async UniTask EnsureCarrier(BattlePlayerData self, int buffId)
        {
            try
            {
                long pid = self.player.Id;
                party.model.Buff found = null;
                if (self.player.serverPlayer != null)
                {
                    foreach (KeyValuePair<long, party.model.Buff> kv in self.player.serverPlayer.Hero.Buffs)
                        if (kv.Value != null && kv.Value.BuffId == buffId) { found = kv.Value; break; }
                }
                if (found == null)
                {
                    await PveBuff.Insert(pid, buffId, 1, 0, 0);
                    if (self.player.serverPlayer != null)
                        foreach (KeyValuePair<long, party.model.Buff> kv in self.player.serverPlayer.Hero.Buffs)
                            if (kv.Value != null && kv.Value.BuffId == buffId) { found = kv.Value; break; }
                }
                if (found == null || found.BuffData == null) return;
                if (buffId == 1161101)
                    found.BuffData.OnPKAttackStart = new SkillHandDiffAtkModule();
                else if (buffId == 1291201)
                    found.BuffData.OnPKAttackStart = new SkillTentacleAtkModule();
                else if (buffId == 3071401)
                {
                    found.BuffData.OnPKAttackStart = new SkillMarkAtkBonusModule();
                    found.BuffData.OnPKDefendStart = new SkillMarkStartModule();
                    found.BuffData.OnPkDefendEnd = new SkillMarkDefenderModule();
                }
                else if (buffId == 3011201)
                {
                    found.BuffData.OnPKAttackStart = new SkillFanModule();
                    found.BuffData.OnPKDefendStart = new SkillFanModule();
                }
                else if (buffId == 3061301)
                {
                    found.BuffData.OnPKDefendStart = new SkillBondDefendModule();
                }
                PveLog.W("[passive] carrier " + buffId + " modules attached for " + pid);
            }
            catch (Exception e) { PveLog.W("[passive] carrier EX " + buffId + " " + e.GetType().Name + " " + e.Message); }
        }

        private static void TryPushCalmBuff(long me)
        {
            try { PveBuff.Insert(me, PvePlayerSkills.CalmBuff, 1, 11312).Forget(); }
            catch (Exception e) { PveLog.W("[passive] calm buff EX " + e.Message); }
        }

        private static void Evaluate10611(BattlePlayerData self, string why)
        {
            long me = self.player.Id;
            bool low = self.Property.HP.Value * 2 <= self.Property.maxHP;
            bool applied;
            PvePlayerSkills.LowHpAtkMap.TryGetValue(me, out applied);
            if (low && !applied)
            {
                PvePlayerSkills.LowHpAtkMap[me] = true;
                PveLog.W("[passive] 10611 hp<=50% (" + why + ") -> atk +3");
                PveData.AddAttr(me, 3, 0, "10611 可爱即正义").Forget();
            }
            else if (!low && applied)
            {
                PvePlayerSkills.LowHpAtkMap[me] = false;
                PveLog.W("[passive] 10611 hp>50% (" + why + ") -> atk -3");
                PveData.AddAttr(me, -3, 0, "10611 恢复").Forget();
            }
        }

        // ---------------- hero damage ----------------

        public static void OnHeroDamaged(BattlePlayerData pd, int loss)
        {
            long me = pd.player.Id;
            try
            {
                // 10311 鼓起勇气: "受伤后清除" -- remove the +3 as soon as damage lands,
                // not at the next round start.
                bool courage;
                if (Has(pd, 10311) && PvePlayerSkills.NoDamageAtkMap.TryGetValue(me, out courage) && courage)
                {
                    PvePlayerSkills.NoDamageAtkMap[me] = false;
                    PveData.AddAttr(me, -3, 0, "10311 受伤立即清除").Forget();
                    PveBuff.Remove(me, 1031101, "10311 受伤立即清除").Forget();
                    PveLog.W("[passive] 10311 damaged -> +3 atk removed immediately");
                }

                // 10611 HP threshold
                if (Has(pd, 10611)) Evaluate10611(pd, "damaged");

                // 30211 无法承受的爱: 受到伤害 +1层3021101 (最多4层)
                if (Has(pd, 30211))
                {
                    int stacks = PveSkillExtra.BuffProgress(me, 3021101);
                    if (stacks < LoveMax)
                    {
                        PveLog.W("[passive] 30211 damaged -> 3021101 " + stacks + " -> " + (stacks + 1));
                        SetLoveStacks(me, stacks + 1, "30211 受伤");
                    }
                    else
                    {
                        PveLog.W("[passive] 30211 already at " + LoveMax + " stacks");
                    }
                }

                // 30113+30213 一心同体: 301 (超天酱) 每次受伤 -> 302 (糖糖) +1层爱，
                // 与302自己的30211分开结算, 仍受常规4层上限限制。
                if (Has(pd, 30113))
                {
                    BattlePlayerData tang = LoveTargetFor301Damage(pd);
                    if (tang != null)
                    {
                        int love = PveSkillExtra.BuffProgress(tang.player.Id, 3021101);
                        if (love < LoveMax)
                        {
                            PveLog.W("[passive] 30113 301 damaged -> 302 " + tang.player.Id
                                + " love " + love + " -> " + (love + 1));
                            SetLoveStacks(tang.player.Id, love + 1, "30113 超天酱受伤");
                        }
                        else
                        {
                            PveLog.W("[passive] 30113 301 damaged but 302 love already at " + LoveMax);
                        }
                    }
                }

                // 11212 受到伤害后：获得1层治愈，主动技CD-1
                if (Has(pd, 11212))
                {
                    PveLog.W("[passive] 11212 damaged -> +1 cure, skill cd -1");
                    TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                    cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                    {
                        Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 11212 },
                        PlayerId = me,
                        EffectDatas = { cm.GetCureUpdate(me, 1) }
                    }).Forget();
                    int cd = pd.Property.activeSkillCD.Value;
                    if (cd > 0)
                        pd.CharacterInst.UpdateActiveSkillCD(new MapField<int, int> { { pd.player.GetBattleActiveSkillId(), cd - 1 } });
                }

                // 30112 小天使请安 / 30113+30213: 超天酱被击倒，所有粉丝立即消失。
                if (pd.Property.HP.Value <= 0 && pd.player.Hero.HeroId == 301)
                    RemoveAllFans("30112 超天酱被击倒，清除全部粉丝");

                // 3021101 is cleared by ClearBuff on death, but its +ATK/-DEF is a
                // direct attribute write. Roll all remaining love stacks back now.
                if (pd.Property.HP.Value <= 0 && PveSkillExtra.BuffProgress(me, LoveBuff) > 0)
                    SetLoveStacks(me, 0, "30211 被击倒清理爱层数");

                // 1251201 is cleared by ClearBuff on death, but its +2 ATK per stack is
                // a direct attribute write. Roll the remaining stacks back now.
                if (pd.Property.HP.Value <= 0 && Has(pd, 12512)
                    && PveSkillExtra.BuffProgress(me, 1251201) > 0)
                {
                    int st125dead = PveSkillExtra.BuffProgress(me, 1251201);
                    PveData.AddAttr(me, -2 * st125dead, 0, "12512 被击倒回退攻击层数").Forget();
                    PveLog.W("[passive] 12512 death rollback 1251201 x" + st125dead + " -> atk -" + (2 * st125dead));
                }

                // 11511 剑气: 被击倒后清空所有层数
                if (pd.Property.HP.Value <= 0 && Has(pd, 11511))
                    PvePlayerSkills.ClearSlash(me, "被击倒");

                // 30715 挚友的期许: 被击倒后，若樱羽艾玛(308)为友方，使希罗获得1张随机卡牌
                if (pd.Property.HP.Value <= 0 && Has(pd, 30715))
                {
                    BattlePlayerData emma = null;
                    foreach (BattlePlayerData h in PveBoard.AllHeroes())
                    {
                        if (h != null && h.player != null && h.player.Hero.HeroId == 308
                            && h.Property.HP.Value > 0) { emma = h; break; }
                    }
                    if (emma != null)
                    {
                        List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>()
                            .cardManager.TryGetCards(1);
                        if (drawn.Count > 0)
                        {
                            PveData.GiveCard(me, drawn[0].CardId, "30715 挚友的期许", 30715).Forget();
                            PveLog.W("[passive] 30715 downed, 308 present -> " + me
                                + " gets random card " + drawn[0].CardId);
                        }
                    }
                    else
                    {
                        PveLog.W("[passive] 30715 downed but no ally 308 -> no card");
                    }
                }
            }
            catch (Exception e) { PveLog.W("[passive] damaged EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- monster killed by a hero ----------------

        // 10912 回收利用: 击倒怪物后，主动技能冷却时间-2
        public static void OnMonsterKilled(long killer)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(killer);
                if (pd == null || pd.characterType != CharacterType.Hero) return;
                if (!Has(pd, 10912)) return;
                int cd = pd.Property.activeSkillCD.Value;
                int now = Mathf.Max(0, cd - 2);
                if (now != cd && pd.CharacterInst != null)
                {
                    pd.CharacterInst.UpdateActiveSkillCD(
                        new MapField<int, int> { { pd.player.GetBattleActiveSkillId(), now } });
                    PveLog.W("[passive] 10912 monster killed -> active skill cd " + cd + " -> " + now);
                }
            }
            catch (Exception e) { PveLog.W("[passive] 10912 EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- own challenge ended (PveCoop TrackPkForChips) ----------------

        public static void OnOwnChallengeEnd(long attacker, long defender)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(attacker);
                BattlePlayerData dd = PveData.PD(defender);
                if (pd == null || pd.characterType != CharacterType.Hero) return;
                bool monster = dd != null && dd.characterType == CharacterType.Monster;

                // 30612 侦探出击: 主动挑战怪物后，获得1层3061201 (最多4层, 每层攻+1)
                if (monster && Has(pd, 30612))
                {
                    int st = PveSkillExtra.BuffProgress(attacker, 3061201);
                    if (st < 4)
                    {
                        PveLog.W("[passive] 30612 own challenge -> 3061201 " + st + " -> " + (st + 1));
                        PveBuff.Insert(attacker, 3061201, st + 1, 30612, 0).Forget();
                        PveData.AddAttr(attacker, 1, 0, "30612 侦探出击").Forget();
                    }
                    else
                    {
                        PveLog.W("[passive] 30612 already 4 stacks");
                    }
                }

                // 12012 被动防火墙: 自身挑战发起的战斗结束后，随机丢弃1张手牌中的战斗牌
                // 12002 远程侵入 explicitly says this battle does not trigger the passive
                // discard effect.
                if (monster && Has(pd, 12012) && !PvePlayerSkills.IsRemote12002Active(attacker, defender))
                {
                    List<HandCardData> hand = pd.cardContainer._HandCards;
                    List<int> combat = new List<int>();
                    for (int i = 0; i < hand.Count; i++)
                    {
                        HandCardData h = hand[i];
                        if (h == null || h.Config == null) continue;
                        if (h.Config.CardType == CardType.Attack || h.Config.CardType == CardType.Defend)
                            combat.Add(i);
                    }
                    if (combat.Count > 0)
                    {
                        int pick = combat[UnityEngine.Random.Range(0, combat.Count)];
                        int cardId = hand[pick].CardId;
                        hand.RemoveAt(pick);
                        TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                        cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                        {
                            Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 12012 },
                            PlayerId = attacker,
                            EffectDatas = { cm.GetCardUpdate(attacker, pd.cardContainer._CardInfos) }
                        }).Forget();
                        PveLog.W("[passive] 12012 own challenge ended -> discard combat card " + cardId);
                    }
                    else
                    {
                        PveLog.W("[passive] 12012 own challenge ended -> no combat card to discard");
                    }
                }
            }
            catch (Exception e) { PveLog.W("[passive] own-challenge EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- movement pass (overflow healing etc.) ----------------

        // 30412 交际花: 经过其他角色时，恢复双方1点生命值
        public static void OnHeroPassed(long mover, RepeatedField<int> nodeIds)
        {
            try
            {
                BattlePlayerData mp = PveData.PD(mover);
                if (mp == null || mp.characterType != CharacterType.Hero) return;
                HashSet<long> seen = new HashSet<long>();
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    int landId = nodeIds[i];
                    // 11912 蓄势待发: 1回合1次，经过/踩中保障点(FillingStation, Born 同源) -> CD-2
                    if (Has(mp, 11912))
                    {
                        UnitLand landed = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
                        if (landed != null && (landed.LandType == LandType.FillingStation || landed.LandType == LandType.Born))
                        {
                            int usedRound;
                            if (!Pass11912Round.TryGetValue(mover, out usedRound) || usedRound != PvePlayerSkills.RoundNow)
                            {
                                Pass11912Round[mover] = PvePlayerSkills.RoundNow;
                                int cd = mp.Property.activeSkillCD.Value;
                                int now = Mathf.Max(0, cd - 2);
                                if (now != cd && mp.CharacterInst != null)
                                {
                                    mp.CharacterInst.UpdateActiveSkillCD(
                                        new MapField<int, int> { { mp.player.GetBattleActiveSkillId(), now } });
                                    PveLog.W("[passive] 11912 passed FillingStation land " + landId
                                        + " -> active skill cd " + cd + " -> " + now);
                                }
                                else
                                {
                                    PveLog.W("[passive] 11912 safe point land " + landId + " (cd=" + cd + ")");
                                }
                            }
                        }
                    }
                    foreach (BattlePlayerData ally in PveBoard.AllHeroes())
                    {
                        if (ally == null || ally.player.Id == mover) continue;
                        if (ally.CharacterInst == null || ally.CharacterInst.standLand == null) continue;
                        if (ally.CharacterInst.standLand.Id != landId) continue;
                        if (!seen.Add(ally.player.Id)) continue;
                        string key = mover + ":" + ally.player.Id + ":" + PvePlayerSkills.RoundNow + ":" + i;
                        if (!PassHealPairs.Add(key)) continue;
                        if (Has(mp, 30412))
                        {
                            PveLog.W("[passive] 30412 passed " + ally.player.Id + " -> both heal 1");
                            PveData.Heal(mover, 1, "30412 交际花经过", 30412).Forget();
                            PveData.Heal(ally.player.Id, 1, "30412 交际花被经过", 30412).Forget();
                        }
                        OnPass30512(mover, ally.player.Id);
                        OnPass30513(mover, ally.player.Id);
                    }
                }
            }
            catch (Exception e) { PveLog.W("[passive] pass EX " + e.GetType().Name + " " + e.Message); }
        }

        // 30512 幻想千金: 经过友方角色 -> +1星币 +1层3051201；若持3050101且星币足够，
        // 向该友方转账3星币；3051201>=7 -> 3051202（此后经过友方再给该友方下次移动+2）。
        private static void OnPass30512(long mover, long ally)
        {
            BattlePlayerData mp = PveData.PD(mover);
            if (mp == null || !Has(mp, 30512)) return;
            PveData.AddGold(mover, 1, "30512 经过友方星币", 30512).Forget();
            int st = PveSkillExtra.BuffProgress(mover, 3051201) + 1;
            PveSkillExtra.AddBuffStack(mover, 3051201, 1, 30512, 0).Forget();
            PveLog.W("[passive] 30512 passed ally " + ally + " -> +1 gold, 3051201=" + st);
            bool alreadyAwake = mp.buffContainer != null && mp.buffContainer.Contain(3051202);
            if (st >= 7) PveBuff.Insert(mover, 3051202, 1, 30512, 0).Forget();
            // 3051202 (人偶完成): passing an ally gives that ally "next move +2".
            // Do not retroactively apply the newly acquired effect on the pass that
            // first reaches 7 layers; later passes use the state captured above.
            if (alreadyAwake)
                PveSkillExtra.GrantNextMoveBonus(ally, 3051203, 30512, "30512 经过友方角色");
            bool floating = mp.buffContainer != null && mp.buffContainer.Contain(3050101);
            if (floating && mp.Property.gold.Value >= 3)
            {
                PveData.AddGold(mover, -3, "30512 转账给友方", 30512).Forget();
                PveData.AddGold(ally, 3, "30512 收到转账", 30512).Forget();
                PveLog.W("[passive] 30512 floating + gold>=3 -> transfer 3 " + mover + " -> " + ally);
            }
        }

        // 30513 挚友祝福: 经过橘雪莉(306) -> 306 下次移动+2 +1层3061201
        private static void OnPass30513(long mover, long ally)
        {
            BattlePlayerData mp = PveData.PD(mover);
            BattlePlayerData ap = PveData.PD(ally);
            if (mp == null || ap == null || ap.player == null) return;
            if (!Has(mp, 30513)) return;
            if (ap.player.Hero.HeroId != 306) return;
            PveSkillExtra.GrantNextMoveBonus(ally, 3051302, 30513, "30513 挚友祝福");
            PveBuff.Insert(ally, 3061201, 1, 30513, 0).Forget();
            PveData.AddAttr(ally, 1, 0, "30513 3061201 攻击+1").Forget();
            PveLog.W("[passive] 30513 passed 橘雪莉(306) -> move +2, 3061201 +1");
        }

        // ---------------- dice ----------------

        // 12512 精密技巧: 闪避成功或反击后 +1 层 1251201 (max 3, 每层 ATK+2)。
        public static void OnDodgeOrCounter(long pid, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null) return;
                if (Has(pd, 12512))
                {
                    int st = PveSkillExtra.BuffProgress(pid, 1251201);
                    if (st >= 3)
                    {
                        PveLog.W("[passive] 12512 " + why + " -> already max 3 stacks");
                    }
                    else
                    {
                        PveLog.W("[passive] 12512 " + why + " -> 1251201 " + st + " -> " + (st + 1));
                        PveBuff.Insert(pid, 1251201, st + 1, 12512, 0).Forget();
                        PveData.AddAttr(pid, 2, 0, "12512 精密技巧(" + why + ")").Forget();
                    }
                }
                // 13012 and 13002: only a real counter (not a successful dodge)
                // grants 金鳞 and consumes a counter stack.
                if (why == "counter") PveSummons.OnCounterResolved(pid, why);
            }
            catch (Exception e) { PveLog.W("[passive] 12512/13012 " + why + " EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void OnHeroDice(BattlePlayerData pd, int points, int movePoint)
        {
            long me = pd.player.Id;
            try
            {
                // 11411 幸运点: 移动最终点数(movePoint, 含加成)为6 -> +6 星币
                if (movePoint == 6 && Has(pd, 11411))
                {
                    PveLog.W("[passive] 11411 final point 6 -> +6 gold");
                    PveData.AddGold(me, 6, "11411 幸运点", 11411).Forget();
                }

                // 12312 福祸相倚: 骰点(points, 原骰总和) 1 -> 20029, 6 -> 20027
                if (Has(pd, 12312))
                {
                    int card = points == 1 ? 20029 : (points == 6 ? 20027 : 0);
                    if (card != 0)
                    {
                        PveLog.W("[passive] 12312 dice=" + points + " -> card " + card);
                        PveData.GiveCard(me, card, "12312 福祸相倚", 12312).Forget();
                    }
                }

                // 30512 幻想千金: 移动最终点数 >=6 -> +1 星币
                if (movePoint >= 6 && Has(pd, 30512))
                {
                    PveLog.W("[passive] 30512 final point " + movePoint + " >=6 -> +1 gold");
                    PveData.AddGold(me, 1, "30512 幻想千金", 30512).Forget();
                }

                // 11711 移动充能: 每累计13点移动点数，交替 +1攻击 / +1防御
                if (Has(pd, 11711))
                {
                    int acc = PvePlayerSkills.MoveAccumMap.ContainsKey(me) ? PvePlayerSkills.MoveAccumMap[me] : 0;
                    acc += Mathf.Max(0, movePoint);
                    while (acc >= 13)
                    {
                        acc -= 13;
                        bool atk = PvePlayerSkills.ToggleMoveAlternate(me);
                        PveLog.W("[passive] 11711 13 move points -> " + (atk ? "atk +1" : "def +1"));
                        if (atk) PveData.AddAttr(me, 1, 0, "11711 移动充能攻击").Forget();
                        else PveData.AddAttr(me, 0, 1, "11711 移动充能防御").Forget();
                    }
                    PvePlayerSkills.MoveAccumMap[me] = acc;
                }
            }
            catch (Exception e) { PveLog.W("[passive] dice EX " + e.GetType().Name + " " + e.Message); }
        }

        // 12112 调查发现: each use of 20031 permanently adds +1 to future 20031 damage.
        // Incremented AFTER the card callback so the current use still uses the old count.
        public static int Get12112DamageBonus(long pid)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (pd == null || !Has(pd, 12112)) return 0;
            int n;
            return Card12112Uses.TryGetValue(pid, out n) ? n : 0;
        }

        public static void Note12112Use(long pid)
        {
            BattlePlayerData pd = PveData.PD(pid);
            if (pd == null || !Has(pd, 12112)) return;
            int n;
            Card12112Uses.TryGetValue(pid, out n);
            Card12112Uses[pid] = n + 1;
            PveLog.W("[passive] 12112 20031 used -> damage bonus " + n + " -> " + (n + 1));
        }

        // ---------------- card use (PveCardHook) ----------------

        // Called for every locally used card (UseEffectCardS2C, UseSkill=false).
        public static void OnCardUsed(long playerId, int cardId, RepeatedField<long> targets)
        {
            try
            {
                CardInfoConfigure cfg = PveData.CardCfg(cardId);
                if (cfg == null) return;
                CardType type = cfg.CardType;
                int cost = cfg.Cost;
                BattlePlayerData user = PveData.PD(playerId);
                if (user == null) return;

                // 12412 狐火: 自身或拥有1240202的目标使用费用>=2的攻击牌 -> 拥有者+1层
                if (type == CardType.Attack && cost >= 2)
                {
                    bool buffed = user.buffContainer != null && user.buffContainer.Contain(1240202);
                    foreach (BattlePlayerData h in PveBoard.AllHeroes())
                    {
                        if (h == null || h.player == null) continue;
                        if (!Has(h, 12412)) continue;
                        if (playerId != h.player.Id && !buffed) continue;
                        PveLog.W("[passive] 12412 owner=" + h.player.Id + " cost=" + cost
                            + " attack card by " + playerId + " (buffed=" + buffed + ") -> +1 layer 1241201");
                        PveSkillExtra.AddBuffStack(h.player.Id, 1241201, 1, 12412, 0).Forget();
                    }
                }

                // 10411 复制忍者: 每使用3张效果牌，复制最后使用的那张效果牌并加入手牌
                if (Has(user, 10411) && type == CardType.Effect)
                {
                    int n;
                    EffectCardCount.TryGetValue(playerId, out n);
                    n++;
                    EffectCardCount[playerId] = n;
                    LastEffectCard[playerId] = cardId;
                    PveLog.W("[passive] 10411 effect card " + cardId + " count=" + n);
                    if (n % 3 == 0)
                    {
                        PveData.GiveCard(playerId, cardId, "10411 复制忍者", 10411).Forget();
                        PveLog.W("[passive] 10411 3 effect cards -> copy last " + cardId);
                    }
                }

                // 12313 完美帮手: 对姬梦枫(123)使用20027时，目标获得1层1131201
                if (cardId == 20027 && targets != null)
                {
                    for (int ti = 0; ti < targets.Count; ti++)
                    {
                        BattlePlayerData tp = PveData.PD(targets[ti]);
                        if (tp == null || tp.player == null || tp.player.Hero.HeroId != 123) continue;
                        if (!Has(tp, 12313)) continue;
                        PveLog.W("[passive] 12313 20027 used on 123 -> target +1 layer 1131201");
                        PveSkillExtra.AddBuffStack(tp.player.Id, 1131201, 1, 12313, 0).Forget();
                    }
                }

                // 11012 有好有坏: 使用20002/20014后，恢复5格内所有友方2点生命
                if (Has(user, 11012) && (cardId == 20002 || cardId == 20014))
                {
                    int from = user.CharacterInst != null && user.CharacterInst.standLand != null
                        ? user.CharacterInst.standLand.Id : -1;
                    foreach (BattlePlayerData h in PveBoard.AllHeroes())
                    {
                        if (h == null || h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                        if (h.Property.HP.Value <= 0) continue;
                        if (from >= 0 && PveBoard.Distance(from, h.CharacterInst.standLand.Id) > 5) continue;
                        PveLog.W("[passive] 11012 card " + cardId + " -> heal ally " + h.player.Id + " +2");
                        PveData.Heal(h.player.Id, 2, "11012 有好有坏", 11012).Forget();
                    }
                }
            }
            catch (Exception e) { PveLog.W("[passive] card use EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- event ----------------

        public static void OnEventTriggered(BattlePlayerData pd)
        {
            try
            {
                // 12112 调查发现: 事件触发后获得1张20031
                if (Has(pd, 12112))
                {
                    PveLog.W("[passive] 12112 event -> card 20031");
                    PveData.GiveCard(pd.player.Id, 20031, "12112 调查发现", 12112).Forget();
                }
            }
            catch (Exception e) { PveLog.W("[passive] event EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- card given to another character ----------------

        // Called by the skills/passives that really hand a card to another seat:
        //   11812 双赢      : giver and receiver each +1 starlight (buff 1181201);
        //                     every 6 stacks -> permanent atk +1 / def +1.
        //   12612 湖沼之王  : giver (真梦梓) +1 stack 1261201; at 8 -> buff 1261204,
        //                     and 10012 becomes 10013 from then on.
        //   30812 线索分享  : giver gets a copy of the given card.
        public static void OnCardGiven(long giver, long recipient, int cardId, string why)
        {
            try
            {
                if (giver == 0L || recipient == 0L || giver == recipient) return;
                BattlePlayerData gp = PveData.PD(giver);
                if (gp == null) return;

                // 11812 双赢: "使友方角色获得卡牌时，双方获得1层星光"
                if (Has(gp, 11812))
                {
                    AddStar(giver, 1, why);
                    AddStar(recipient, 1, why);
                }

                // 12612 湖沼之王
                if (Has(gp, 12612))
                {
                    int cur = PveSkillExtra.BuffProgress(giver, 1261201);
                    int now = cur + 1;
                    PveLog.W("[passive] 12612 card given (" + why + ") -> 1261201 " + cur + " -> " + now);
                    PveSkillExtra.AddBuffStack(giver, 1261201, 1, 12612, 0).Forget();
                    if (now >= 8 && !(gp.buffContainer != null && gp.buffContainer.Contain(1261204)))
                    {
                        PveBuff.Insert(giver, 1261204, 1, 12612, 0).Forget();
                        ConvertAwakenedCards(giver, "12612 达到8层");
                    }
                }

                // 12613 小心思: 真梦梓(126)通过主动技能使天川苍鲤(130)获得卡牌后，130+1层反击
                if (Has(gp, 12613))
                {
                    BattlePlayerData rp = PveData.PD(recipient);
                    if (rp != null && rp.player != null && rp.player.Hero.HeroId == 130)
                    {
                        PveLog.W("[passive] 12613 " + giver + " gave card to 130 -> counter stack 10008");
                        PveSkillExtra.AddBuffStack(recipient, 10008, 1, 12613, 0).Forget();
                    }
                }

                // 30812 线索分享: 自身获得该卡牌的复制
                if (Has(gp, 30812))
                {
                    int copy = TransformCard(giver, cardId);
                    PveLog.W("[passive] 30812 copy of " + cardId + " -> " + copy + " for " + giver);
                    PveData.GiveCard(giver, copy, "30812 线索分享复制", 30812).Forget();
                }
            }
            catch (Exception e) { PveLog.W("[passive] card-given EX " + e.GetType().Name + " " + e.Message); }
        }

        private static void AddStar(long pid, int delta, string why)
        {
            int cur = PveSkillExtra.BuffProgress(pid, 1181201);
            PveSkillExtra.AddBuffStack(pid, 1181201, delta, 11812, 0).Forget();
            if (cur % 6 == 6 - delta)
            {
                PveLog.W("[passive] 11812 starlight reached 6 -> atk +1 def +1 for " + pid);
                PveData.AddAttr(pid, 1, 1, "11812 双赢星光").Forget();
            }
        }

        // 12612: when 真龙形态 (1261204) is acquired, every 10012 already in hand becomes
        // 10013 ("将手牌中及技能之后获得的10012转变为10013"). New cards are converted by
        // TransformCard on every GiveCard path.
        public static void ConvertAwakenedCards(long pid, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.cardContainer == null) return;
                List<HandCardData> hand = pd.cardContainer._HandCards;
                int n = 0;
                for (int i = 0; i < hand.Count; i++)
                {
                    HandCardData h = hand[i];
                    if (h == null || h.CardId != 10012) continue;
                    hand[i] = HandCardData.GetTutorialHandCardData(10013, h.IsTemp);
                    n++;
                }
                if (n == 0) return;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 12612 },
                    PlayerId = pid,
                    EffectDatas = { cm.GetCardUpdate(pid, pd.cardContainer._CardInfos) }
                }).Forget();
                PveLog.W("[passive] 12612 converted " + n + " x10012 -> 10013 in hand (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[passive] 12612 convert EX " + e.GetType().Name + " " + e.Message); }
        }

        // Card conversions that depend on a passive being active:
        //   12812 拦截者   : 20010 -> 20033
        //   12612 湖沼之王 : 10012 -> 10013 while 1261204 is up
        public static int TransformCard(long ownerPid, int cardId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(ownerPid);
                if (pd == null) return cardId;
                if (cardId == 10012 && Has(pd, 12612)
                    && pd.buffContainer != null && pd.buffContainer.Contain(1261204))
                    return 10013;
                if (cardId == 20010 && Has(pd, 12812))
                    return 20033;
            }
            catch (Exception e) { PveLog.W("[passive] transform EX " + e.GetType().Name + " " + e.Message); }
            return cardId;
        }
    }
}