using System;
using System.Collections.Generic;

namespace XingShu.Advisor.Engine
{
    public enum SkillTargetPolicy
    {
        Generic = 0,
        RemoteNoCounterRangeGt2 = 1, // 南希露: >2格无反击，优先高均伤/低防/可斩杀目标
        LowestHpKillable = 2,        // Z3000/美咲/二阶堂希罗: 优先低血可斩杀触发击倒重置/处决
        HighHpBossDebuff = 3,        // 蓝海晴/摩西/邦妮: 优先高血精英/Boss挂易伤或印记
        LowestHpAlly = 4,            // 恋/璐璐/多萝西: 优先低血残血队友保命/治疗
        HighestAtkAlly = 5,          // 姬梦朝/照/樱羽艾玛/阿尔/吉尔: 优先高输出队友赋能/发牌
        SelfBurstHighHand = 6,       // 梅加斯/米米/娜蒂斯: 手牌多时开技能爆发
        SelfRichShop = 7,            // 帕露南: 星币充足时远程开商店
        SelfLowHpThreshold = 8,      // 帕帕拉/姬梦枫/主播女孩: 控血线/养精蓄锐/层数释放
        SelfMoveSpeedBurst = 9,      // 星魅琉华/茉莉/远野汉娜/玲玲: 移速/冲锋碾压收益
        SelfEventTrigger = 10,       // 芬妮: 高收益格/事件格前触发
        SelfSafetyShield = 11,       // 阿兰娜/苍鲤: 免疫/反击防御节奏
        SelfCardCombo = 12,          // 小町/凛/真梦梓/赛克斯/派德曼/潘大猛/墨影/超天酱/橘雪莉
    }

    public enum CardSemanticRole
    {
        Other = 0,
        AttackBattle = 1,
        DefendBattle = 2,
        DirectDamageMonster = 3,  // 轨道炮/定向爆破/激光/板砖/高升炮/活体书页
        HealSustain = 4,          // 蛋糕/汉堡/以毒攻毒/奢华大餐/甜甜圈/符卡-福
        RemoteDiceMove = 5,       // 遥控骰子/命运的指引/方向抉择/定向加速/加急加快/支援/彩羽
        CardDrawEconomy = 6,      // 你有我有/大聪明软糖/抢夺/拾荒/吉星高照
        BuildingCard = 7,         // 疾行菇/仙品杨桃/芳香蜜桃/招财树/开花仙人球/电流蒲公英
        SelfAtkBuffHpCost = 8,    // 王之力/丧心病狂/狂暴 (自伤或高风险加攻爆发!)
        SelfDefBuff = 9,          // 岿然不动
        AllyBuff = 10,            // 鼓舞/能量补充棒/人机交融
        TrapObstacle = 11,        // 路障/强化拒止/钓鱼执法/爆破专家
        CurseHotPotato = 12,      // 符卡-祸/是他干的/罪证嫌疑 (留手回合末掉血，必须优先甩出!)
        CounterReaction = 13,     // 保护屏障/以牙还牙/错误的目标 (被动反制牌，不能主动出)
    }

    public readonly struct CardTacticalSpec
    {
        public readonly int CardId;
        public readonly CardSemanticRole Role;
        public readonly int Range;
        public readonly int BaseDamage;
        public readonly int SelfHpCost;
        public readonly int AtkGain;
        public readonly int HealAmount;
        public readonly bool GrantsExtraPlay; // 本回合出牌数+1 (免费动作，极高优先!)
        public readonly bool MustDump;        // 留手掉血/惩罚

        public CardTacticalSpec(
            int cardId,
            CardSemanticRole role,
            int range = 0,
            int baseDamage = 0,
            int selfHpCost = 0,
            int atkGain = 0,
            int healAmount = 0,
            bool grantsExtraPlay = false,
            bool mustDump = false)
        {
            CardId = cardId;
            Role = role;
            Range = range;
            BaseDamage = baseDamage;
            SelfHpCost = selfHpCost;
            AtkGain = atkGain;
            HealAmount = healAmount;
            GrantsExtraPlay = grantsExtraPlay;
            MustDump = mustDump;
        }
    }

    /// <summary>
    /// Per-hero tactical recommendation weights &amp; skill rules for all 38 Astral Party heroes.
    /// Every hero uses its own distinct coefficients rather than a generic one-size-fits-all formula.
    /// </summary>
    public sealed class HeroTacticalProfile
    {
        public int HeroId;
        public string Name = "";
        public string ArchetypeTag = "全能均衡";
        public string SkillName = "主动技能";
        public SkillTargetPolicy TargetPolicy = SkillTargetPolicy.Generic;

