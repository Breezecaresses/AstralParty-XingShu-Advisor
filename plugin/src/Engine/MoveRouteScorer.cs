using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Hero-aware tile, 2-step next-turn lookahead, and post-dice fork/landing scorer.
    /// Recognizes all 29 official Astral Party LandType categories and scales tile utility by each
    /// hero's bespoke <see cref="HeroTacticalProfile"/> weights (economy, heal sweet-spot, events, speed, aggression).
    /// Supports:
    ///   - Pre-roll 1..6 landing radar (BoardTurnAdvisor)
    ///   - Remote / fixed dice point selection (DecisionKind.MoveDice)
    ///   - Post-dice-roll fork / multi-destination landing selection (DecisionKind.ForkRoute)
    /// </summary>
    public static class MoveRouteScorer
    {
        public const int FlagHasMonster = 1 << 0;
        public const int FlagHasHazard = 1 << 1;
        public const int FlagHasAlly = 1 << 2;
        public const int FlagStoppable = 1 << 3;
        public const int FlagHasFork = 1 << 4;
        public const int FlagPassMonster = 1 << 5;
        public const int FlagPassHazard = 1 << 6;
        public const int FlagPassThroughStop = 1 << 7;

        public static Dictionary<int, List<int>> EnumerateReachableByStep(
            Dictionary<int, List<int>> adjacency,
            int startNodeId,
            IList<int> firstForward,
            int maxSteps)
        {
            var result = new Dictionary<int, List<int>>(maxSteps);
            if (adjacency == null || !adjacency.ContainsKey(startNodeId) || maxSteps <= 0)
            {
                return result;
            }

            var frontier = new List<(int node, int prev)>();
            if (firstForward != null && firstForward.Count > 0)
            {
                for (int i = 0; i < firstForward.Count; i++)
                {
                    int n = firstForward[i];
                    if (adjacency.ContainsKey(n) && n != startNodeId) frontier.Add((n, startNodeId));
                }
            }
            if (frontier.Count == 0 && adjacency.TryGetValue(startNodeId, out var adj))
            {
                for (int i = 0; i < adj.Count; i++)
                {
                    int n = adj[i];
                    if (adjacency.ContainsKey(n) && n != startNodeId) frontier.Add((n, startNodeId));
                }
            }

            for (int step = 1; step <= maxSteps && frontier.Count > 0; step++)
            {
                var uniqNodes = new List<int>(frontier.Count);
                for (int i = 0; i < frontier.Count; i++)
                {
                    if (!uniqNodes.Contains(frontier[i].node)) uniqNodes.Add(frontier[i].node);
                }
                result[step] = uniqNodes;

                if (step == maxSteps) break;
                var nextFrontier = new List<(int node, int prev)>();
                var seenEdge = new HashSet<long>();
                for (int i = 0; i < frontier.Count; i++)
                {
                    var cur = frontier[i];
                    if (!adjacency.TryGetValue(cur.node, out var nexts) || nexts == null) continue;
                    int added = 0;
                    for (int j = 0; j < nexts.Count; j++)
                    {
                        int nxt = nexts[j];
                        if (nxt == cur.prev && nexts.Count > 1) continue;
                        if (!adjacency.ContainsKey(nxt)) continue;
                        long edgeKey = ((long)cur.node << 32) | (uint)nxt;
                        if (seenEdge.Add(edgeKey))
                        {
                            nextFrontier.Add((nxt, cur.node));
                            added++;
                        }
                    }
                    if (added == 0 && nexts.Count == 1 && adjacency.ContainsKey(nexts[0]))
                    {
                        nextFrontier.Add((nexts[0], cur.node));
                    }
                    if (nextFrontier.Count >= 48) break;
                }
                frontier = nextFrontier;
            }
            return result;
        }

        /// <summary>
        /// Computes 2-step Expectimax lookahead: the average best tile utility reachable on the NEXT
        /// turn's 1..6 roll from <paramref name="landingNodeId"/> (excluding immediate backtracking to prevNodeId).
        /// Helps break ties between identical "普通格" landings by preferring routes leading toward Relic/Shop tiles!
        /// </summary>
        public static double ComputeNextTurnLookahead(
            Dictionary<int, List<int>> adjacency,
            int landingNodeId,
            int prevNodeId,
            int extraMovePoint,
            Func<int, double> tileBaseValueResolver)
        {
            if (adjacency == null || tileBaseValueResolver == null || !adjacency.ContainsKey(landingNodeId))
            {
                return 0.0;
            }

            var nextForward = new List<int>(4);
            if (adjacency.TryGetValue(landingNodeId, out var nbrs) && nbrs != null)
            {
                for (int i = 0; i < nbrs.Count; i++)
                {
                    if (nbrs[i] != prevNodeId || nbrs.Count == 1) nextForward.Add(nbrs[i]);
                }
            }

            int maxEff = Math.Min(12, Math.Max(6, 6 + extraMovePoint));
            var byStep = EnumerateReachableByStep(adjacency, landingNodeId, nextForward, maxEff);
            double sum = 0.0;
            int counted = 0;
            for (int face = 1; face <= 6; face++)
            {
                int eff = Math.Max(1, Math.Min(maxEff, face + extraMovePoint));
                if (!byStep.TryGetValue(eff, out var dests) || dests == null || dests.Count == 0) continue;
                double best = double.NegativeInfinity;
                for (int k = 0; k < dests.Count; k++)
                {
                    double v = tileBaseValueResolver(dests[k]);
                    if (v > best) best = v;
                }
                if (best > double.NegativeInfinity)
                {
                    sum += best;
                    counted++;
                }
            }
            return counted > 0 ? (sum / counted) : 0.0;
        }

        public static double EvaluateTileUtility(
            string tileName,
            int flags,
            float monsterHp,
            float monsterAtk,
            HeroSnapshot self,
            int round,
            out string reason,
            int diceFace = 0,
            TacticalPolicyOptions policy = null)
        {
            self = self ?? new HeroSnapshot();
            policy = policy ?? TacticalPolicyOptions.Default;
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;
            bool hasMonster = (flags & FlagHasMonster) != 0;
            bool hasHazard = (flags & FlagHasHazard) != 0;
            bool hasAlly = (flags & FlagHasAlly) != 0;
            bool passMonster = (flags & FlagPassMonster) != 0;
            bool passHazard = (flags & FlagPassHazard) != 0;
            string t = tileName ?? "";

            int starCost = HeroTacticalCatalog.ResolveEffectiveStarCost(self);
            bool starPriority = policy.PrioritizeStarUp && self.Level < 3 && starCost > 0;
            bool canStarUpNow = starPriority && self.Gold >= starCost;
            bool almostStarUp = starPriority && !canStarUpNow && (starCost - self.Gold) <= 5;

            double score = 0.0;
            reason = string.IsNullOrEmpty(t) ? "常规前进落点" : t;

            // Recognize all 29 official Astral Party LandType labels with Star-Up & hero-specific weights
            if (ContainsAny(t, "保障", "出生", "加油", "Born", "FillingStation"))
            {
                if (canStarUpNow)
                {
                    // MEGA-PRIORITY: holding enough gold for Star-Up -> upgrading star is optimal!
                    // (Empirical Crazy proof: 3★ = 97.5% WR vs 1★ = 75.5% WR!)
                    score += 5.60;
                    reason = $"★ 钱已够升{self.Level + 1}★({self.Gold}/{starCost}币)！最优踩{t}直接升星";
                }
                else if (self.Level < 3 && starCost > 0)
                {
                    score += 0.55;
                    reason = $"{t}格（升{self.Level + 1}★还差{Math.Max(0, starCost - self.Gold)}币）";
                }
                else
                {
                    score += 0.45;
                    reason = $"{t}格（已满3★，可常规路过）";
                }
            }
            else if (ContainsAny(t, "筹码", "Relic"))
            {
                score += 2.65;
                reason = "筹码格（核心成长收益最高）";
            }
            else if (ContainsAny(t, "再动", "MoveAgain"))
            {
                score += 2.00 * hero.MoveControlWeight;
                reason = "再动格（额外行动回合，节奏极强）";
            }
            else if (ContainsAny(t, "商店", "贩卖机", "建筑商店", "Shop", "Pveshop", "Vendor", "BuildingShop"))
            {
                if (canStarUpNow && self.Gold < starCost + 8 && hero.HeroId != 101)
                {
                    // Protect Star-Up gold: don't prioritize a Shop over a Star-Up tile when gold is tight!
                    score += 0.55 * hero.EconomyShopWeight;
                    reason = $"商店格（持{self.Gold}币应优先留着升{self.Level + 1}★，暂不急逛店）";
                }
                else if (self.Gold >= 8)
                {
                    score += 1.80 * hero.EconomyShopWeight;
                    reason = $"商店格（持{self.Gold}星币 · {hero.Name}购物权重×{hero.EconomyShopWeight:0.0}）";
                }
                else
                {
                    score += 0.50 * hero.EconomyShopWeight;
                    reason = $"商店格（星币仅{self.Gold}，暂缺购买力）";
                }
            }
            else if (ContainsAny(t, "医院", "回血", "治疗", "恢复", "Heal", "Hospital", "Recover"))
            {
                if (hpRatio <= hero.HpSweetSpotRatio)
                {
                    score += 2.20 * hero.HealSafetyWeight;
                    reason = $"血线偏低({self.Hp}/{self.MaxHp})，优先踩{t}续航";
                }
                else
                {
                    score += 0.28 * hero.HealSafetyWeight;
                    reason = hero.HeroId == 106 ? "帕帕拉控血期，无需急着回满" : "血量健康，治疗格收益一般";
                }
            }
            else if (ContainsAny(t, "抽卡", "礼物", "星币", "悬赏", "DrawCard", "Gift", "RollGold", "OfferAreward"))
            {
                bool isCoinTile = ContainsAny(t, "星币", "悬赏", "RollGold", "OfferAreward");
                double baseR = ContainsAny(t, "抽卡", "DrawCard")
                    ? (self.HandCount < self.HandLimit ? 1.58 * hero.EffectDamageWeight : 0.45)
                    : (1.32 * hero.EconomyShopWeight);
                score += (round <= 5 ? baseR * 1.15 : baseR);
                if (isCoinTile && almostStarUp)
                {
                    score += 0.75;
                    reason = $"{t}格，补足升{self.Level + 1}★最后{starCost - self.Gold}星币！";
                }
                else
                {
                    reason = $"{t}格，稳定补强手牌/经济";
                }
            }
            else if (ContainsAny(t, "事件", "命运", "占卜", "机关", "训练", "彩票", "赌博", "Event", "Destiny", "Divination", "Gimmick", "MindTraining", "Lottery", "Gamble"))
            {
                double evMult = hero.TargetPolicy == SkillTargetPolicy.SelfEventTrigger ? 1.85 : 1.0; // 芬妮事件+3星币
                score += 0.85 * evMult;
                if (hero.TargetPolicy == SkillTargetPolicy.SelfEventTrigger && almostStarUp) score += 0.50;
                reason = hero.TargetPolicy == SkillTargetPolicy.SelfEventTrigger
                    ? $"芬妮专属高收益：{t}格触发被动赚星币"
                    : $"{t}格，中高波动收益";
            }
            else if (ContainsAny(t, "传送", "跳跃", "飞门", "Portal", "Jump", "Pursuit"))
            {
                score += 0.82 * hero.MoveControlWeight;
                reason = $"{t}格，快速跨区机动";
            }
            else if (ContainsAny(t, "掉血", "陷阱", "突击", "炮台", "BloodLoss", "MonsterPursuit", "Trap", "Battery"))
            {
                score -= 1.45 * hero.HealSafetyWeight;
                reason = $"危险{t}格，建议规避";
            }
            else
            {
                score += 0.30;
            }

            // Hero-specific exact dice face bonuses
            if (hero.HeroId == 114 && diceFace == 6)
            {
                score += 0.95;
                reason += " · 蓝海晴6点+6星币";
            }
            else if (hero.HeroId == 305 && diceFace >= 6)
            {
                score += 0.45;
                reason += " · 汉娜高点+星币";
            }

            // Monster evaluation scaled by hero CombatAggression, PlaystylePreset & safety
            double safetyScale = policy.Preset == PlaystylePreset.CrazyHardcore ? 1.30
                : (policy.Preset == PlaystylePreset.AggressiveCarry ? 0.82 : 1.0);
            if (hasMonster)
            {
                double estOurAtk = self.Atk + 3.5;
                double estMonsterAtk = (monsterAtk > 0 ? monsterAtk : 3.0) + 3.5;
                bool likelyKill = monsterHp > 0 && estOurAtk >= monsterHp + 1.0;
                bool dangerToUs = self.Hp > 0 && estMonsterAtk - (self.Def + 3.5) >= self.Hp * 0.72;

                if (likelyKill && !dangerToUs)
                {
                    score += 1.65 * hero.CombatAggression;
                    if (!canStarUpNow) reason = $"可击倒目标怪物（怪{monsterHp:0}血），收益高";
                }
                else if (dangerToUs)
                {
                    score -= 2.45 * hero.HealSafetyWeight * safetyScale;
                    if (!canStarUpNow) reason = $"高危怪物（攻{monsterAtk:0}），易被反杀";
                }
                else
                {
                    score += 0.25 * hero.CombatAggression;
                    if (!canStarUpNow) reason = $"落点遇怪（{monsterHp:0}血），可压血交互";
                }
            }

            if (hasHazard)
            {
                score -= 1.35 * safetyScale;
                reason += " · 注意陷阱/路障";
            }

            if (passMonster)
            {
                score -= 0.45 * hero.HealSafetyWeight * safetyScale;
                reason += " · 途经怪物";
            }

            if (passHazard)
            {
                score -= 0.85 * safetyScale;
                reason += " · 途经陷阱/路障";
            }

            if (hasAlly && (hero.TargetPolicy == SkillTargetPolicy.LowestHpAlly || hero.HeroId == 304 || hero.HeroId == 305
                || (policy.TeamCoopPriority && self.TeamLowHpCount > 0)))
            {
                score += policy.Preset == PlaystylePreset.TeamSupport ? 0.80 : 0.48;
            }

            return score;
        }

        public static AdvisorResult ScoreMoveDiceDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.MoveDice,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            var recs = new List<ActionRecommendation>(frame.Actions.Count);

            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;
                double tileScore = EvaluateTileUtility(
                    act.Label,
                    act.AuxInt3,
                    act.AuxFloat1,
                    act.AuxFloat2,
                    self,
                    frame.Round,
                    out string reason,
                    diceFace: act.ItemId,
                    policy: policy);

                double lookahead = act.AuxFloat3 * 0.26;
                double tempo = act.ItemId * 0.04 * hero.MoveControlWeight;
                double total = tileScore + lookahead + tempo;
                if (lookahead >= 0.35 && reason.Length < 24)
                {
                    reason += " · 下轮前景佳";
                }

                recs.Add(new ActionRecommendation
                {
                    ActionIndex = act.Index,
                    ActionType = "dice",
                    ItemId = act.ItemId,
                    Label = $"{act.ItemId}点 ({act.Label})",
                    Score = total,
                    Reason = reason,
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.72);
            for (int i = 0; i < recs.Count; i++)
            {
                if (i == 0) recs[i].Badge = recs[i].Score >= 4.5 ? "立即升星" : "最优落点";
                else if (i == 1 && recs[i].Probability >= 0.20) recs[i].Badge = "备选";
                else if (recs[i].Score < -0.5) recs[i].Badge = "避坑";
                else recs[i].Badge = "";
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = $"[{hero.Name}] 推荐选 {result.Top1.ItemId} 点（{pct}%）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        /// <summary>
        /// Post-dice-roll fork / multi-destination landing recommendation scorer (DecisionKind.ForkRoute).
        /// Combines immediate Star-Up priority, landing tile value, pass-through risk/stop value,
        /// 2-step next-turn lookahead, and hero bespoke coefficients.
        /// </summary>
        public static AdvisorResult ScoreForkRouteDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.ForkRoute,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            var recs = new List<ActionRecommendation>(frame.Actions.Count);

            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;

                double tileScore = EvaluateTileUtility(
                    act.Label,
                    act.AuxInt3,
                    act.AuxFloat1,
                    act.AuxFloat2,
                    self,
                    frame.Round,
                    out string reason,
                    diceFace: 0,
                    policy: policy);

                double lookahead = act.AuxFloat3 * 0.30;
                bool isPassStop = (act.AuxInt3 & FlagPassThroughStop) != 0;
                double passBonus = isPassStop ? 0.28 : 0.0;

                double total = tileScore + lookahead + passBonus;

                if (lookahead >= 0.38 && tileScore < 4.0)
                {
                    reason += " · 下轮近高收益格";
                }
                else if (lookahead <= -0.35 && tileScore < 4.0)
                {
                    reason += " · 前方高危区";
                }
                if (isPassStop)
                {
                    reason = $"途经可停({act.Cost}步) · " + reason;
                }

                recs.Add(new ActionRecommendation
                {
                    ActionIndex = act.Index,
                    ActionType = act.ActionType,
                    ItemId = act.ItemId, // Landing LandId!
                    Label = string.IsNullOrEmpty(act.Label) ? $"落点#{act.ItemId}" : act.Label,
                    Score = total,
                    Reason = reason,
                    GuardLocked = !act.Enabled,
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.72);
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (i == 0)
                {
                    r.Badge = r.Score >= 4.5 ? "立即升星" : (r.Score >= 1.80 ? "首选落点" : "推荐落点");
                }
                else if (i == 1 && r.Probability >= 0.18)
                {
                    r.Badge = "次选落点";
                }
                else if (r.Score <= -0.60)
                {
                    r.Badge = "高危避坑";
                }
                else
                {
                    r.Badge = "可选";
                }
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = result.Top1.Score >= 4.5
                    ? $"[{hero.Name}·优先升星] 直奔 {result.Top1.Label}（{pct}%）"
                    : $"[{hero.Name}·掷骰选路] 首选 {result.Top1.Label}（{pct}%）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        /// <summary>
        /// Scores LandFillingStationWindow ("停留升星" vs "继续前进") when stepping onto / passing
        /// a Born / FillingStation / Gift tile.
        /// </summary>
        public static AdvisorResult ScoreFillingStationDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.FillingStation,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            int starCost = HeroTacticalCatalog.ResolveEffectiveStarCost(self);
            bool canStarUp = self.Level < 3 && starCost > 0 && self.Gold >= starCost;

            var recs = new List<ActionRecommendation>(2);
            for (int i = 0; i < frame.Actions.Count; i++)
            {
                var act = frame.Actions[i];
                if (act == null) continue;
                bool isStop = string.Equals(act.ActionType, "stop_upgrade", StringComparison.OrdinalIgnoreCase);
                bool isGiftTile = act.AuxInt1 == 1;

                if (isStop)
                {
                    double score;
                    string reason;
                    bool guard = false;
                    if (isGiftTile)
                    {
                        score = 3.2;
                        reason = "礼物格停留可领奖励，收益稳定";
                    }
                    else if (canStarUp && policy.PrioritizeStarUp)
                    {
                        score = 6.5;
                        guard = true;
                        reason = $"持{self.Gold}币≥升{self.Level + 1}★需{starCost}币，立刻停留升星(满星通关率+22%)！";
                    }
                    else if (self.Level >= 3)
                    {
                        score = -1.2;
                        reason = "已满3★，无需在此停留";
                    }
                    else
                    {
                        score = -1.6;
                        reason = $"升{self.Level + 1}★还差{Math.Max(0, starCost - self.Gold)}星币，暂不能升星";
                    }
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = act.ActionType,
                        ItemId = act.ItemId,
                        Label = string.IsNullOrEmpty(act.Label) ? "停留升星" : act.Label,
                        Score = act.Enabled ? score : -10.0,
                        GuardLocked = guard || !act.Enabled,
                        Reason = reason,
                    });
                }
                else
                {
                    double score = (canStarUp && policy.PrioritizeStarUp && !isGiftTile) ? -1.5 : 2.8;
                    string reason = !act.Enabled
                        ? "当前不可跳过停留"
                        : ((canStarUp && policy.PrioritizeStarUp)
                            ? "钱已够升星，不建议路过浪费保障点"
                            : (self.Level >= 3 ? "已满3★，直接继续前进" : $"星币不足({self.Gold}/{starCost})，继续前进攒钱"));
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = act.ActionType,
                        ItemId = act.ItemId,
                        Label = string.IsNullOrEmpty(act.Label) ? "继续前进" : act.Label,
                        Score = act.Enabled ? score : -10.0,
                        GuardLocked = !act.Enabled,
                        Reason = reason,
                    });
                }
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.65);
            for (int i = 0; i < recs.Count; i++)
            {
                if (i == 0) recs[i].Badge = recs[i].ActionType == "stop_upgrade" ? (canStarUp ? "必停升星" : "建议停留") : "继续前进";
                else recs[i].Badge = recs[i].GuardLocked ? "不可选" : "不建议";
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = $"[{hero.Name}·保障点] {result.Top1.Label}（{pct}%）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        private static bool ContainsAny(string text, params string[] keys)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < keys.Length; i++)
            {
                if (text.IndexOf(keys[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }
}
