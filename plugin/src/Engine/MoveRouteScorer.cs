using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Tile &amp; 2-step Expectimax move scorer for remote dice / fixed dice / fork choices.
    /// LegalAction fields for DecisionKind.MoveDice:
    ///   Index = dice slot index (0-based)
    ///   ItemId = dice point (1..N)
    ///   AuxInt1 = best target landId
    ///   AuxInt2 = best target tileType int (maps to Astral Party LandType)
    ///   AuxInt3 = bitflags: bit0=hasMonster, bit1=hasHazard, bit2=hasAlly, bit3=isStoppable, bit4=hasFork
    ///   AuxFloat1 = monsterHp (0 if none)
    ///   AuxFloat2 = monsterAtk (0 if none)
    /// </summary>
    public static class MoveRouteScorer
    {
        public const int FlagHasMonster = 1 << 0;
        public const int FlagHasHazard = 1 << 1;
        public const int FlagHasAlly = 1 << 2;
        public const int FlagStoppable = 1 << 3;
        public const int FlagHasFork = 1 << 4;

        /// <summary>
        /// Pure board-graph forward walker (up to maxDice steps) returning all reachable destination landIds per dice point.
        /// Used by both runtime scanner and unit tests.
        /// </summary>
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
            out string reason)
        {
            self = self ?? new HeroSnapshot();
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;
            bool hasMonster = (flags & FlagHasMonster) != 0;
            bool hasHazard = (flags & FlagHasHazard) != 0;
            bool hasAlly = (flags & FlagHasAlly) != 0;
            string t = tileName ?? "";

            double score = 0.0;
            reason = string.IsNullOrEmpty(t) ? "常规前进落点" : t;

            // High-value PVE tiles by localized or enum name
            if (ContainsAny(t, "筹码", "Relic"))
            {
                score += 2.35;
                reason = "落点筹码格（核心成长收益极高）";
            }
            else if (ContainsAny(t, "商店", "Shop", "Vendor", "BuildingShop"))
            {
                if (self.Gold >= 8)
                {
                    score += 1.75;
                    reason = $"商店格（持有{self.Gold}星币可采购补强）";
                }
                else
                {
                    score += 0.55;
                    reason = $"商店格（星币仅{self.Gold}，收益一般）";
                }
            }
            else if (ContainsAny(t, "治疗", "医院", "恢复", "Heal", "Hospital", "Recover"))
            {
                if (hpRatio <= 0.65)
                {
                    score += 2.10;
                    reason = $"低血量（{self.Hp}/{self.MaxHp}）优先踩治疗续航";
                }
                else
                {
                    score += 0.40;
                    reason = "当前血量健康，治疗格收益较低";
                }
            }
            else if (ContainsAny(t, "礼物", "宝箱", "星币", "Gift", "Coin", "Gold", "Draw", "Card"))
            {
                score += round <= 5 ? 1.25 : 0.95;
                reason = "资源/补牌格，稳定提升经济与手牌";
            }
            else if (ContainsAny(t, "事件", "问号", "Event", "Gimmick", "MindTraining"))
            {
                score += 0.70;
                reason = "事件/机关格，中高波动收益";
            }
            else if (ContainsAny(t, "陷阱", "扣血", "Pursuit", "Trap", "Damage"))
            {
                score -= 1.25;
                reason = "危险惩罚格，建议规避";
            }
            else
            {
                score += 0.35;
            }

            // Monster evaluation: killable monster = high reward; lethal monster = heavy penalty!
            if (hasMonster)
            {
                double estOurAtk = self.Atk + 3.5;
                double estMonsterAtk = (monsterAtk > 0 ? monsterAtk : 3.0) + 3.5;
                bool likelyKill = monsterHp > 0 && estOurAtk >= monsterHp + 1.0;
                bool dangerToUs = self.Hp > 0 && estMonsterAtk - (self.Def + 3.5) >= self.Hp * 0.75;

                if (likelyKill && !dangerToUs)
                {
                    score += 1.65;
                    reason = $"可击倒路径怪物（怪{monsterHp:0}血），收益高";
                }
                else if (dangerToUs)
                {
                    score -= 2.40;
                    reason = $"路径有高威胁怪物（攻{monsterAtk:0}），易被反杀";
                }
                else
                {
                    score += 0.30;
                    reason = $"路径遇怪（{monsterHp:0}血），可消耗压血";
                }
            }

            if (hasHazard)
            {
                score -= 1.35;
                reason += " · 注意地面召唤物/陷阱";
            }

            if (hasAlly && hpRatio <= 0.7)
            {
                score += 0.25;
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
                    out string reason);

                // Slight tempo bonus for covering more distance when all else is equal
                double tempo = act.ItemId * 0.04;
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

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.75);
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
                result.Headline = $"推荐选 {result.Top1.ItemId} 点（{pct}%）";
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