        // Per-hero coefficients (1.0 = neutral baseline; >1.0 amplifies, <1.0 dampens)
        public double EffectDamageWeight = 1.0;
        public double SelfAtkBuffWeight = 1.0;
        public double SkillPriorityWeight = 1.0;
        public double HealSafetyWeight = 1.0;
        public double EconomyShopWeight = 1.0;
        public double MoveControlWeight = 1.0;
        public double CombatAggression = 1.0;
        public double DefenseReserveWeight = 1.0;
        public double BossFocusBias = 1.0;
        public double HpSweetSpotRatio = 0.70; // Below this HP ratio, prioritize heal/safety
    }

    public static class HeroTacticalCatalog
    {
        private static readonly Dictionary<int, HeroTacticalProfile> Heroes = new Dictionary<int, HeroTacticalProfile>(48);
        private static readonly Dictionary<int, CardTacticalSpec> Cards = new Dictionary<int, CardTacticalSpec>(96);

        private static readonly HeroTacticalProfile DefaultProfile = new HeroTacticalProfile
        {
            HeroId = 0,
            Name = "通用角色",
            ArchetypeTag = "全能均衡",
            SkillName = "主动技能",
            TargetPolicy = SkillTargetPolicy.Generic,
        };

        static HeroTacticalCatalog()
        {
            InitHeroes();
            InitCards();
        }

        public static HeroTacticalProfile GetHero(int heroId)
        {
            return Heroes.TryGetValue(heroId, out var p) ? p : DefaultProfile;
        }

        public static CardTacticalSpec GetCardSpec(int cardId, int fallbackCardType, int fallbackRole)
        {
            if (Cards.TryGetValue(cardId, out var spec)) return spec;
            if (fallbackCardType == 1 || fallbackRole == 1) return new CardTacticalSpec(cardId, CardSemanticRole.AttackBattle);
            if (fallbackCardType == 2 || fallbackRole == 2) return new CardTacticalSpec(cardId, CardSemanticRole.DefendBattle);
            if (fallbackCardType == 4) return new CardTacticalSpec(cardId, CardSemanticRole.CounterReaction);
            if (fallbackCardType == 9 || fallbackRole == 7) return new CardTacticalSpec(cardId, CardSemanticRole.BuildingCard, grantsExtraPlay: true);
            if (fallbackRole == 3) return new CardTacticalSpec(cardId, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 3);
            if (fallbackRole == 4) return new CardTacticalSpec(cardId, CardSemanticRole.HealSustain, healAmount: 2);
            if (fallbackRole == 5) return new CardTacticalSpec(cardId, CardSemanticRole.RemoteDiceMove);
            if (fallbackRole == 6) return new CardTacticalSpec(cardId, CardSemanticRole.CardDrawEconomy);
            return new CardTacticalSpec(cardId, CardSemanticRole.Other);
        }

        private static void AddHero(
            int id, string name, string tag, string skill, SkillTargetPolicy policy,
            double effDmg, double atkBuff, double skillPri, double healW, double econW,
            double moveW, double aggro, double defW, double bossBias, double hpSweet = 0.70)
        {
            Heroes[id] = new HeroTacticalProfile
            {
                HeroId = id,
                Name = name,
                ArchetypeTag = tag,
                SkillName = skill,
                TargetPolicy = policy,
                EffectDamageWeight = effDmg,
                SelfAtkBuffWeight = atkBuff,
                SkillPriorityWeight = skillPri,
                HealSafetyWeight = healW,
                EconomyShopWeight = econW,
                MoveControlWeight = moveW,
                CombatAggression = aggro,
                DefenseReserveWeight = defW,
                BossFocusBias = bossBias,
                HpSweetSpotRatio = hpSweet,
            };
        }

