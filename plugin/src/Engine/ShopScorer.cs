using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Phase 1 tactical evaluator for LandShopWindow card purchases.
    /// Weighs hero archetype alignment, current hand balance (attack/defense/effect),
    /// gold economy, and free-card value.
    /// </summary>
    public static class ShopScorer
    {
        public static AdvisorResult ScoreShopDecision(DecisionFrame frame)
        {
            var result = new AdvisorResult
            {
                Kind = DecisionKind.ShopBuy,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            bool hasHero = ChipPriorCatalog.TryGetHero(self.HeroId, out HeroPriorEntry heroMeta);
            int heroMask = hasHero ? heroMeta.ArchetypeMask : (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Card);

            // Inspect current hand composition
            int atkCards = 0, defCards = 0, effCards = 0;
            if (self.HandCardIds != null)
            {
                for (int i = 0; i < self.HandCardIds.Length; i++)
                {
                    if (ChipPriorCatalog.TryGetCard(self.HandCardIds[i], out var cm))
                    {
                        if (cm.Role == 1) atkCards++;
                        else if (cm.Role == 2) defCards++;
                        else effCards++;
                    }
                }
            }

            int freeSlots = Math.Max(0, self.HandLimit - self.HandCount);
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;

            var scored = new List<ActionRecommendation>(frame.Actions.Count);
            LegalAction skipAction = null;
            double bestBuyScore = double.NegativeInfinity;

            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;
                if (string.Equals(act.ActionType, "skip_shop", StringComparison.OrdinalIgnoreCase))
                {
                    skipAction = act;
                    continue;
                }

                int cardId = act.ItemId;
                bool hasMeta = ChipPriorCatalog.TryGetCard(cardId, out CardMetaEntry meta);
                string cardName = !string.IsNullOrEmpty(act.Label) ? act.Label : (hasMeta ? meta.Name : ("卡牌#" + cardId));
                int price = Math.Max(0, act.Cost);
                bool affordable = act.Enabled && price <= self.Gold && freeSlots > 0;

                double baseVal = hasMeta ? meta.BaseValue : 0.55;
                int role = hasMeta ? meta.Role : (act.AuxInt1 == 1 ? 1 : (act.AuxInt1 == 2 ? 2 : 5));

                double score = baseVal * 2.2;
                string reason = "性价比适中";

                // Free card is almost always strong unless hand is full
                if (price == 0 && freeSlots > 0)
                {
                    score += 0.95;
                    reason = "免费白嫖卡牌，直接拿下";
                }
                else
                {
                    // Gold efficiency penalty (typical card price 3..10 gold)
                    double priceRatio = self.Gold > 0 ? (double)price / Math.Max(6.0, self.Gold) : 1.0;
                    score -= price * 0.075 + priceRatio * 0.35;
                }

                // Role needs
                if (role == 5 && baseVal >= 0.85) // Remote dice / teleport
                {
                    score += 0.65;
                    reason = "遥控/位移神卡，控格与躲怪极强";
                }
                else if (role == 3) // Effect damage card
                {
                    if ((heroMask & (int)(ChipArchetypeFlags.Card | ChipArchetypeFlags.Mark)) != 0)
                    {
                        score += 0.55;
                        reason = "契合效果牌输出流派，建议购入";
                    }
                    else
                    {
                        score += 0.20;
                        reason = "补足远程直伤与清怪手段";
                    }
                }
                else if (role == 2) // Defense battle card
                {
                    if (defCards == 0 || hpRatio <= 0.60)
                    {
                        score += 0.52;
                        reason = hpRatio <= 0.60 ? "血线偏低，急需防御保命牌" : "手牌缺防御，建议补一张保底";
                    }
                    else if (defCards >= 3)
                    {
                        score -= 0.35;
                        reason = "手牌防御牌已充足，优先级降低";
                    }
                }
                else if (role == 1) // Attack battle card
                {
                    if (atkCards == 0 && (heroMask & (int)ChipArchetypeFlags.Attack) != 0)
                    {
                        score += 0.45;
                        reason = "补足战斗进攻火力";
                    }
                    else if (atkCards >= 3)
                    {
                        score -= 0.30;
                        reason = "进攻牌较多，注意防卡手";
                    }
                }
                else if (role == 4) // Heal / buff
                {
                    if (hpRatio <= 0.65)
                    {
                        score += 0.50;
                        reason = "低血量回复增益价值极高";
                    }
                }

                // Hand fullness pressure
                if (freeSlots <= 1 && price > 0)
                {
                    score -= 0.55;
                    reason = "手牌接近上限，仅建议买核心卡";
                }

                if (!affordable)
                {
                    score = -5.0;
                    reason = freeSlots <= 0 ? "手牌已满" : (price > self.Gold ? $"星币不足（需{price}）" : "已售罄");
                }
                else if (score > bestBuyScore)
                {
                    bestBuyScore = score;
                }

                scored.Add(new ActionRecommendation
                {
                    ActionIndex = act.Index,
                    ActionType = act.ActionType,
                    ItemId = cardId,
                    Label = cardName,
                    Score = score,
                    Reason = reason,
                    GuardLocked = !affordable,
                });
            }

            if (skipAction != null)
            {
                double skipScore = bestBuyScore < 1.15 ? 1.40 : 0.80;
                scored.Add(new ActionRecommendation
                {
                    ActionIndex = skipAction.Index,
                    ActionType = "skip_shop",
                    ItemId = 0,
                    Label = "留钱离开",
                    Score = skipScore,
                    Reason = bestBuyScore < 1.15 ? "本轮货架性价比偏低，建议省钱留经济" : "买完核心牌后即可离开",
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(scored, temperature: 0.70);

            for (int i = 0; i < scored.Count; i++)
            {
                var r = scored[i];
                if (r.ActionType == "skip_shop")
                {
                    r.Badge = i == 0 ? "建议省钱" : "可跳过";
                }
                else if (r.GuardLocked)
                {
                    r.Badge = "不可购";
                }
                else if (i == 0 && r.Score >= 1.75)
                {
                    r.Badge = "必买";
                }
                else if (r.Score >= 1.30)
                {
                    r.Badge = "推荐买";
                }
                else if (r.Score >= 0.95)
                {
                    r.Badge = "按需买";
                }
                else
                {
                    r.Badge = "跳过";
                }
            }

            result.Ranked = scored;
            if (result.Top1 != null)
            {
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = result.Top1.ActionType == "skip_shop"
                    ? $"建议留钱离开（{pct}%）"
                    : $"推荐购买 [{result.Top1.Label}]（{pct}%）";
                result.Summary = $"星币 {self.Gold} · 空位 {freeSlots} · {result.Top1.Reason}";
            }
            return result;
        }
    }
}
