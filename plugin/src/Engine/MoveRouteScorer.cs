using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Hero-aware tile &amp; Expectimax move scorer for remote dice / fixed dice / normal 1..6 landing radar.
    /// Recognizes all 29 official Astral Party LandType categories and scales tile utility by each
    /// hero's bespoke <see cref="HeroTacticalProfile"/> weights (economy, heal sweet-spot, events, speed, aggression).
    /// </summary>
    public static class MoveRouteScorer
    {
        public const int FlagHasMonster = 1 << 0;
        public const int FlagHasHazard = 1 << 1;
        public const int FlagHasAlly = 1 << 2;
        public const int FlagStoppable = 1 << 3;
        public const int FlagHasFork = 1 << 4;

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

        public static double EvaluateTileUtility(
            string tileName,
            int flags,
            float monsterHp,
            float monsterAtk,
            HeroSnapshot self,
            int round,
            out string reason,
            int diceFace = 0)
        {
            self = self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;
            bool hasMonster = (flags & FlagHasMonster) != 0;
            bool hasHazard = (flags & FlagHasHazard) != 0;
            bool hasAlly = (flags & FlagHasAlly) != 0;
            string t = tileName ?? "";

            double score = 0.0;
            reason = string.IsNullOrEmpty(t) ? "常规前进落点" : t;

            // Recognize all 29 official Astral Party LandType labels with hero-specific weights!
            if (ContainsAny(t, "筹码", "Relic"))
            {
                score += 2.55;
                reason = "筹码格（核心成长收益最高）";
            }
            else if (ContainsAny(t, "再动", "MoveAgain"))
            {
                score += 1.95 * hero.MoveControlWeight;
                reason = "再动格（额外行动回合，节奏极强）";
            }
            else if (ContainsAny(t, "商店", "贩卖机", "建筑商店", "Shop", "Pveshop", "Vendor", "BuildingShop"))
            {
                if (self.Gold >= 8)
                {
                    score += 1.75 * hero.EconomyShopWeight;
                    reason = $"商店格（持{self.Gold}星币 · {hero.Name}购物权重×{hero.EconomyShopWeight:0.0}）";
                }
                else
                {
                    score += 0.55 * hero.EconomyShopWeight;
                    reason = $"商店格（星币仅{self.Gold}，暂缺购买力）";
                }
            }
            else if (ContainsAny(t, "医院", "回血", "治疗", "恢复", "Heal", "Hospital", "Recover"))
            {
                if (hpRatio <= hero.HpSweetSpotRatio)
                {
                    score += 2.15 * hero.HealSafetyWeight;
                    reason = $"血线偏低({self.Hp}/{self.MaxHp})，优先踩{t}续航";
                }
                else
                {
                    score += 0.30 * hero.HealSafetyWeight;
                    reason = hero.HeroId == 106 ? "帕帕拉控血期，无需急着回满" : "血量健康，治疗格收益一般";
                }
            }
            else if (ContainsAny(t, "抽卡", "礼物", "星币", "悬赏", "加油站", "DrawCard", "Gift", "RollGold", "OfferAreward", "FillingStation"))
            {
                double baseR = ContainsAny(t, "抽卡", "DrawCard")
                    ? (self.HandCount < self.HandLimit ? 1.55 * hero.EffectDamageWeight : 0.45)
                    : (1.30 * hero.EconomyShopWeight);
                score += (round <= 5 ? baseR * 1.15 : baseR);
                reason = $"{t}格，稳定补强手牌/经济";
            }
            else if (ContainsAny(t, "事件", "命运", "占卜", "机关", "训练", "彩票", "赌博", "Event", "Destiny", "Divination", "Gimmick", "MindTraining", "Lottery", "Gamble"))
            {
                double evMult = hero.TargetPolicy == SkillTargetPolicy.SelfEventTrigger ? 1.85 : 1.0; // 芬妮事件额外+3星币!
                score += 0.85 * evMult;
                reason = hero.TargetPolicy == SkillTargetPolicy.SelfEventTrigger
                    ? $"芬妮专属高收益：{t}格触发被动赚星币"
                    : $"{t}格，中高波动收益";
            }
            else if (ContainsAny(t, "传送", "跳跃", "飞门", "Portal", "Jump", "Pursuit"))
            {
                score += 0.80 * hero.MoveControlWeight;
                reason = $"{t}格，快速跨区机动";
            }
            else if (ContainsAny(t, "掉血", "陷阱", "突击", "炮台", "BloodLoss", "MonsterPursuit", "Trap", "Battery"))
            {
                score -= 1.40 * hero.HealSafetyWeight;
                reason = $"危险{t}格，建议规避";
            }
            else
            {
                score += 0.30;
            }

            // Hero-specific exact dice face bonuses (e.g. 蓝海晴 6点 +6星币, 远野汉娜 >=6点 +1星币)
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

            // Monster evaluation scaled by hero CombatAggression
            if (hasMonster)
            {
                double estOurAtk = self.Atk + 3.5;
                double estMonsterAtk = (monsterAtk > 0 ? monsterAtk : 3.0) + 3.5;
                bool likelyKill = monsterHp > 0 && estOurAtk >= monsterHp + 1.0;
                bool dangerToUs = self.Hp > 0 && estMonsterAtk - (self.Def + 3.5) >= self.Hp * 0.72;

                if (likelyKill && !dangerToUs)
                {
                    score += 1.65 * hero.CombatAggression;
                    reason = $"可击倒路径怪物（怪{monsterHp:0}血），收益高";
                }
                else if (dangerToUs)
                {
                    score -= 2.40 * hero.HealSafetyWeight;
                    reason = $"路径高危怪物（攻{monsterAtk:0}），易被反杀";
                }
                else
                {
                    score += 0.25 * hero.CombatAggression;
                    reason = $"路径遇怪（{monsterHp:0}血），可压血交互";
                }
            }

            if (hasHazard)
            {
                score -= 1.35;
                reason += " · 注意陷阱/路障";
            }

            if (hasAlly && (hero.TargetPolicy == SkillTargetPolicy.LowestHpAlly || hero.HeroId == 304 || hero.HeroId == 305))
            {
                score += 0.45;
            }

            return score;
        }

        public static AdvisorResult ScoreMoveDiceDecision(DecisionFrame frame)
        {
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
                    diceFace: act.ItemId);

                double tempo = act.ItemId * 0.04 * hero.MoveControlWeight;
                double total = tileScore + tempo;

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
                if (i == 0) recs[i].Badge = "最优落点";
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