        private static void InitHeroes()
        {
            // All 38 official Astral Party heroes with bespoke tactical coefficients
            AddHero(101, "帕露南", "商店经济", "网络购物", SkillTargetPolicy.SelfRichShop,       0.95, 0.90, 1.35, 1.00, 1.65, 1.05, 0.95, 1.15, 0.95, 0.70);
            AddHero(102, "芬妮",   "事件理财", "麻烦制造者", SkillTargetPolicy.SelfEventTrigger,  1.00, 0.90, 1.30, 1.05, 1.45, 1.35, 0.90, 1.10, 0.95, 0.70);
            AddHero(103, "阿兰娜", "无伤突击", "铁处女", SkillTargetPolicy.SelfSafetyShield,      0.95, 1.15, 1.25, 1.35, 0.95, 1.05, 1.25, 1.25, 1.10, 0.85);
            AddHero(104, "小町",   "连击效果", "忍术连击", SkillTargetPolicy.SelfCardCombo,       1.55, 0.95, 1.40, 1.00, 1.15, 1.10, 0.95, 0.95, 1.10, 0.70);
            AddHero(105, "派德曼", "波动狂战", "真的生气了", SkillTargetPolicy.SelfCardCombo,     0.95, 1.25, 1.30, 1.05, 0.95, 1.15, 1.30, 1.05, 1.15, 0.65);
            AddHero(106, "帕帕拉", "控血狂战", "嘬你一口", SkillTargetPolicy.SelfLowHpThreshold,  0.95, 1.65, 1.35, 0.50, 0.95, 1.00, 1.50, 1.15, 1.20, 0.45);
            AddHero(107, "恋",     "护盾辅助", "熊孩子特权", SkillTargetPolicy.LowestHpAlly,      0.90, 0.65, 1.45, 1.35, 1.10, 1.10, 0.75, 1.20, 0.85, 0.75);
            AddHero(108, "米米",   "换牌经济", "商品补货", SkillTargetPolicy.SelfBurstHighHand,   1.25, 0.85, 1.35, 1.05, 1.45, 1.05, 0.85, 1.00, 0.90, 0.70);
            AddHero(109, "Z3000",  "钩锁斩杀", "过来吧你", SkillTargetPolicy.LowestHpKillable,    1.20, 1.15, 1.40, 1.00, 0.95, 1.05, 1.30, 1.15, 0.80, 0.68);
            AddHero(110, "潘大猛", "肉盾续航", "大吃特吃", SkillTargetPolicy.SelfCardCombo,       0.90, 1.25, 1.20, 1.10, 0.95, 0.95, 1.20, 1.20, 1.15, 0.55);
            AddHero(111, "墨影",   "影子机动", "暗影融合", SkillTargetPolicy.SelfCardCombo,       1.05, 1.25, 1.25, 1.00, 0.95, 1.40, 1.30, 1.00, 1.15, 0.68);
            AddHero(112, "璐璐",   "治愈辅助", "治愈粘液", SkillTargetPolicy.LowestHpAlly,        0.85, 0.70, 1.45, 1.45, 1.05, 1.05, 0.80, 1.20, 0.85, 0.75);
            AddHero(113, "姬梦枫", "蓄力爆发", "运功", SkillTargetPolicy.SelfLowHpThreshold,      0.95, 1.35, 1.30, 1.10, 0.95, 1.05, 1.35, 1.25, 1.25, 0.65);
            AddHero(114, "蓝海晴", "印记控点", "虚弱印记", SkillTargetPolicy.HighHpBossDebuff,    1.15, 0.95, 1.35, 1.00, 1.35, 1.50, 1.05, 1.05, 1.35, 0.70);
            AddHero(115, "美咲",   "剑气闪避", "樱花裂空斩", SkillTargetPolicy.LowestHpKillable,  1.15, 1.15, 1.30, 1.05, 0.95, 1.10, 1.25, 1.25, 1.05, 0.70);
            AddHero(116, "娜蒂斯", "手牌威压", "女王特权", SkillTargetPolicy.SelfBurstHighHand,   1.15, 1.25, 1.40, 1.00, 1.25, 1.05, 1.30, 1.00, 1.15, 0.68);
            AddHero(117, "茉莉",   "疾速充能", "能量过载", SkillTargetPolicy.SelfMoveSpeedBurst,  0.95, 1.10, 1.25, 1.15, 1.00, 1.65, 1.10, 1.25, 1.00, 0.72);
            AddHero(118, "阿尔",   "星光供牌", "强者怜悯", SkillTargetPolicy.HighestAtkAlly,      0.95, 0.80, 1.35, 1.05, 1.35, 1.05, 0.85, 1.15, 0.95, 0.72);
            AddHero(119, "星魅琉华", "碾压跑图", "无可阻挡", SkillTargetPolicy.SelfMoveSpeedBurst, 1.05, 1.35, 1.45, 1.05, 1.00, 1.60, 1.15, 1.05, 1.05, 0.70);
            AddHero(120, "南希露", "远程狙击", "远程侵入", SkillTargetPolicy.RemoteNoCounterRangeGt2, 1.10, 1.55, 1.50, 1.10, 1.05, 1.25, 1.40, 1.10, 1.20, 0.62);
            AddHero(121, "凛",     "标记法伤", "活体书页", SkillTargetPolicy.SelfCardCombo,       1.60, 0.85, 1.45, 1.05, 1.15, 1.05, 0.90, 1.05, 1.25, 0.72);
            AddHero(122, "梅加斯", "炮台爆发", "轨道轰炸", SkillTargetPolicy.SelfBurstHighHand,   1.65, 0.75, 1.55, 1.05, 1.30, 1.05, 0.85, 1.10, 1.30, 0.72);
            AddHero(123, "姬梦朝", "溢疗赋能", "白泽赐福", SkillTargetPolicy.HighestAtkAlly,      1.05, 0.95, 1.35, 1.40, 1.05, 1.10, 0.95, 1.10, 1.00, 0.78);
            AddHero(124, "照",     "狐火协同", "降神", SkillTargetPolicy.HighestAtkAlly,          1.00, 1.25, 1.40, 1.00, 1.05, 1.05, 1.30, 1.05, 1.15, 0.68);
            AddHero(125, "摩西",   "反击破绽", "弱点反击", SkillTargetPolicy.HighHpBossDebuff,    0.95, 1.15, 1.40, 1.05, 0.95, 1.05, 1.20, 1.40, 1.35, 0.65);
            AddHero(126, "真梦梓", "群抽发牌", "连锁反应", SkillTargetPolicy.SelfCardCombo,       1.25, 0.95, 1.45, 1.00, 1.25, 1.15, 1.00, 1.05, 1.00, 0.70);
            AddHero(127, "邦妮",   "线索易伤", "隐匿行动", SkillTargetPolicy.HighHpBossDebuff,    1.10, 1.10, 1.40, 1.00, 1.10, 1.20, 1.20, 1.05, 1.35, 0.68);
            AddHero(128, "玲玲",   "冲锋聚怪", "阻拦冲撞", SkillTargetPolicy.SelfMoveSpeedBurst,  1.00, 1.20, 1.40, 1.10, 1.00, 1.55, 1.30, 1.25, 1.15, 0.68);
            AddHero(129, "赛克斯", "触须阵地", "魔域转化", SkillTargetPolicy.SelfCardCombo,       1.40, 0.85, 1.50, 1.05, 1.10, 1.15, 0.95, 1.10, 1.25, 0.72);
            AddHero(130, "苍鲤",   "反击续航", "把酒言欢", SkillTargetPolicy.SelfSafetyShield,    0.95, 1.10, 1.35, 1.15, 1.00, 1.10, 1.15, 1.40, 1.10, 0.70);
            AddHero(301, "超绝最可爱天使酱", "粉丝理财", "网络天使", SkillTargetPolicy.SelfCardCombo, 1.00, 0.85, 1.35, 1.20, 1.50, 1.10, 0.95, 1.15, 0.95, 0.72);
            AddHero(302, "主播女孩", "承伤反制", "感情过量摄入", SkillTargetPolicy.SelfLowHpThreshold, 0.90, 1.05, 1.30, 0.85, 1.00, 1.00, 1.05, 1.45, 1.05, 0.55);
            AddHero(303, "吉尔·斯汀雷", "调酒全能", "调制饮料", SkillTargetPolicy.HighestAtkAlly,  1.15, 1.00, 1.40, 1.15, 1.25, 1.15, 1.00, 1.10, 1.00, 0.70);
            AddHero(304, "多萝西·海兹", "机动奶辅", "真正的我", SkillTargetPolicy.LowestHpAlly,    0.95, 0.80, 1.45, 1.40, 1.10, 1.45, 0.85, 1.10, 0.90, 0.75);
            AddHero(305, "远野汉娜", "浮空理财", "飘浮魔法", SkillTargetPolicy.SelfMoveSpeedBurst, 1.05, 0.90, 1.35, 1.05, 1.50, 1.55, 0.95, 1.15, 0.95, 0.72);
            AddHero(306, "橘雪莉", "投掷强攻", "怪力投掷", SkillTargetPolicy.SelfCardCombo,       1.20, 1.30, 1.45, 1.00, 0.95, 1.15, 1.45, 1.05, 1.20, 0.65);
            AddHero(307, "二阶堂希罗", "多段处决", "正义审判", SkillTargetPolicy.LowestHpKillable, 1.40, 1.20, 1.55, 1.15, 1.05, 1.10, 1.30, 1.05, 1.25, 0.72);
            AddHero(308, "樱羽艾玛", "复制发牌", "可能性", SkillTargetPolicy.HighestAtkAlly,       1.35, 0.90, 1.55, 1.10, 1.35, 1.15, 0.95, 1.05, 1.05, 0.72);
        }

