using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using Core;
using Core.Net;
using Core.Tutorial;
using Core.Tutorial.Tools;
using Core.Unit;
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
    // 官方「角色养成」PVENurturance = Enhancement(1-6) + Break(潜能)，
    // 接到本地单机 82016。
    //
    // 数据来源（不写死角色数值）：
    //   PVENurturance.EnhancementDict[heroId].PVENurturanceEnhancementConfigureItems
    //     只有 Lv + DescriptionID；数值写在官方本地化文案里，也就是玩家在
    //     “升级/潜能”页面看到的原文（与用户截图逐字一致）。
    //   PVENurturance.BreakDict[talentId].AddPassiveSkills / ReplaceActiveSkill。
    //   Character.PvePassiveSkills + Break.Add - Break.Del = 战斗被动列表
    //     （cs/CharacterInfoConfigure.cs:1520）。
    // 因此这里解析官方文案，而不是按角色写表；38 个角色同一套规则。
    //
    // 所有数值都走官方 UpdateHeroAttrS2C -> BattleProperty 链路，不直接改
    // Property 显示值，也不做静默结算。
    // ------------------------------------------------------------------
    public static class PveNurture
    {
        // 官方 PVE 每名角色开局星币基底。客户端没有任何“英雄初始星币”字段
        // （CharacterHandle.Gold 只对怪物有效，hero=0），该值由服务端下发；
        // 多份官方攻略一致：辅助/支援模板 12 = 基底 6 + 等级3「初始星币+6」，
        // 输出型模板 6 且无返还。本地教程 1002 的 12 是剧本值，不是 PVE 规则。
        // 证据等级：中高（攻略多源一致，客户端无字段可硬证）。若主会话决定
        // 回退，只改这一个常量即可（12 = 旧本地表现）。
        public const int OfficialBattleBaseGold = 6;

        public const int ShopPassiveBase = 10111;    // 传奇商人（Character.PvePassiveSkills）
        public const int ShopPassiveTalent = 10112;  // 潜能激发 AddPassiveSkills
        public const int ShopTalentDescId = 101010;  // STRPVENurturance 潜能文案
        public const int ShopPassiveDescId = 101110; // STRSkill 传奇商人文案

        public class StarEffect
        {
            public int Star;
            public int Gold;
            public int MaxHp;
            public int Atk;
            public int Def;
            public int Move;
            public override string ToString()
            {
                return "star" + Star + "(gold+" + Gold + " maxhp+" + MaxHp
                    + " atk+" + Atk + " def+" + Def + " move+" + Move + ")";
            }
        }

        public class Profile
        {
            public int HeroId;
            public int Level;
            public int TalentId;
            public int InitGold;
            public int InitReroll;
            public int PerStarReroll;
            public readonly List<StarEffect> OnStar = new List<StarEffect>();
            public readonly List<int> Passives = new List<int>();
            public int ShopCardBonusBase;   // 10111：自己的战斗牌 +N
            public int ShopCardBonusAura;   // 10112：所有角色商店战斗牌 +N
            public int ShopEntryGold;       // 10111/10112 同文案：每次进店 +N 星币
            public bool HasDiscount;        // 10112：每卡概率降价
            public int DiscountPercent = 10;
            public int DiscountPrice = 1;
            public bool TransferDiscount;   // 10112：转账后一张降价（本地不可达）

            // 10111 与 10112 共用 DescID=101110（10112 是隐藏的升级版，IsShow=0），
            // 官方文案都是“+1 张战斗牌 / 进店 +1 星币”。按“升级版覆盖基础版”取
            // max，而不是把同一句话叠成 +2；10112 的“所有角色”仍作为队伍光环
            // （本地单机只有自己）。报告里把“若服务端按列表逐条叠加则应为 +2”列为存疑。
            public int ShopCardBonus { get { return Mathf.Max(ShopCardBonusBase, ShopCardBonusAura); } }
        }

        private static readonly Dictionary<long, Profile> Profiles = new Dictionary<long, Profile>();
        private static readonly Dictionary<long, int> LastStar = new Dictionary<long, int>();

        public static void Reset()
        {
            Profiles.Clear();
            LastStar.Clear();
        }

        public static int BattleBaseGold(int heroId)
        {
            // 目前只有 82016 本地单机使用；保留 heroId 参数便于以后按模式覆盖。
            return OfficialBattleBaseGold;
        }

        public static string Text(int id)
        {
            try
            {
                STRPVENurturanceLocalConfigure v;
                if (StaticConfigure.STRPVENurturance != null
                    && StaticConfigure.STRPVENurturance.LocalDict.TryGetValue(id, out v) && v != null)
                    return v.Simplified ?? "";
            }
            catch (Exception e) { PveLog.W("[nurture] STR read fail id=" + id + " " + e.Message); }
            return "";
        }

        public static string SkillText(int id)
        {
            try
            {
                STRSkillLocalConfigure v;
                if (StaticConfigure.STRSkill != null
                    && StaticConfigure.STRSkill.LocalDict.TryGetValue(id, out v) && v != null)
                    return v.Simplified ?? "";
            }
            catch (Exception e) { PveLog.W("[nurture] STRSkill read fail id=" + id + " " + e.Message); }
            return "";
        }

        // 去掉 FairyGUI/Unity 富文本标签（[color=#...]、[/color]、[b] ...）。
        private static string Clean(string s)
        {
            return Regex.Replace(s ?? "", @"\[/?[A-Za-z]+[^\]]*\]", "");
        }

        private static int Num(string text, string pattern)
        {
            Match m = Regex.Match(text ?? "", pattern);
            int v;
            if (m.Success && int.TryParse(m.Groups[1].Value, out v)) return v;
            return 0;
        }

        public static List<int> BattlePassives(int heroId, int talentId)
        {
            List<int> list = new List<int>();
            CharacterInfoConfigure cfg = PveData.HeroCfg(heroId);
            if (cfg != null) list.AddRange(cfg.PvePassiveSkills);
            PVENurturanceBreakConfigure br;
            if (talentId > 0 && StaticConfigure.PVENurturance.BreakDict.TryGetValue(talentId, out br) && br != null)
            {
                foreach (int add in br.AddPassiveSkills) if (!list.Contains(add)) list.Add(add);
                foreach (int del in br.DelPassiveSkills) list.Remove(del);
            }
            return list;
        }

        // 只接受“已解锁 + 达到官方解锁 PVE 等级”的潜能。账号 Talent 列表本身
        // 只含已解锁项，这里再按 Break.UnlockNeedPVELevel 兜底，避免异常存档
        // 让未解锁潜能生效。
        private static int ActiveTalent(int level, List<int> talents)
        {
            if (talents == null || talents.Count == 0) return 0;
            for (int i = talents.Count - 1; i >= 0; i--)
            {
                int id = talents[i];
                PVENurturanceBreakConfigure br;
                if (!StaticConfigure.PVENurturance.BreakDict.TryGetValue(id, out br) || br == null) continue;
                if (level < br.UnlockNeedPVELevel)
                {
                    PveLog.W("[nurture] talent " + id + " ignored: needs PVE level " + br.UnlockNeedPVELevel + ", account level " + level);
                    continue;
                }
                return id;
            }
            return 0;
        }

        public static Profile Build(int heroId, int level, List<int> talents)
        {
            Profile pf = new Profile { HeroId = heroId, Level = level };
            PVENurturanceEnhancementConfigure enh;
            if (StaticConfigure.PVENurturance.EnhancementDict.TryGetValue(heroId, out enh) && enh != null)
            {
                foreach (PVENurturanceEnhancementConfigureItem it in enh.PVENurturanceEnhancementConfigureItems)
                {
                    if (it.Lv > level) continue;
                    string txt = Text(it.DescriptionID);
                    if (string.IsNullOrEmpty(txt)) { PveLog.W("[nurture] no STR for desc " + it.DescriptionID + " hero=" + heroId); continue; }
                    ParseEnhancement(pf, it.Lv, it.DescriptionID, txt);
                }
            }
            else PveLog.W("[nurture] no EnhancementDict for hero " + heroId);

            pf.TalentId = ActiveTalent(level, talents);
            pf.Passives.AddRange(BattlePassives(heroId, pf.TalentId));

            // 10111 / 10112 的官方文案：
            //   10111 传奇商人：商店可购买的战斗牌数量+1，每次进入商店获得1星币。
            //   10112 潜能：所有角色商店可购买战斗卡牌数量+1，每张10%概率降至1星币；
            //              帕露南转账后当前商店一张降至1星币。
            // 两者都进入 GetBattlePassiveSkills 的合并结果（Add，无 Del）。但二者
            // 共用 DescID=101110，10112 是 IsShow 缺省的隐藏升级版，文案完全相同；
            // 这里按“升级版覆盖基础版”取 max，10112 的“所有角色”作为队伍光环。
            // 若官方服务端按列表逐条叠加，应改为相加（见报告未解决项）。
            if (pf.Passives.Contains(ShopPassiveBase))
            {
                string t = Clean(SkillText(ShopPassiveDescId));
                pf.ShopCardBonusBase = Mathf.Max(1, Num(t, @"数量\+(\d+)"));
                pf.ShopEntryGold = Mathf.Max(1, Num(t, @"获得(\d+)星币"));
                PveLog.W("[nurture] passive " + ShopPassiveBase + " text=\"" + t + "\" -> self +"
                    + pf.ShopCardBonusBase + " combat card, +" + pf.ShopEntryGold + " coin/entry");
            }
            if (pf.Passives.Contains(ShopPassiveTalent))
            {
                string t = Clean(Text(ShopTalentDescId));
                pf.ShopCardBonusAura = Mathf.Max(1, Num(t, @"数量\+(\d+)"));
                int pct = Num(t, @"(\d+)%");
                int price = Num(t, @"降价至(\d+)星币");
                int entryAura = Num(t, @"获得(\d+)星币");
                pf.HasDiscount = true;
                pf.DiscountPercent = pct > 0 ? pct : 10;
                pf.DiscountPrice = price > 0 ? price : 1;
                pf.TransferDiscount = Regex.IsMatch(t, @"转账后");
                if (entryAura > pf.ShopEntryGold) pf.ShopEntryGold = entryAura;
                PveLog.W("[nurture] talent " + pf.TalentId + " passive " + ShopPassiveTalent + " text=\"" + t
                    + "\" -> aura +" + pf.ShopCardBonusAura + " combat card, " + pf.DiscountPercent
                    + "%/card price " + pf.DiscountPrice + ", transferDiscount=" + pf.TransferDiscount);
            }
            if (pf.ShopCardBonusBase > 0 || pf.ShopCardBonusAura > 0)
                PveLog.W("[nurture] shop card bonus base+" + pf.ShopCardBonusBase + " aura+" + pf.ShopCardBonusAura
                    + " (same DescID 101110 -> upgrade, not stacked) => +" + pf.ShopCardBonus + " combat cards");
            return pf;
        }

        private static void ParseEnhancement(Profile pf, int lv, int descId, string txt)
        {
            string c = Clean(txt);
            int v = Num(c, @"初始星币\+(\d+)");
            if (v > 0)
            {
                pf.InitGold += v;
                PveLog.W("[nurture] cfg lv" + lv + " desc=" + descId + " '" + c + "' -> initial gold +" + v);
            }
            if (c.Contains("星星时"))
            {
                int per = Num(c, @"额外获得(\d+)次");
                if (per <= 0) per = 1;
                pf.PerStarReroll += per;
                PveLog.W("[nurture] cfg lv" + lv + " desc=" + descId + " '" + c + "' -> reroll +" + per + " per star");
            }
            else
            {
                int rr = Num(c, @"获得(\d+)次强化筹码重选次数");
                if (rr > 0)
                {
                    pf.InitReroll += rr;
                    PveLog.W("[nurture] cfg lv" + lv + " desc=" + descId + " '" + c + "' -> initial rerolls +" + rr);
                }
            }
            foreach (Match m in Regex.Matches(c, @"达到(\d+)星时([^。]*)"))
            {
                int star;
                if (!int.TryParse(m.Groups[1].Value, out star)) continue;
                string seg = m.Groups[2].Value;
                StarEffect se = null;
                foreach (StarEffect e in pf.OnStar) if (e.Star == star) { se = e; break; }
                if (se == null) { se = new StarEffect { Star = star }; pf.OnStar.Add(se); }
                se.Gold += Num(seg, @"立刻获得(\d+)星币");
                se.MaxHp += Num(seg, @"生命值上限\+(\d+)");
                se.Atk += Num(seg, @"攻击力\+(\d+)");
                se.Def += Num(seg, @"防御力\+(\d+)");
                se.Move += Num(seg, @"移动速度\+(\d+)");
                PveLog.W("[nurture] cfg lv" + lv + " desc=" + descId + " '" + c + "' -> " + se);
            }
        }

        public static Profile ProfileFor(long playerId)
        {
            Profile pf;
            return Profiles.TryGetValue(playerId, out pf) ? pf : null;
        }

        // 在 Pve82016Config.BuildSelf 末尾、BattleProperty 构造之前调用：
        // BattleProperty 的 gold / reRelicCount 直接读 Hero.Gold / Hero.ReRollNum。
        public static void ApplyBattleStart(Player p)
        {
            try
            {
                if (p == null || p.Hero == null) return;
                int lv = 0;
                List<int> talents = new List<int>();
                PveHeroStrengthen pv = p.Hero.PveHeroStrengthen;
                if (pv != null)
                {
                    lv = pv.Level;
                    foreach (int t in pv.Talent) talents.Add(t);
                }
                Profile pf = Build(p.Hero.HeroId, lv, talents);
                Profiles[p.Id] = pf;
                LastStar[p.Id] = 0;
                PveLog.W("[nurture] profile hero=" + pf.HeroId + " pveLv=" + lv + " talent=[" + string.Join(",", talents)
                    + "] talentActive=" + pf.TalentId + " passives=[" + string.Join(",", pf.Passives)
                    + "] initGold+" + pf.InitGold + " initReroll+" + pf.InitReroll + " perStarReroll+" + pf.PerStarReroll
                    + " starEffects=" + pf.OnStar.Count
                    + " shop=" + (pf.ShopCardBonus > 0 || pf.HasDiscount
                        ? ("+" + pf.ShopCardBonus + "card/+" + pf.ShopEntryGold + "coin"
                           + (pf.HasDiscount ? "/" + pf.DiscountPercent + "pct" : ""))
                        : "none"));
                if (pf.InitGold != 0)
                {
                    int old = p.Hero.Gold;
                    p.Hero.Gold = Mathf.Max(0, old + pf.InitGold);
                    PveLog.W("[nurture] initial star coins +" + pf.InitGold + " (base " + old + " -> " + p.Hero.Gold + ")");
                }
                if (pf.InitReroll != 0)
                {
                    int old = p.Hero.ReRollNum;
                    p.Hero.ReRollNum = Mathf.Max(0, old + pf.InitReroll);
                    PveLog.W("[nurture] chip rerolls +" + pf.InitReroll + " (" + old + " -> " + p.Hero.ReRollNum + ")");
                }
            }
            catch (Exception e) { PveLog.W("[nurture] ApplyBattleStart EX " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask OnStarChanged(long playerId, int oldStar, int newStar)
        {
            try
            {
                if (newStar <= oldStar) return;
                BattlePlayerData self = PveData.PD(playerId);
                if (self == null || self.characterType != CharacterType.Hero) return;
                Profile pf = ProfileFor(playerId);
                if (pf == null) { PveLog.W("[nurture] star change without profile pid=" + playerId); return; }
                int prev;
                LastStar.TryGetValue(playerId, out prev);
                if (prev > oldStar) oldStar = prev; // 已触发过的星不再重复
                LastStar[playerId] = newStar;
                PveLog.W("[nurture] seat=" + (self.player.Slot + 1) + " star " + oldStar + " -> " + newStar + " hero=" + pf.HeroId + " pveLv=" + pf.Level);
                for (int s = oldStar + 1; s <= newStar; s++)
                {
                    foreach (StarEffect e in pf.OnStar)
                    {
                        if (e.Star != s) continue;
                        PveLog.W("[nurture] fire " + e + " (reached " + s + " star)");
                        if (e.Gold > 0) await PveData.AddGold(playerId, e.Gold, "nurture star" + s + " gold");
                        if (e.MaxHp > 0) await AddMaxHp(playerId, e.MaxHp, "nurture star" + s + " maxhp");
                        if (e.Atk != 0 || e.Def != 0) await PveData.AddAttr(playerId, e.Atk, e.Def, "nurture star" + s + " atk/def");
                        if (e.Move != 0) await AddMove(playerId, e.Move, "nurture star" + s + " move");
                    }
                    if (pf.PerStarReroll > 0)
                        await AddReroll(playerId, pf.PerStarReroll, "nurture star" + s + " extra chip reroll");
                    // 82016 D3 star-up offers: Lv=SupLv=new star, first slot fixed to the new
                    // star quality (1 blue/2 purple/3 gold, 15/15). Four seats independent.
                    await PveRelicReward.OfferStar(playerId, s,
                        "star up " + oldStar + "->" + newStar + " (seat P" + (self.player.ChangeSlot + 1) + ")");
                }
                // clue 1004 = sum of all heroes' in-room star levels (>= 7).
                await PveClues.RecomputeStarSum("star change pid=" + playerId);
            }
            catch (Exception e) { PveLog.W("[nurture] OnStarChanged EX " + e.GetType().Name + " " + e.Message); }
        }

        // 官方文案是“生命值上限+N”，按字面只加上限、不回血（加油站原生的
        // 每次停留 +2 HP 仍然保留，二者不混算）。
        public static async UniTask AddMaxHp(long playerId, int add, string why)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || add <= 0 || pd.characterType != CharacterType.Hero) return;
            int oldHp = pd.Property.HP.Value;
            int oldMax = pd.Property.maxHP;
            int newMax = oldMax + add;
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
                        Hp = new HeroHpChangeS2C
                        {
                            PlayerId = playerId,
                            ChangeHp = 0,
                            OriHp = oldHp,
                            CurrHp = oldHp,
                            RealChangeHp = 0,
                            MaxHp = newMax
                        }
                    }
                }
            });
            PveLog.W("[nurture] max hp +" + add + " (" + why + ") -> " + pd.Property.HP.Value + "/" + pd.Property.maxHP);
            await PveRelics.SyncMaxHpChip(playerId, "nurture max hp: " + why);
        }

        // HeroAddMoveChangeS2C -> BattleProperty.OnChangeExtraMovePoint（移动速度 +N）。
        public static async UniTask AddMove(long playerId, int add, string why)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || add == 0 || pd.characterType != CharacterType.Hero) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            int addMove = pd.Property.ExtraAddMovePoint.Value + add;
            int decMove = pd.Property.ExtraMinusMovePoint.Value;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = playerId,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = playerId,
                        AddMove = new HeroAddMoveChangeS2C { PlayerId = playerId, CurrAddMove = addMove, CurrDecMove = decMove }
                    }
                }
            });
            PveLog.W("[nurture] move +" + add + " (" + why + ") -> extraMove=" + pd.Property.ExtraMovePoint);
        }

        // HeroReRollChangeS2C -> BattleProperty.OnReRelicCountChanged（强化筹码重选次数）。
        public static async UniTask AddReroll(long playerId, int add, string why)
        {
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || add == 0 || pd.characterType != CharacterType.Hero) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            int cur = pd.Property.reRelicCount.Value;
            int next = Mathf.Max(0, cur + add);
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 0L },
                PlayerId = playerId,
                EffectDatas =
                {
                    new HeroAttrEffect
                    {
                        PlayerId = playerId,
                        Reroll = new HeroReRollChangeS2C { PlayerId = playerId, ReRollNum = next }
                    }
                }
            });
            PveLog.W("[nurture] chip rerolls +" + add + " (" + why + ") -> " + pd.Property.reRelicCount.Value);
        }

        public static bool IsLocalPve()
        {
            if (PveManager.Current == null) return false;
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                return room != null && room.MapType == 10 && room.MapId == 82016;
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------
    // 加油站：vanilla Stay 先按 Upgrade[5] 的 15/20/25 扣币并 GetLVUpdate 升星，
    // 之后读取 Property.level 的前后差异，触发对应等级的养成效果。
    // ------------------------------------------------------------------
    public class PveNurtureFilling : TutorialLandFillingStation
    {
        public override async UniTask Stay(int landId, long playerId)
        {
            int before = 0;
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd != null) before = pd.Property.level.Value;
            }
            catch (Exception e) { PveLog.W("[nurture] filling pre-level read fail " + e.Message); }
            try
            {
                await base.Stay(landId, playerId);
            }
            catch (Exception e) { PveLog.W("[nurture] filling vanilla Stay EX " + e.GetType().Name + " " + e.Message); }
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null) return;
                int after = pd.Property.level.Value;
                PveLog.W("[nurture] filling station land=" + landId + " star " + before + " -> " + after
                    + " (gold=" + pd.Property.gold.Value + ")");
                if (after > before) await PveNurture.OnStarChanged(playerId, before, after);
            }
            catch (Exception e) { PveLog.W("[nurture] filling post-level EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // ------------------------------------------------------------------
    // 商店：官方商店由服务端生成，本地用官方 PVEShopBuyC2S 结构重建。
    //   - 基准 3 张：2 张效果牌 + 1 张战斗牌（官方攻略：两张随机效果牌 +
    //     一张随机战斗牌，价 3）。
    //   - 10111 自己的战斗牌 +1；10112 光环再 +1（仅本人单机时都作用在本人）。
    //   - 10112：每张卡 10% 概率降到 1 星币。
    // 显示价差：客户端把 Skill[10112].Params.Last() 当“折扣价”，3.3.0 原值
    // 是 2（旧社区值 1 的两倍）；这里不改官方配置，而是用协议自带的
    // Gold / DisCountGold 做等价显示：Gold=3+1、DisCountGold=1 →
    // 普通卡显示 3、潜力卡显示 1，成交仍按实际显示价结算（见 buy hook）。
    // ------------------------------------------------------------------
    public class PveNurtureShop : TutorialLandPveshop
    {
        public const int BaseEffectCards = 2;   // 官方商店基准：2 张效果牌
        public const int BaseCombatCards = 1;   // 官方商店基准：1 张战斗牌
        public const int ChargedPerCard = 3;    // TutorialLandPveshop.RequestPVEShopBuyC2S 固定 3/张

        public static readonly Dictionary<int, int> Prices = new Dictionary<int, int>();
        public static bool[] Snapshot = new bool[0];
        public static int LastPrice = 3;
        private static FieldInfo _baseCtsField;
        private static CtsInfo _cts;

        public static int BasePrice()
        {
            try
            {
                GameModeInfoConfigure gm = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.MapType.GetGameModeInfoConfigure();
                if (gm != null && gm.Battlecost > 0) return gm.Battlecost;
            }
            catch (Exception e) { PveLog.W("[nurture] Battlecost read fail " + e.Message); }
            return 3;
        }

        // 客户端当前把 Skill[10112].Params.Last() 当折扣价。该值在 3.3.0 是 2
        // （旧版 1 的两倍），与官方文案“1 星币”不一致；只读，不改配置。
        public static int RawDiscountDisplay()
        {
            SkillInfoConfigure sk = PveData.SkillCfg(PveNurture.ShopPassiveTalent);
            if (sk != null && sk.Params.Count > 0) return sk.Params[sk.Params.Count - 1];
            return 0;
        }

        public override async UniTask Pass(int landId, long playerId)
        {
            await OpenShop(landId, playerId, drawCard: false);
        }

        public override async UniTask Stay(int landId, long playerId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd != null)
                {
                    List<HandCardData> draw = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                    pd.cardContainer._HandCards.AddRange(draw);
                    TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                    await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                    {
                        Cause = new CauseOrigin { S = CauseOrigin.Types.source.ShopOpen, Id = landId },
                        PlayerId = playerId,
                        EffectDatas = { cm.GetCardUpdate(playerId, pd.cardContainer._CardInfos) }
                    });
                }
            }
            catch (Exception e) { PveLog.W("[nurture] shop stay draw EX " + e.Message); }
            await OpenShop(landId, playerId, drawCard: true);
        }

        private static int DrawOne(HashSet<int> seen, bool combat, out int tries)
        {
            tries = 0;
            for (int i = 0; i < 60; i++)
            {
                tries++;
                List<HandCardData> got = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                if (got == null || got.Count == 0) break;
                int id = got[0].CardId;
                CardInfoConfigure cfg = PveData.CardCfg(id);
                if (cfg == null) continue;
                bool ok = combat
                    ? (cfg.CardType == CardType.Attack || cfg.CardType == CardType.Defend)
                    : (cfg.CardType == CardType.Effect);
                if (!ok || seen.Contains(id)) continue;
                seen.Add(id);
                return id;
            }
            return 0; // 由调用方兜底
        }

        private static List<int> BuildShopCards(int combatBonus)
        {
            List<int> cards = new List<int>();
            HashSet<int> seen = new HashSet<int>();
            for (int i = 0; i < BaseEffectCards; i++)
            {
                int t;
                cards.Add(DrawOne(seen, combat: false, out t));
            }
            for (int i = 0; i < BaseCombatCards + combatBonus; i++)
            {
                int t;
                cards.Add(DrawOne(seen, combat: true, out t));
            }
            // 过滤失败项后兜底随机补足，保证数量（不静默少牌）。
            int want = BaseEffectCards + BaseCombatCards + combatBonus;
            while (cards.Count < want) cards.Add(0);
            for (int i = 0; i < cards.Count; i++)
            {
                if (cards[i] == 0)
                {
                    List<HandCardData> got = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(1);
                    if (got != null && got.Count > 0) cards[i] = got[0].CardId;
                }
            }
            return cards;
        }

        private async UniTask OpenShop(int landId, long playerId, bool drawCard)
        {
            try
            {
                if (!PveNurture.IsLocalPve()) return;
                if (!SimpleSingletonProvider<GameLogicManager>.inst.account.IsSelf(playerId)) return;
                // LandLogic 可能在本场景重新初始化并重置 S2C 委托；开店时再确保一次。
                PveNurtureShopHook.Install();
                PveNurture.Profile pf = PveNurture.ProfileFor(playerId);
                if (pf == null) PveLog.W("[nurture] shop open without profile pid=" + playerId);
                int bonus = pf != null ? pf.ShopCardBonus : 0;
                List<int> cards = BuildShopCards(bonus);
                int price = BasePrice();
                int rawDisplay = RawDiscountDisplay();
                int displayOffset = (pf != null && pf.HasDiscount && rawDisplay > pf.DiscountPrice)
                    ? rawDisplay - pf.DiscountPrice : 0;
                // 50026 会员推荐信: "商店卡牌的售价-1" for the seat that owns it.
                int priceShift = PveRelics.ShopPriceShift(playerId);
                int discountShift = priceShift < 0 ? 1 : 0;
                LandLogic land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                land.CardShopAction = new party.model.Action { PlayerId = playerId, Sn = UIDGenerator.NextUID() };
                PVEShopBuyC2S data = new PVEShopBuyC2S
                {
                    Gold = price + displayOffset,
                    // Shifting DisCountGold by 1 makes both the normal and the discount
                    // display 1 cheaper without inventing a second price field.
                    DisCountGold = displayOffset + discountShift,
                    AssistGold = 5
                };
                Prices.Clear();
                for (int i = 0; i < cards.Count; i++)
                {
                    data.Cards.Add(cards[i]);
                    data.Alreadys.Add(false);
                    bool free = false;
                    if (pf != null && pf.HasDiscount)
                    {
                        int roll = UnityEngine.Random.Range(0, 100);
                        free = roll < pf.DiscountPercent;
                        PveLog.W("[nurture] shop roll card=" + cards[i] + " roll=" + roll + "/100 < "
                            + pf.DiscountPercent + " -> price " + (free ? pf.DiscountPrice : price));
                    }
                    data.TalentSkillFreeCard.Add(free);
                    int shown = free ? (pf != null ? pf.DiscountPrice : 1) : price;
                    Prices[i] = Mathf.Max(0, shown + priceShift);
                }
                land.PVEShopData = data;
                Snapshot = new bool[cards.Count];
                LastPrice = Mathf.Max(0, price + priceShift);
                if (priceShift != 0)
                    PveLog.W("[nurture] 50026 会员推荐信: card price shift " + priceShift
                        + " for " + playerId + " (normal " + price + " -> " + Mathf.Max(0, price + priceShift)
                        + ", discount " + (pf != null ? pf.DiscountPrice : 1) + " -> "
                        + Mathf.Max(0, (pf != null ? pf.DiscountPrice : 1) + priceShift) + ")");
                PveLog.W("[nurture] shop open land=" + landId + " draw=" + drawCard
                    + " slots=base3(2effect+1combat)+" + bonus + "=" + cards.Count
                    + " price=" + price + " displayGold=" + data.Gold + " displayDiscount=" + displayOffset
                    + " cards=[" + string.Join(",", cards) + "]"
                    + " prices=[" + string.Join(",", new List<int>(Prices.Values).ConvertAll(x => x.ToString()).ToArray()) + "]");

                // Pass（路过）和 Stay（停留）在同一回合同一格都会开店，进店 +1 只算一次。
                if (pf != null && pf.ShopEntryGold > 0 && PayEntryOnce(playerId, landId))
                    await PveData.AddGold(playerId, pf.ShopEntryGold, "nurture 10111 shop entry coin");

                if (_baseCtsField == null)
                    _baseCtsField = typeof(TutorialLandPveshop).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance);
                _cts = SimpleSingletonProvider<DelaySignalManager>.inst.CreatCts();
                if (_baseCtsField != null) _baseCtsField.SetValue(this, _cts);

                await SimpleSingletonProvider<UIManager>.inst.landShop.OpenPVECardShop();
                // B3: MapType10 hides the official ATM transfer button; re-show it so the
                // transfer (and thus 50041/50042/50093/50098) is reachable through the official UI.
                PveB3Transfer.EnableTransferButton();
                await SimpleSingletonProvider<DelaySignalManager>.inst.WaitUntilCanceled(_cts);
            }
            catch (Exception e) { PveLog.W("[nurture] shop open EX " + e.GetType().Name + " " + e.Message); }
        }

        private static readonly HashSet<string> EntryPaid = new HashSet<string>();

        public static void ResetEntry() { EntryPaid.Clear(); }

        private static bool PayEntryOnce(long playerId, int landId)
        {
            int round = -1;
            try { round = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.Round; } catch { }
            string key = playerId + ":" + landId + ":" + round;
            if (EntryPaid.Contains(key)) return false;
            EntryPaid.Add(key);
            return true;
        }

        public static void CancelWait()
        {
            try { if (_cts != null) _cts.Cancel(); } catch { }
        }
    }

    // 包裹 PVEShopBuyS2C 回调：vanilla 教程购买固定扣 3/张，成交后按
    // “实际扣款 - 显示价合计”补回，净价 = 显示价。按实际扣款计算，避免
    // 玩家只有 1 币时被金币下限钳制后多退。
    public static class PveNurtureShopHook
    {
        private static bool _installed;
        private static PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate _orig;
        private static PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate _wrap;
        [ThreadStatic] private static int _reentry;

        public static void Install()
        {
            try
            {
                PVEShopBuyS2CRPC rpc = MonoSingletonProvider<NetManager>.inst.RPC.PVEShopBuyS2C;
                if (rpc == null) return;
                if (_installed && !PveRpcSafeBind.IsVanillaGameDelegate(rpc.OnPVEShopBuyS2CServerCallBackAsync))
                    return;
                if (_wrap == null) _wrap = OnBuy;
                _orig = PveRpcSafeBind.ResolveVanillaPveShopBuy();
                if (_orig == null)
                {
                    PveLog.W("[nurture] shop buy hook skipped: vanilla delegate unavailable");
                    return;
                }
                _installed = true;
                if (!object.ReferenceEquals(rpc.OnPVEShopBuyS2CServerCallBackAsync, _wrap))
                {
                    rpc.OnPVEShopBuyS2CServerCallBackAsync = _wrap;
                }
                PveLog.W("[nurture] shop buy hook installed (cycle-proof vanilla bind)");
            }
            catch (Exception e) { PveLog.W("[nurture] shop buy hook EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                PVEShopBuyS2CRPC rpc = MonoSingletonProvider<NetManager>.inst.RPC.PVEShopBuyS2C;
                if (rpc != null && _wrap != null && object.ReferenceEquals(rpc.OnPVEShopBuyS2CServerCallBackAsync, _wrap))
                {
                    rpc.OnPVEShopBuyS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaPveShopBuy() ?? _orig;
                    PveLog.W("[nurture] shop buy hook uninstalled");
                }
            }
            catch (Exception e) { PveLog.W("[nurture] shop buy hook uninstall EX " + e.Message); }
            _installed = false;
        }

        private static async UniTask OnBuy(PVEShopBuyS2C model, int errId, bool isDispatch)
        {
            if (!_installed || !PveCoop.Active || _reentry >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaPveShopBuy(model, errId, isDispatch);
                return;
            }
            _reentry++;
            try
            {
                await PveRpcSafeBind.InvokeVanillaPveShopBuy(model, errId, isDispatch);
                try
                {
                    if (model == null || errId != 0 || model.IsClose) return;
                    if (!PveNurture.IsLocalPve()) return;
                    LandLogic land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                    PVEShopBuyC2S data = land == null ? null : land.PVEShopData;
                    if (data == null || PveNurtureShop.Snapshot.Length != data.Alreadys.Count) return;
                    int shownSum = 0;
                    int count = 0;
                    BattlePlayerData pd = PveData.PD(model.PlayerId);
                    int goldBefore = pd == null ? 0 : pd.Property.gold.Value;
                    for (int i = 0; i < data.Alreadys.Count; i++)
                    {
                        if (!data.Alreadys[i] || PveNurtureShop.Snapshot[i]) continue;
                        PveNurtureShop.Snapshot[i] = true;
                        int shown;
                        if (!PveNurtureShop.Prices.TryGetValue(i, out shown)) shown = PveNurtureShop.LastPrice;
                        shownSum += shown;
                        count++;
                        PveLog.W("[nurture] shop buy index=" + i + " card=" + data.Cards.GetSafeByIndex(i)
                            + " shown=" + shown + " vanillaCharged=" + PveNurtureShop.ChargedPerCard);
                    }
                    if (count == 0) return;
                    RefundLater(model.PlayerId, goldBefore, shownSum, count).Forget();
                }
                catch (Exception e) { PveLog.W("[nurture] shop buy hook EX " + e.GetType().Name + " " + e.Message); }
            }
            finally
            {
                _reentry--;
            }
        }

        private static async UniTaskVoid RefundLater(long playerId, int goldBefore, int shownSum, int count)
        {
            await UniTask.DelayFrame(2);
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null) return;
                int goldAfter = pd.Property.gold.Value;
                int paid = goldBefore - goldAfter;
                if (paid < 0) paid = 0;
                int refund = paid - shownSum;
                PveLog.W("[nurture] shop buy settle count=" + count + " gold " + goldBefore + "->" + goldAfter
                    + " actuallyPaid=" + paid + " shownSum=" + shownSum + " refund=" + Mathf.Max(0, refund));
                if (refund > 0)
                    await PveData.AddGold(playerId, refund, "nurture shop discount refund");
                else if (refund < 0)
                    PveLog.W("[nurture] WARN shop underpaid by " + (-refund) + " (UI/price mismatch)");
            }
            catch (Exception e) { PveLog.W("[nurture] shop refund EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 转账降价：官方 10112 文案“帕露南转账后，使当前商店内的一张卡牌降价至1星币”。
    // 本地单机没有队友，且 MapType==10 时 LandShopWindow 隐藏转账按钮
    // （cs/UI/LandShopWindow.cs:113-121），所以这条只在多人房间可达；这里只
    // 提供一个无副作用的纯函数给未来多人接线，不替换 RPC、不伪造 UI。
    public static class PveNurtureTransfer
    {
        public static bool TryApplyDiscount(PVEShopBuyC2S data, PveNurture.Profile pf)
        {
            if (data == null || pf == null || !pf.HasDiscount) return false;
            for (int i = 0; i < data.TalentSkillFreeCard.Count && i < data.Alreadys.Count; i++)
            {
                if (data.Alreadys[i] || data.TalentSkillFreeCard[i]) continue;
                data.TalentSkillFreeCard[i] = true;
                PveNurtureShop.Prices[i] = pf.DiscountPrice;
                PveLog.W("[nurture] transfer discount (prepared, unreachable offline): index=" + i
                    + " card=" + data.Cards.GetSafeByIndex(i) + " -> " + pf.DiscountPrice);
                return true;
            }
            return false;
        }
    }

    // 疾行地块修复：原版 TutorialLandMoveAgain.Stay 仅在 GameLoop is DefaultGameLoop 时触发，
    // 导致本地 4 席 PveCoopTurnLoop 下踩 16/34/38/39 疾行格静默失效。此处接入 PveSummons.AddExtraMove。
    public class PveMoveAgainLand : BaseTutorialLand
    {
        public override UniTask Pass(int landId, long playerId) => UniTask.CompletedTask;

        public override UniTask Stay(int landId, long playerId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd != null && pd.characterType == CharacterType.Hero && pd.Property != null && pd.Property.HP.Value > 0)
                {
                    PveSummons.AddExtraMove(playerId, 1);
                    PveLog.W("[nurture] MoveAgain land=" + landId + " pid=" + playerId + " -> +1 extra move queued");
                }
            }
            catch (Exception e) { PveLog.W("[nurture] MoveAgain EX " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    public static class PveNurtureInstall
    {
        public static void Install(TutorialBoardManager bm)
        {
            try
            {
                // Profiles were created in Pve82016Config.BuildSelf (before InitScene);
                // do not clear them here.
                PveNurtureShop.Prices.Clear();
                PveNurtureShop.ResetEntry();
                PveNurtureShop.Snapshot = new bool[0];
                TutorialBoardLandManager lm = bm.landManager;
                FieldInfo f = typeof(TutorialBoardLandManager).GetField("Lands", BindingFlags.NonPublic | BindingFlags.Instance);
                IDictionary lands = f == null ? null : (IDictionary)f.GetValue(lm);
                if (lands != null)
                {
                    lands[(int)LandType.Pveshop] = new PveNurtureShop();
                    lands[(int)LandType.FillingStation] = new PveNurtureFilling();
                    lands[(int)LandType.Born] = new PveNurtureFilling();
                    lands[(int)LandType.MoveAgain] = new PveMoveAgainLand();
                    PveLog.W("[nurture] land hooks: Pveshop/FillingStation/Born/MoveAgain replaced (lands=" + lands.Count + ")");
                }
                else PveLog.W("[nurture] land dict not found, shop/star hooks not installed");

                PveNurtureShopHook.Install();
                if (PveManager.Current != null && PveManager.Current.PveConfig != null)
                    PveLog.W("[nurture] base gold model=" + PveNurture.OfficialBattleBaseGold
                        + " (official guides: support 12 = base 6 + lv3 +6; output 6)");
            }
            catch (Exception e) { PveLog.W("[nurture] install EX " + e.GetType().Name + " " + e.Message); }
        }
    }
}