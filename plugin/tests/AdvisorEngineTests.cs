using System;
using System.Collections.Generic;
using System.IO;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Tests
{
    /// <summary>
    /// Standalone pure-C# test runner for Phase 1 tactical engine, BoardTurnAdvisor copilot,
    /// exact combat probability math, empirical Hero x Chip priors, shop economy scoring,
    /// move Expectimax, JSON codec, and UXGuard.
    /// </summary>
    internal static class AdvisorEngineTests
    {
        private static int _passed;
        private static int _failed;

        public static int Main()
        {
            Run("EmpiricalPriorsLoaded", TestEmpiricalPriorsLoaded);
            Run("ChipSelectPrefersHeroCoreOverGeneric", TestChipSelectPrefersHeroCore);
            Run("ChipSelectSuggestsRerollWhenOffersWeak", TestChipSelectSuggestsReroll);
            Run("ShopPrefersFreeAndAffordableCardsAndMasksUnpaid", TestShopScoring);
            Run("CombatDefendVsDodgeExactMathAndUxGuard", TestCombatDefendVsDodge);
            Run("CombatChallengeLethalVsCounterRisk", TestCombatChallenge);
            Run("CombatBattleCardsSavesCardsWhenAlreadyLethal", TestCombatBattleCards);
            Run("MoveRouteBfsAndTileExpectimax", TestMoveRouteScoring);
            Run("BoardTurnCopilotActiveTurnAndDiceRadar", TestBoardTurnActiveTurn);
            Run("BoardTurnCopilotWaitingTurnThreatRadar", TestBoardTurnWaitingTurn);
            Run("HeroSpecificCardSemanticsPowerOfKingVsBarricade", TestHeroSpecificCardSemantics);
            Run("TargetSelectHeroPoliciesNancyLianHaiqing", TestTargetSelectHeroPolicies);
            Run("PerHeroCoefficientsDifferentiateSameState", TestPerHeroDifferentiation);
            Run("PostDiceForkRouteScoringAnd2StepLookahead", TestPostDiceForkRoute);
            Run("OutOfRangeAndExhaustedCardPlayGating", TestOutOfRangeAndQuotaGating);
            Run("MatchWinRateEstimatorPveAndPvpSignals", TestMatchWinRateEstimator);
            Run("JsonCodecSerializeAndSidecarReplyParse", TestJsonCodecAndSidecarReply);
            Run("UxGuardOverridesBadNeuralCombatChoice", TestUxGuardFusion);
            Run("DecisionRecorderPrivacyAndDedupe", TestDecisionRecorder);

            Console.WriteLine($"[AdvisorEngineTests] Passed={_passed}, Failed={_failed}");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action fn)
        {
            try
            {
                fn();
                _passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static void TestEmpiricalPriorsLoaded()
        {
            Assert(ChipPriorCatalog.TryGetHero(122, out var megath), "Megath (122) should exist in generated priors");
            Assert(megath.Name.Contains("梅加斯"), "Expected hero name 梅加斯, got " + megath.Name);
            Assert(ChipPriorCatalog.TryGetChip(50066, out var sat), "Chip 50066 should exist");
            Assert(ChipPriorCatalog.TryGetHeroChipAffinity(122, 50066, out var aff), "Megath x 50066 affinity should exist");
            Assert(aff.PickRate > 0.20f, "Expected high Megath x 50066 pickrate, got " + aff.PickRate);
        }

        private static void TestChipSelectPrefersHeroCore()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.ChipSelect,
                Round = 3,
                Signature = "CHIP_TEST_1",
                Self = new HeroSnapshot { HeroId = 122, Hp = 10, MaxHp = 10, RerollLeft = 1, OwnedChipIds = new[] { 50028 } },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "chip", ItemId = 50004, Label = "速度轮滑-初级", Quality = 1 },
                    new LegalAction { Index = 1, ActionType = "chip", ItemId = 50066, Label = "探天卫星", Quality = 3 },
                    new LegalAction { Index = 2, ActionType = "chip", ItemId = 50018, Label = "摩托头盔-一般", Quality = 1 },
                    new LegalAction { Index = 3, ActionType = "reroll", ItemId = 0, Label = "刷新筹码", Enabled = true },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ItemId == 50066, "Expected 50066 top1 for Megath, got " + res.Top1?.ItemId);
            Assert(res.Top1.Probability > 0.50, "Expected strong confidence for 50066, got " + res.Top1.Probability);
        }

        private static void TestChipSelectSuggestsReroll()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.ChipSelect,
                Round = 6,
                Signature = "CHIP_TEST_REROLL",
                Self = new HeroSnapshot { HeroId = 122, Hp = 10, MaxHp = 10, RerollLeft = 2, OwnedChipIds = new[] { 50004, 50018, 50007 } },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "chip", ItemId = 50004, Quality = 1 },
                    new LegalAction { Index = 1, ActionType = "chip", ItemId = 50018, Quality = 1 },
                    new LegalAction { Index = 2, ActionType = "chip", ItemId = 50007, Quality = 1 },
                    new LegalAction { Index = 3, ActionType = "reroll", Enabled = true },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ActionType == "reroll", "Expected reroll when all 3 are weak duplicates, got " + res.Top1?.ActionType);
        }

        private static void TestShopScoring()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.ShopBuy,
                Round = 4,
                Signature = "SHOP_TEST_1",
                Self = new HeroSnapshot { HeroId = 122, Hp = 5, MaxHp = 10, Gold = 6, HandCount = 4, HandLimit = 8 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "buy_card", ItemId = 10001, Label = "昂贵卡", Cost = 12, AuxInt1 = 1, Enabled = true },
                    new LegalAction { Index = 1, ActionType = "buy_card", ItemId = 10002, Label = "防御(中)", Cost = 0, AuxInt1 = 2, Enabled = true },
                    new LegalAction { Index = 2, ActionType = "skip_shop", Label = "留钱离开", Enabled = true },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ActionIndex == 1, "Expected free defense card top1, got " + res.Top1?.ActionIndex);
            var expensive = res.Ranked.Find(x => x.ActionIndex == 0);
            Assert(expensive != null && expensive.GuardLocked && expensive.Score <= -4.0, "Unaffordable card should be guard-masked");
        }

        private static void TestCombatDefendVsDodge()
        {
            var lethalFrame = new DecisionFrame
            {
                Kind = DecisionKind.FightDefendDodge,
                Signature = "COMBAT_DDG",
                Self = new HeroSnapshot { Hp = 4, MaxHp = 10 },
                Fight = new FightSnapshot
                {
                    IsPlayerAttacker = false,
                    DodgeAvailable = true,
                    OpponentAtkMin = 14,
                    OpponentAtkMax = 14,
                    RevealedAttackerDie = 2,
                    SelfDefMin = 1,
                    SelfDefMax = 1,
                },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "defend", Label = "防御", Enabled = true },
                    new LegalAction { Index = 1, ActionType = "dodge", Label = "闪避", Enabled = true },
                },
            };

            var resA = TacticalEngine.Evaluate(lethalFrame);
            Assert(resA.Top1 != null && resA.Top1.ActionType == "dodge", "Must recommend dodge when defend is 100% lethal");
            Assert(resA.Top1.GuardLocked, "Dodge should be GuardLocked when defend is 100% lethal");

            lethalFrame.Fight.RevealedAttackerDie = 6;
            lethalFrame.Self.Hp = 20;
            lethalFrame.Fight.OpponentAtkMin = 4;
            lethalFrame.Fight.OpponentAtkMax = 4;
            var resB = TacticalEngine.Evaluate(lethalFrame);
            Assert(resB.Top1 != null && resB.Top1.ActionType == "defend", "Must recommend defend when attacker die is 6");
        }

        private static void TestCombatChallenge()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.FightChallenge,
                Signature = "CHAL_KILL",
                Self = new HeroSnapshot { Hp = 10, MaxHp = 10 },
                Fight = new FightSnapshot
                {
                    IsPlayerAttacker = true,
                    OpponentCanCounter = true,
                    OpponentHp = 2,
                    OpponentDefMin = 0,
                    OpponentDefMax = 0,
                    OpponentAtkMin = 10,
                    OpponentAtkMax = 10,
                    SelfAtkMin = 12,
                    SelfAtkMax = 12,
                    SelfDefMin = 1,
                    SelfDefMax = 1,
                },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "challenge", Label = "发起挑战", Enabled = true },
                    new LegalAction { Index = 1, ActionType = "skip_challenge", Label = "跳过战斗", Enabled = true },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ActionType == "challenge", "Guaranteed kill must recommend challenge");
            Assert(res.Top1.GuardLocked, "Guaranteed kill should be GuardLocked");
        }

        private static void TestCombatBattleCards()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.FightCard,
                Signature = "FCARD_LETHAL",
                Self = new HeroSnapshot { Hp = 10, MaxHp = 10 },
                Fight = new FightSnapshot
                {
                    IsPlayerAttacker = true,
                    OpponentHp = 2,
                    OpponentDefMin = 0,
                    OpponentDefMax = 0,
                    SelfAtkMin = 12,
                    SelfAtkMax = 12,
                    ResidueCost = 3,
                },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "play_card", ItemId = 10001, Label = "攻击(中)", Cost = 1, AuxInt1 = 1, AuxInt2 = 3, Enabled = true },
                    new LegalAction { Index = 1, ActionType = "finish_cards", Label = "省牌完成", Enabled = true },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ActionType == "finish_cards", "When already 100% lethal, should save battle cards");
            Assert(res.Top1.GuardLocked, "Save battle cards should be GuardLocked on guaranteed lethal");
        }

        private static void TestMoveRouteScoring()
        {
            var adj = new Dictionary<int, List<int>>
            {
                [1] = new List<int> { 2, 3 },
                [2] = new List<int> { 1, 4 },
                [3] = new List<int> { 1, 5 },
                [4] = new List<int> { 2 },
                [5] = new List<int> { 3 },
            };
            var byStep = MoveRouteScorer.EnumerateReachableByStep(adj, 1, new[] { 2, 3 }, 2);
            Assert(byStep[1].Count == 2 && byStep[2].Contains(4) && byStep[2].Contains(5), "BFS should find both fork destinations at step 2");

            var frame = new DecisionFrame
            {
                Kind = DecisionKind.MoveDice,
                Round = 3,
                Signature = "MOVE_1",
                Self = new HeroSnapshot { Hp = 4, MaxHp = 10, Atk = 2, Def = 1, Gold = 10 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "dice", ItemId = 1, Label = "陷阱格", AuxInt3 = MoveRouteScorer.FlagHasHazard },
                    new LegalAction { Index = 1, ActionType = "dice", ItemId = 2, Label = "筹码格", AuxInt3 = 0 },
                    new LegalAction { Index = 2, ActionType = "dice", ItemId = 3, Label = "普通格", AuxInt3 = MoveRouteScorer.FlagHasMonster, AuxFloat1 = 18f, AuxFloat2 = 9f },
                },
            };

            var res = TacticalEngine.Evaluate(frame);
            Assert(res.Top1 != null && res.Top1.ItemId == 2, "Expected Relic tile (dice 2) as Top1, got " + res.Top1?.ItemId);
        }

        private static void TestBoardTurnActiveTurn()
        {
            var snap = new BoardTurnSnapshot
            {
                Round = 1,
                IsMyTurn = true,
                CanMoveNow = true,
                CanUseSkillNow = true,
                Signature = "BOARD_ACTIVE_1",
                Self = new HeroSnapshot { HeroId = 122, HeroName = "梅加斯", Hp = 9, MaxHp = 9, Atk = 3, Def = 3, Gold = 6, SkillCd = 0, HandCount = 5, HandLimit = 8 },
                HandCards = new List<BoardHandCardInfo>
                {
                    new BoardHandCardInfo { SlotIndex = 0, CardId = 10030, Name = "轨道炮", CardType = 3, Role = 3, BaseValue = 0.86f, IsPlayableNow = true },
                    new BoardHandCardInfo { SlotIndex = 1, CardId = 10001, Name = "攻击(中)", CardType = 1, Role = 1, BaseValue = 0.68f, IsPlayableNow = false },
                    new BoardHandCardInfo { SlotIndex = 2, CardId = 10002, Name = "防御(中)", CardType = 2, Role = 2, BaseValue = 0.65f, IsPlayableNow = false },
                },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "魔法茶壶", Hp = 12, MaxHp = 12, Atk = 2, Def = 0, DistanceSteps = 4, CanCounter = true },
                    new BoardMonsterInfo { Name = "看守", Hp = 23, MaxHp = 23, Atk = 5, Def = 1, DistanceSteps = 6, CanCounter = true },
                },
                DicePreviews = new List<BoardDicePreview>
                {
                    new BoardDicePreview { DiceFace = 1, EffectiveSteps = 1, TileLabel = "普通格" },
                    new BoardDicePreview { DiceFace = 2, EffectiveSteps = 2, TileLabel = "礼物格" },
                    new BoardDicePreview { DiceFace = 3, EffectiveSteps = 3, TileLabel = "筹码格" },
                    new BoardDicePreview { DiceFace = 4, EffectiveSteps = 4, TileLabel = "陷阱格", Flags = MoveRouteScorer.FlagHasHazard },
                    new BoardDicePreview { DiceFace = 5, EffectiveSteps = 5, TileLabel = "商店格" },
                    new BoardDicePreview { DiceFace = 6, EffectiveSteps = 6, TileLabel = "普通格" },
                },
            };

            var plan = BoardTurnAdvisor.Evaluate(snap);
            Assert(plan.PhaseLabel == "我的回合", "Expected active phase label, got " + plan.PhaseLabel);
            Assert(plan.Steps.Count >= 2, "Expected multi-step active turn plan");
            Assert(plan.DiceRadar.Count == 6 && plan.DiceRadar[2].IsBest, "Expected dice face 3 (筹码格) marked best in 1..6 radar");
            Assert(plan.DiceRadar[3].IsDanger, "Expected dice face 4 (hazard) marked danger");
            Assert(plan.MonsterRadar.Count == 2 && plan.MonsterRadar[0].Name == "魔法茶壶", "Monsters should sort by distance");
        }

        private static void TestBoardTurnWaitingTurn()
        {
            var snap = new BoardTurnSnapshot
            {
                Round = 4,
                IsMyTurn = false,
                CanMoveNow = false,
                CanUseSkillNow = false,
                ActiveActorName = "樱羽艾玛",
                Signature = "BOARD_WAIT_1",
                Self = new HeroSnapshot { HeroId = 113, HeroName = "姬梦枫", Hp = 4, MaxHp = 10, Atk = 3, Def = 1, Gold = 10, SkillCd = 2, HandCount = 4, HandLimit = 8 },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "看守", Hp = 20, MaxHp = 23, Atk = 8, Def = 1, DistanceSteps = 2, CanCounter = true },
                },
            };

            var plan = BoardTurnAdvisor.Evaluate(snap);
            Assert(plan.PhaseLabel.Contains("樱羽艾玛"), "Waiting turn should show active hero name");
            Assert(plan.Steps.Count >= 1 && plan.Steps[0].IsAlert, "Nearby lethal monster should trigger high-threat alert");
            Assert(plan.MonsterRadar[0].IsDanger, "Nearby high-ATK monster against 4 HP should be flagged danger");
        }

        private static void TestHeroSpecificCardSemantics()
        {
            // Verify 王之力 (21004) is SelfAtkBuffHpCost (NOT direct damage) and 路障 (20010) is TrapObstacle
            var kingSpec = HeroTacticalCatalog.GetCardSpec(21004, 3, 5);
            Assert(kingSpec.Role == CardSemanticRole.SelfAtkBuffHpCost && kingSpec.SelfHpCost == 4 && kingSpec.AtkGain == 5,
                "王之力 (21004) must be classified as SelfAtkBuffHpCost (-4 HP, +5 ATK)");

            var barSpec = HeroTacticalCatalog.GetCardSpec(20010, 3, 5);
            Assert(barSpec.Role == CardSemanticRole.TrapObstacle, "路障 (20010) must be classified as TrapObstacle");

            // Exact reproduction of user screenshot: 南希露 (120) with 9/9 HP, 王之力 + 路障, skill ready, 魔法茶壶 at 4 tiles
            var snap = new BoardTurnSnapshot
            {
                Round = 1,
                IsMyTurn = true,
                CanMoveNow = true,
                CanUseSkillNow = true,
                Signature = "NANCY_KING_TEST",
                Self = new HeroSnapshot { HeroId = 120, HeroName = "南希露", Hp = 9, MaxHp = 9, Atk = 3, Def = 3, Gold = 6, SkillCd = 0, HandCount = 5, HandLimit = 8 },
                HandCards = new List<BoardHandCardInfo>
                {
                    new BoardHandCardInfo { SlotIndex = 0, CardGuid = 9001, CardId = 21004, Name = "王之力", CardType = 3, Role = 5, IsPlayableNow = true },
                    new BoardHandCardInfo { SlotIndex = 1, CardGuid = 9002, CardId = 20010, Name = "路障", CardType = 3, Role = 5, IsPlayableNow = true },
                },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "魔法茶壶", Hp = 12, MaxHp = 12, Atk = 4, Def = 1, DistanceSteps = 4, CanCounter = true },
                },
            };

            var plan = BoardTurnAdvisor.Evaluate(snap);
            Assert(plan.HeroTag.Contains("南希露"), "Plan should carry 南希露 HeroTag, got " + plan.HeroTag);
            Assert(plan.PlayableCardAdvices.Count == 2, "Should evaluate both playable cards");
            Assert(plan.PlayableCardAdvices[0].CardGuid == 9001 && plan.PlayableCardAdvices[0].CardId == 21004,
                "王之力 (guid=9001) should rank #1 over 路障 for 南希露");
            Assert(!plan.PlayableCardAdvices[0].Reason.Contains("直伤"),
                "王之力 reason must NOT claim it is a direct-damage card: " + plan.PlayableCardAdvices[0].Reason);
            Assert(plan.PlayableCardAdvices[0].Probability > plan.PlayableCardAdvices[1].Probability,
                "王之力 probability must exceed 路障");

            // At 5/9 HP (remaining 1 HP after -4), 王之力 must be marked unsafe!
            snap.Self.Hp = 5;
            var lowPlan = BoardTurnAdvisor.Evaluate(snap);
            var kingLow = lowPlan.PlayableCardAdvices.Find(c => c.CardId == 21004);
            Assert(kingLow != null && !kingLow.IsRecommended && kingLow.Badge == "血量不足",
                "At 5 HP (leaving 1 HP), 王之力 must NOT be recommended");
        }

        private static void TestTargetSelectHeroPolicies()
        {
            static int PackStats(int atk, int def, bool counter) => (atk & 0xFF) | ((def & 0xFF) << 8) | ((counter ? 1 : 0) << 16);

            // 1) 南希露 (120): >2 tiles low-DEF 魔法茶壶 (dist 4, def 1) MUST beat 1-tile 典狱长 (dist 1, def 2, counters!) and Boss 看守 (def 2, hp 23)
            var nancyFrame = new DecisionFrame
            {
                Kind = DecisionKind.TargetSelect,
                Round = 1,
                Signature = "TGT_NANCY",
                Self = new HeroSnapshot { HeroId = 120, Hp = 5, MaxHp = 9, Atk = 8, Def = 3 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "target_monster", ItemId = 2001, Label = "典狱长", Quality = 0, Cost = 1, AuxInt1 = 12, AuxInt2 = 12, AuxInt3 = PackStats(3, 2, true), Enabled = true },
                    new LegalAction { Index = 1, ActionType = "target_monster", ItemId = 2002, Label = "看守 #1", Quality = 2, Cost = 5, AuxInt1 = 23, AuxInt2 = 23, AuxInt3 = PackStats(5, 2, true), Enabled = true },
                    new LegalAction { Index = 2, ActionType = "target_monster", ItemId = 2003, Label = "魔法茶壶 #1", Quality = 0, Cost = 4, AuxInt1 = 12, AuxInt2 = 12, AuxInt3 = PackStats(4, 1, true), Enabled = true },
                },
            };
            var nancyRes = TacticalEngine.Evaluate(nancyFrame);
            Assert(nancyRes.Top1 != null && nancyRes.Top1.ActionIndex == 2,
                "南希露 must prefer >2-tile low-DEF 魔法茶壶 #1 (immune to counter), got " + nancyRes.Top1?.Label);
            Assert(nancyRes.Top1.Probability > 0.50, "南希露 top target probability should be confident, got " + nancyRes.Top1.Probability);

            // 2) 蓝海晴 (114): HighHpBossDebuff should prefer Boss/Elite high-HP 看守 #1 over small monster
            nancyFrame.Self.HeroId = 114;
            nancyFrame.Signature = "TGT_HAIQING";
            var haiqingRes = TacticalEngine.Evaluate(nancyFrame);
            Assert(haiqingRes.Top1 != null && haiqingRes.Top1.ActionIndex == 1,
                "蓝海晴 (HighHpBossDebuff) should prefer high-HP Elite 看守 #1, got " + haiqingRes.Top1?.Label);

            // 3) 恋 (107): LowestHpAlly must prefer <=50% HP ally over full-HP ally
            var lianFrame = new DecisionFrame
            {
                Kind = DecisionKind.TargetSelect,
                Round = 3,
                Signature = "TGT_LIAN",
                Self = new HeroSnapshot { HeroId = 107, Hp = 9, MaxHp = 9, Atk = 2, Def = 2 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "target_ally", ItemId = 122, Label = "梅加斯", Cost = 3, AuxInt1 = 10, AuxInt2 = 10, AuxInt3 = PackStats(4, 1, false), Enabled = true },
                    new LegalAction { Index = 1, ActionType = "target_ally", ItemId = 120, Label = "南希露", Cost = 4, AuxInt1 = 3, AuxInt2 = 9, AuxInt3 = PackStats(3, 2, false), Enabled = true },
                },
            };
            var lianRes = TacticalEngine.Evaluate(lianFrame);
            Assert(lianRes.Top1 != null && lianRes.Top1.ActionIndex == 1,
                "恋 must prioritize <=50% HP ally 南希露, got " + lianRes.Top1?.Label);
        }

        private static void TestPerHeroDifferentiation()
        {
            // Verify all 38 distinct heroes exist with non-default bespoke profiles
            int[] sampleHeroes = { 101, 102, 106, 107, 113, 114, 120, 122, 130, 301, 305, 308 };
            for (int i = 0; i < sampleHeroes.Length; i++)
            {
                var p = HeroTacticalCatalog.GetHero(sampleHeroes[i]);
                Assert(p.HeroId == sampleHeroes[i] && !string.IsNullOrEmpty(p.ArchetypeTag) && !string.IsNullOrEmpty(p.SkillName),
                    "Missing bespoke hero profile for heroId=" + sampleHeroes[i]);
            }

            // Same event tile scores much higher for 芬妮 (102) than for 帕帕拉 (106)
            double fennyEvent = MoveRouteScorer.EvaluateTileUtility("事件", 0, 0, 0, new HeroSnapshot { HeroId = 102, Hp = 9, MaxHp = 9, Gold = 6 }, 2, out _);
            double paparaEvent = MoveRouteScorer.EvaluateTileUtility("事件", 0, 0, 0, new HeroSnapshot { HeroId = 106, Hp = 9, MaxHp = 9, Gold = 6 }, 2, out _);
            Assert(fennyEvent > paparaEvent + 0.5, $"芬妮 should value 事件 tiles higher than 帕帕拉 ({fennyEvent:0.2} vs {paparaEvent:0.2})");

            // Same 6-face dice roll scores higher for 蓝海晴 (114, 6点+6星币) than generic
            double hq6 = MoveRouteScorer.EvaluateTileUtility("普通格", 0, 0, 0, new HeroSnapshot { HeroId = 114, Hp = 9, MaxHp = 9 }, 2, out _, diceFace: 6);
            double generic6 = MoveRouteScorer.EvaluateTileUtility("普通格", 0, 0, 0, new HeroSnapshot { HeroId = 101, Hp = 9, MaxHp = 9 }, 2, out _, diceFace: 6);
            Assert(hq6 > generic6 + 0.7, $"蓝海晴 should receive 6-face bonus ({hq6:0.2} vs {generic6:0.2})");

            // Same shop offer (轨道炮 21001 vs 遥控骰子 20003) produces different preferences for 梅加斯 (122) vs 远野汉娜 (305)
            var shopMegath = new DecisionFrame
            {
                Kind = DecisionKind.ShopBuy,
                Round = 3,
                Signature = "SHOP_HERO_DIFF",
                Self = new HeroSnapshot { HeroId = 122, Hp = 10, MaxHp = 10, Gold = 10, HandCount = 3, HandLimit = 8 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "buy_card", ItemId = 21001, Label = "轨道炮", Cost = 5, AuxInt1 = 3, Enabled = true },
                    new LegalAction { Index = 1, ActionType = "buy_card", ItemId = 20005, Label = "遥控骰子", Cost = 5, AuxInt1 = 3, Enabled = true },
                },
            };
            var resMegath = TacticalEngine.Evaluate(shopMegath);
            shopMegath.Self.HeroId = 305; // 远野汉娜 (MoveControlWeight=1.55)
            var resHanna = TacticalEngine.Evaluate(shopMegath);
            var mOrb = resMegath.Ranked.Find(x => x.ItemId == 21001);
            var hOrb = resHanna.Ranked.Find(x => x.ItemId == 21001);
            Assert(mOrb.Score > hOrb.Score + 0.25, "梅加斯 must score 轨道炮 higher than 远野汉娜");
            Assert(resHanna.Top1.ItemId == 20005, "远野汉娜 must prefer 遥控骰子 over 轨道炮");
        }

        private static void TestPostDiceForkRoute()
        {
            // Verify 2-step lookahead breaks ties between identical 普通格 landings on realistic 6-tile branches
            var adj = new Dictionary<int, List<int>>
            {
                [1] = new List<int> { 2, 3 },
                [2] = new List<int> { 1, 4 }, [4] = new List<int> { 2, 6 }, [6] = new List<int> { 4, 8 }, [8] = new List<int> { 6, 10 }, [10] = new List<int> { 8, 12 }, [12] = new List<int> { 10, 14 }, [14] = new List<int> { 12 },
                [3] = new List<int> { 1, 5 }, [5] = new List<int> { 3, 7 }, [7] = new List<int> { 5, 9 }, [9] = new List<int> { 7, 11 }, [11] = new List<int> { 9, 13 }, [13] = new List<int> { 11, 15 }, [15] = new List<int> { 13 },
            };
            Func<int, double> eval = id => (id == 4 || id == 8 || id == 12) ? 2.6 : ((id == 5 || id == 9 || id == 13) ? -1.4 : 0.3);
            double lookLeft = MoveRouteScorer.ComputeNextTurnLookahead(adj, 2, 1, 0, eval);
            double lookRight = MoveRouteScorer.ComputeNextTurnLookahead(adj, 3, 1, 0, eval);
            Assert(lookLeft > lookRight + 1.0, $"Lookahead toward Relic ({lookLeft:0.2}) must beat Hazard ({lookRight:0.2})");

            var forkFrame = new DecisionFrame
            {
                Kind = DecisionKind.ForkRoute,
                Round = 2,
                Signature = "FORK_TEST_1",
                Self = new HeroSnapshot { HeroId = 125, Hp = 11, MaxHp = 11, Atk = 3, Def = 1, Gold = 16 },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "fork_landing", ItemId = 101, Label = "←左·普通格", Cost = 4, AuxInt3 = MoveRouteScorer.FlagHasHazard, AuxFloat3 = -0.5f, Enabled = true },
                    new LegalAction { Index = 1, ActionType = "fork_landing", ItemId = 102, Label = "→右·筹码格", Cost = 4, AuxInt3 = 0, AuxFloat3 = 1.2f, Enabled = true },
                    new LegalAction { Index = 2, ActionType = "fork_landing", ItemId = 103, Label = "↑上·商店", Cost = 2, AuxInt3 = MoveRouteScorer.FlagPassThroughStop, AuxFloat3 = 0.8f, Enabled = true },
                },
            };
            var res = TacticalEngine.Evaluate(forkFrame);
            Assert(res.Top1 != null && res.Top1.ItemId == 102, "Expected Relic landing (102) Top1, got " + res.Top1?.Label);
            Assert(res.Top1.Probability > 0.45, "Expected confident ForkRoute Top1 prob, got " + res.Top1.Probability);
            var haz = res.Ranked.Find(x => x.ItemId == 101);
            Assert(haz != null && haz.Badge == "高危避坑", "Hazard landing should be badged 高危避坑, got " + haz?.Badge);
        }

        private static void TestOutOfRangeAndQuotaGating()
        {
            // Exact reproduction of Screenshot 1: 摩西 (125) with 对怪板砖 (range 3) when 果冻护卫 is 4 tiles away -> IsPlayableNow=false!
            var snap = new BoardTurnSnapshot
            {
                Round = 1,
                IsPveMode = true,
                IsMyTurn = true,
                CanMoveNow = true,
                CanUseSkillNow = true,
                CanPlayAnyCardNow = true,
                Signature = "MOSES_RANGE_GATE",
                Self = new HeroSnapshot { HeroId = 125, HeroName = "摩西", Hp = 11, MaxHp = 11, Atk = 3, Def = 1, Gold = 16, SkillCd = 0, HandCount = 5, HandLimit = 8, CardUseTimes = 0, CardMaxUseCount = 1 },
                HandCards = new List<BoardHandCardInfo>
                {
                    new BoardHandCardInfo { SlotIndex = 0, CardGuid = 501, CardId = 21013, Name = "对怪板砖", CardType = 3, Role = 3, IsPlayableNow = false },
                    new BoardHandCardInfo { SlotIndex = 1, CardGuid = 502, CardId = 20014, Name = "汉堡", CardType = 3, Role = 4, IsPlayableNow = true },
                },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "果冻护卫", Hp = 20, MaxHp = 20, Atk = 4, Def = 1, DistanceSteps = 4, CanCounter = true, MonsterTier = 2 },
                },
            };

            var plan = BoardTurnAdvisor.Evaluate(snap);
            Assert(plan.PlayableCardAdvices.Find(c => c.CardId == 21013) == null,
                "Out-of-range 对怪板砖 (IsPlayableNow=false) MUST NOT be in PlayableCardAdvices");
            var burger = plan.PlayableCardAdvices.Find(c => c.CardId == 20014);
            Assert(burger != null && !burger.IsRecommended, "Full-HP 摩西 (11/11) should NOT be told to waste 汉堡");

            // When CanPlayAnyCardNow=false (e.g. 出牌 1/1), ZERO hand cards may be recommended
            snap.CanPlayAnyCardNow = false;
            var quotaPlan = BoardTurnAdvisor.Evaluate(snap);
            Assert(quotaPlan.PlayableCardAdvices.Count == 0, "Exhausted card play quota must yield 0 PlayableCardAdvices");
        }

        private static void TestMatchWinRateEstimator()
        {
            MatchWinRateEstimator.ResetMatchTracking(1001L);

            // PVE strong squad vs struggling squad
            var healthyPve = new BoardTurnSnapshot
            {
                Round = 5,
                IsPveMode = true,
                Difficulty = 1,
                Self = new HeroSnapshot { HeroId = 122, Hp = 10, MaxHp = 10, Atk = 5, Def = 2, Gold = 18, HandCount = 6, OwnedChipIds = new[] { 50066, 50028 } },
                Teammates = new List<BoardTeammateInfo>
                {
                    new BoardTeammateInfo { HeroId = 120, Hp = 9, MaxHp = 9, Atk = 4, Gold = 14, IsAlive = true },
                    new BoardTeammateInfo { HeroId = 107, Hp = 9, MaxHp = 9, Atk = 2, Gold = 12, IsAlive = true },
                    new BoardTeammateInfo { HeroId = 125, Hp = 11, MaxHp = 11, Atk = 4, Gold = 16, IsAlive = true },
                },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "魔法茶壶", Hp = 8, MaxHp = 12, Atk = 3, Def = 1, DistanceSteps = 6 },
                },
            };
            var crisisPve = new BoardTurnSnapshot
            {
                Round = 8,
                IsPveMode = true,
                Difficulty = 4,
                Self = new HeroSnapshot { HeroId = 122, Hp = 2, MaxHp = 10, Atk = 2, Def = 0, Gold = 2, HandCount = 1 },
                Teammates = new List<BoardTeammateInfo>
                {
                    new BoardTeammateInfo { HeroId = 120, Hp = 0, MaxHp = 9, Atk = 2, Gold = 2, IsAlive = false },
                    new BoardTeammateInfo { HeroId = 107, Hp = 2, MaxHp = 9, Atk = 1, Gold = 1, IsAlive = true },
                    new BoardTeammateInfo { HeroId = 125, Hp = 0, MaxHp = 11, Atk = 2, Gold = 0, IsAlive = false },
                },
                Monsters = new List<BoardMonsterInfo>
                {
                    new BoardMonsterInfo { Name = "Boss", Hp = 80, MaxHp = 80, Atk = 9, Def = 3, DistanceSteps = 2, MonsterTier = 1 },
                    new BoardMonsterInfo { Name = "精英", Hp = 30, MaxHp = 30, Atk = 7, Def = 2, DistanceSteps = 3, MonsterTier = 2 },
                },
            };

            var rHealthy = MatchWinRateEstimator.Evaluate(healthyPve, 1001L);
            var rCrisis = MatchWinRateEstimator.Evaluate(crisisPve, 1002L);
            Assert(rHealthy.IsPve && rHealthy.ModeLabel == "通关率", "PVE mode should report 通关率");
            Assert(rHealthy.Percent > rCrisis.Percent + 35, $"Healthy PVE ({rHealthy.Percent}%) must far exceed crisis ({rCrisis.Percent}%)");
            Assert(rHealthy.Percent >= 5 && rHealthy.Percent <= 97 && rCrisis.Percent >= 5, "Win rate must stay within [5, 97]");

            // PVP leader vs trailing
            var pvpLead = new BoardTurnSnapshot
            {
                Round = 8,
                IsPveMode = false,
                Self = new HeroSnapshot { HeroId = 101, Hp = 10, MaxHp = 10, Gold = 36, Level = 3, HandCount = 6 },
                Teammates = new List<BoardTeammateInfo>
                {
                    new BoardTeammateInfo { HeroId = 102, Hp = 6, MaxHp = 9, Gold = 12, Level = 1, IsAlive = true },
                    new BoardTeammateInfo { HeroId = 104, Hp = 5, MaxHp = 9, Gold = 10, Level = 1, IsAlive = true },
                    new BoardTeammateInfo { HeroId = 106, Hp = 4, MaxHp = 10, Gold = 8, Level = 0, IsAlive = true },
                },
            };
            var rPvp = MatchWinRateEstimator.Evaluate(pvpLead, 1003L);
            Assert(!rPvp.IsPve && rPvp.ModeLabel == "胜率", "PVP mode should report 胜率");
            Assert(rPvp.Percent >= 55, $"Dominant PVP leader should have >=55% win rate, got {rPvp.Percent}%");
        }

        private static void TestJsonCodecAndSidecarReply()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.ChipSelect,
                Round = 4,
                ArenaId = 82016,
                Signature = "JSON_TEST",
                Self = new HeroSnapshot { HeroId = 122, Hp = 9, MaxHp = 10, Gold = 12, OwnedChipIds = new[] { 50025 } },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "chip", ItemId = 50066, Label = "探天卫星", Quality = 3 },
                    new LegalAction { Index = 1, ActionType = "chip", ItemId = 50028, Label = "大背包", Quality = 2 },
                },
            };
            string req = AdvisorJsonCodec.SerializeInferRequest(frame, 42);
            Assert(req.Contains("\"cmd\":\"infer\"") && req.Contains("\"reqId\":42") && req.Contains("50066"), "Serialized infer request missing fields");

            string fakeReply = "{\"ok\":true,\"engine\":\"phase2-onnx\",\"latencyMs\":2.4,\"headline\":\"ONNX 首选 探天卫星\",\"summary\":\"指针注意力置信 81%\",\"ranked\":[{\"index\":0,\"prob\":0.81,\"score\":1.9,\"badge\":\"ONNX T0\",\"reason\":\"模型推荐\",\"guard\":false},{\"index\":1,\"prob\":0.19,\"score\":0.4,\"badge\":\"备选\",\"reason\":\"\",\"guard\":false}]}";
            Assert(AdvisorJsonCodec.TryParseSidecarReply(fakeReply, frame, out var parsed), "Sidecar reply should parse cleanly");
            Assert(parsed.Top1.ActionIndex == 0 && Math.Abs(parsed.Top1.Probability - 0.81) < 1e-4, "Parsed top1 mismatch");
        }

        private static void TestUxGuardFusion()
        {
            var frame = new DecisionFrame
            {
                Kind = DecisionKind.FightDefendDodge,
                Signature = "UXG_1",
                Self = new HeroSnapshot { Hp = 3, MaxHp = 10 },
                Fight = new FightSnapshot
                {
                    IsPlayerAttacker = false,
                    DodgeAvailable = true,
                    OpponentAtkMin = 15,
                    OpponentAtkMax = 15,
                    RevealedAttackerDie = 2,
                    SelfDefMin = 0,
                    SelfDefMax = 0,
                },
                Actions = new List<LegalAction>
                {
                    new LegalAction { Index = 0, ActionType = "defend", Label = "防御", Enabled = true },
                    new LegalAction { Index = 1, ActionType = "dodge", Label = "闪避", Enabled = true },
                },
            };

            var badNeural = new AdvisorResult
            {
                Kind = DecisionKind.FightDefendDodge,
                EngineSource = "phase2-onnx",
                Ranked = new List<ActionRecommendation>
                {
                    new ActionRecommendation { ActionIndex = 0, ActionType = "defend", Label = "防御", Probability = 0.90, Score = 2.0 },
                    new ActionRecommendation { ActionIndex = 1, ActionType = "dodge", Label = "闪避", Probability = 0.10, Score = -1.0 },
                },
            };

            var fused = TacticalEngine.Evaluate(frame, badNeural);
            Assert(fused.Top1.ActionType == "dodge", "UXGuard MUST override lethal defend from neural model");
            Assert(fused.EngineSource == "phase2-onnx+uxguard", "Expected engine source phase2-onnx+uxguard, got " + fused.EngineSource);
        }

        private static void TestDecisionRecorder()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "xingshu_advisor_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                var rec = new DecisionRecorder(tmp) { Enabled = true };
                var f = new DecisionFrame { Kind = DecisionKind.ChipSelect, Signature = "SIG_A", Self = new HeroSnapshot { HeroId = 122 } };
                var r = new AdvisorResult { Kind = DecisionKind.ChipSelect, EngineSource = "phase1-rules" };
                Assert(rec.RecordIfNew(f, r), "First frame should record");
                Assert(!rec.RecordIfNew(f, r), "Duplicate signature should be deduped");
                Assert(rec.RecordedCount == 1, "RecordedCount should be 1");
                string text = File.ReadAllText(rec.OutputPath);
                Assert(!text.Contains("playerId") && !text.Contains("nick"), "Recorded frame must contain zero PII");
            }
            finally
            {
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