        private static void InitCards()
        {
            // Direct damage effect cards (exact official range & damage!)
            Cards[20001] = new CardTacticalSpec(20001, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 3);  // 激光
            Cards[20009] = new CardTacticalSpec(20009, CardSemanticRole.DirectDamageMonster, range: 5, baseDamage: 5, selfHpCost: 3); // 自爆
            Cards[20012] = new CardTacticalSpec(20012, CardSemanticRole.DirectDamageMonster, range: 10, baseDamage: 2); // 皮筋弹弓
            Cards[20013] = new CardTacticalSpec(20013, CardSemanticRole.DirectDamageMonster, range: 3, baseDamage: 5);  // 板砖
            Cards[20019] = new CardTacticalSpec(20019, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 4);  // 过期便当
            Cards[20025] = new CardTacticalSpec(20025, CardSemanticRole.DirectDamageMonster, range: 9, baseDamage: 1);  // 雪球攻击
            Cards[20030] = new CardTacticalSpec(20030, CardSemanticRole.DirectDamageMonster, range: 5, baseDamage: 2);  // 活体书页(PVP)
            Cards[20031] = new CardTacticalSpec(20031, CardSemanticRole.DirectDamageMonster, range: 5, baseDamage: 2, grantsExtraPlay: true); // 活体书页(PVE)
            Cards[21001] = new CardTacticalSpec(21001, CardSemanticRole.DirectDamageMonster, range: 5, baseDamage: 6);  // 轨道炮
            Cards[21007] = new CardTacticalSpec(21007, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 4);  // 定向爆破
            Cards[21009] = new CardTacticalSpec(21009, CardSemanticRole.DirectDamageMonster, range: 10, baseDamage: 3); // 高升炮(禁反击!)
            Cards[21012] = new CardTacticalSpec(21012, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 3);  // 对怪激光
            Cards[21013] = new CardTacticalSpec(21013, CardSemanticRole.DirectDamageMonster, range: 3, baseDamage: 5);  // 对怪板砖
            Cards[21019] = new CardTacticalSpec(21019, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 3, selfHpCost: 1); // 释放赤魂
            Cards[21034] = new CardTacticalSpec(21034, CardSemanticRole.DirectDamageMonster, range: 6, baseDamage: 4);  // 突击挑战

            // Self-HP-sacrifice / Risky ATK buffs (NEVER confuse with direct damage spells!)
            Cards[21004] = new CardTacticalSpec(21004, CardSemanticRole.SelfAtkBuffHpCost, selfHpCost: 4, atkGain: 5); // 王之力: -4HP, +5ATK 3回合
            Cards[20020] = new CardTacticalSpec(20020, CardSemanticRole.SelfAtkBuffHpCost, selfHpCost: 5, atkGain: 5); // 丧心病狂
            Cards[20008] = new CardTacticalSpec(20008, CardSemanticRole.SelfAtkBuffHpCost, range: 10, selfHpCost: 1, atkGain: 3); // 狂暴

            // Self DEF buff
            Cards[21005] = new CardTacticalSpec(21005, CardSemanticRole.SelfDefBuff); // 岿然不动 +6DEF

            // Ally buffs
            Cards[21032] = new CardTacticalSpec(21032, CardSemanticRole.AllyBuff, atkGain: 2); // 鼓舞
            Cards[21015] = new CardTacticalSpec(21015, CardSemanticRole.AllyBuff, atkGain: 3); // 能量补充棒
            Cards[21024] = new CardTacticalSpec(21024, CardSemanticRole.AllyBuff, grantsExtraPlay: true); // 人机交融

            // Heal / Sustain
            Cards[20002] = new CardTacticalSpec(20002, CardSemanticRole.HealSustain, healAmount: 2); // 巧克力蛋糕
            Cards[20006] = new CardTacticalSpec(20006, CardSemanticRole.HealSustain, selfHpCost: 2, healAmount: 6); // 以毒攻毒
            Cards[20014] = new CardTacticalSpec(20014, CardSemanticRole.HealSustain, healAmount: 4); // 汉堡
            Cards[20027] = new CardTacticalSpec(20027, CardSemanticRole.HealSustain, healAmount: 2, grantsExtraPlay: true); // 符卡-福
            Cards[21006] = new CardTacticalSpec(21006, CardSemanticRole.HealSustain, healAmount: 3); // 奢华大餐
            Cards[21014] = new CardTacticalSpec(21014, CardSemanticRole.HealSustain, healAmount: 2, grantsExtraPlay: true); // 支援口香糖
            Cards[21033] = new CardTacticalSpec(21033, CardSemanticRole.HealSustain, range: 10, healAmount: 4); // 甜甜圈

            // Remote dice / Movement control
            Cards[20005] = new CardTacticalSpec(20005, CardSemanticRole.RemoteDiceMove); // 遥控骰子
            Cards[20032] = new CardTacticalSpec(20032, CardSemanticRole.RemoteDiceMove, grantsExtraPlay: true); // 命运的指引
            Cards[20011] = new CardTacticalSpec(20011, CardSemanticRole.RemoteDiceMove); // 方向抉择
            Cards[20026] = new CardTacticalSpec(20026, CardSemanticRole.RemoteDiceMove); // 定向加速
            Cards[21003] = new CardTacticalSpec(21003, CardSemanticRole.RemoteDiceMove); // 加急加快
            Cards[21008] = new CardTacticalSpec(21008, CardSemanticRole.RemoteDiceMove); // 支援
            Cards[21020] = new CardTacticalSpec(21020, CardSemanticRole.RemoteDiceMove, healAmount: 3); // 彩羽

            // Draw / Economy
            Cards[21002] = new CardTacticalSpec(21002, CardSemanticRole.CardDrawEconomy); // 你有我有
            Cards[21016] = new CardTacticalSpec(21016, CardSemanticRole.CardDrawEconomy); // 大聪明软糖
            Cards[20022] = new CardTacticalSpec(20022, CardSemanticRole.CardDrawEconomy); // 抢夺
            Cards[20023] = new CardTacticalSpec(20023, CardSemanticRole.CardDrawEconomy); // 拾荒
            Cards[21023] = new CardTacticalSpec(21023, CardSemanticRole.CardDrawEconomy, grantsExtraPlay: true); // 吉星高照

            // Traps & Obstacles (e.g. 路障)
            Cards[20010] = new CardTacticalSpec(20010, CardSemanticRole.TrapObstacle, range: 10); // 路障
            Cards[20033] = new CardTacticalSpec(20033, CardSemanticRole.TrapObstacle, range: 10, grantsExtraPlay: true); // 强化拒止
            Cards[20004] = new CardTacticalSpec(20004, CardSemanticRole.TrapObstacle, range: 3);  // 钓鱼执法
            Cards[20018] = new CardTacticalSpec(20018, CardSemanticRole.TrapObstacle, range: 3);  // 爆破专家

            // Hot-potato / end-of-turn self-damage cards (MUST dump!)
            Cards[20028] = new CardTacticalSpec(20028, CardSemanticRole.CurseHotPotato, range: 10, baseDamage: 1, mustDump: true); // 符卡-祸
            Cards[20029] = new CardTacticalSpec(20029, CardSemanticRole.CurseHotPotato, range: 10, baseDamage: 1, mustDump: true); // 符卡-祸
            Cards[21010] = new CardTacticalSpec(21010, CardSemanticRole.CurseHotPotato, mustDump: true); // 是他干的
            Cards[21025] = new CardTacticalSpec(21025, CardSemanticRole.CurseHotPotato, mustDump: true); // 罪证嫌疑

            // Passive reaction counters (cannot be actively played on main turn)
            Cards[20003] = new CardTacticalSpec(20003, CardSemanticRole.CounterReaction);
            Cards[20015] = new CardTacticalSpec(20015, CardSemanticRole.CounterReaction);
            Cards[20017] = new CardTacticalSpec(20017, CardSemanticRole.CounterReaction);
            Cards[21022] = new CardTacticalSpec(21022, CardSemanticRole.CounterReaction); // 灰烬之羽不可使用

            // Plant buildings (all grant +1 play!)
            for (int id = 21026; id <= 21031; id++)
            {
                Cards[id] = new CardTacticalSpec(id, CardSemanticRole.BuildingCard, grantsExtraPlay: true);
            }
        }
    }
}
