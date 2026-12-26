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
