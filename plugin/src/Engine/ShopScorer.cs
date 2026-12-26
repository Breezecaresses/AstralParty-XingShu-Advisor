using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Hero-aware Phase 1 tactical evaluator for LandShopWindow card purchases.
    /// Enforces Star-Up gold protection ("钱够时以升星为最优，除非特例") alongside team ATM transfer
    /// awareness, per-hero <see cref="HeroTacticalProfile"/> weights, and exact <see cref="CardTacticalSpec"/> semantics.
    /// </summary>
    public static class ShopScorer
    {
        public static AdvisorResult ScoreShopDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.ShopBuy,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            bool hasHero = ChipPriorCatalog.TryGetHero(self.HeroId, out HeroPriorEntry heroMeta);
            int heroMask = hasHero ? heroMeta.ArchetypeMask : (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Card);

            // Exact Star-Up gold threshold (0 if already 3★)
            int starCost = HeroTacticalCatalog.ResolveEffectiveStarCost(self);
            bool starPriority = policy.PrioritizeStarUp && self.Level < 3 && starCost > 0;
            bool canStarUpNow = starPriority && self.Gold >= starCost;
            bool almostStarUp = starPriority && !canStarUpNow && (starCost - self.Gold) <= 4;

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
            double econEase = 1.0 / Math.Max(0.65, hero.EconomyShopWeight);

            var scored = new List<ActionRecommendation>(frame.Actions.Count);
            LegalAction skipAction = null;
            double bestBuyScore = double.NegativeInfinity;
            bool hasFreeOrSurplusBuy = false;
            bool hasEmergencyException = false;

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
                CardTacticalSpec spec = HeroTacticalCatalog.GetCardSpec(cardId, act.AuxInt1, role);

                double score = baseVal * 2.05;
                string reason = "性价比适中";

                // Free card is almost always strong unless hand is full
                if (price == 0 && freeSlots > 0)
                {
                    score += 0.98;
                    reason = "免费白嫖卡牌，直接拿下";
                }
                else
                {
                    // Hero-calibrated gold efficiency penalty (e.g. 帕露南 buys aggressively, low-econ heroes save)
                    double priceRatio = self.Gold > 0 ? (double)price / Math.Max(6.0, self.Gold) : 1.0;
                    score -= (price * 0.072 + priceRatio * 0.34) * econEase;
                }

                // Exact semantic role + per-hero coefficient valuation
                switch (spec.Role)
                {
                    case CardSemanticRole.RemoteDiceMove:
                        score += (baseVal >= 0.85 ? 0.72 : 0.42) * hero.MoveControlWeight;
                        reason = hero.MoveControlWeight >= 1.35
                            ? $"契合{hero.Name}高机动定位（权重×{hero.MoveControlWeight:0.0}），强烈建议购入"
                            : "遥控/位移控格卡，抢筹码与避怪极强";
                        break;

                    case CardSemanticRole.DirectDamageMonster:
                        bool cardArchetype = (heroMask & (int)(ChipArchetypeFlags.Card | ChipArchetypeFlags.Mark)) != 0;
                        score += (cardArchetype ? 0.52 : 0.28) * hero.EffectDamageWeight;
                        reason = hero.EffectDamageWeight >= 1.30
                            ? $"高度契合{hero.Name}效果输出流（×{hero.EffectDamageWeight:0.0}），推荐入手"
                            : "补足远程直伤与清怪手段";
                        break;

                    case CardSemanticRole.SelfAtkBuffHpCost:
                        if (self.Hp > spec.SelfHpCost + 2)
                        {
                            score += 0.55 * hero.SelfAtkBuffWeight;
                            reason = hero.SelfAtkBuffWeight >= 1.40
                                ? $"{hero.Name}高收益爆发增益牌（+{spec.AtkGain}攻 · 权重×{hero.SelfAtkBuffWeight:0.0}）"
                                : $"耗{spec.SelfHpCost}血换+{spec.AtkGain}攻，适合高攻连招";
                        }
                        else
                        {
                            score -= 0.25;
                            reason = $"当前血量偏低({self.Hp})，自损爆发牌暂不急买";
                        }
                        break;

                    case CardSemanticRole.DefendBattle:
                        if (defCards == 0 || hpRatio <= hero.HpSweetSpotRatio)
                        {
                            score += 0.54 * hero.DefenseReserveWeight;
                            reason = hpRatio <= hero.HpSweetSpotRatio
                                ? $"低于{hero.Name}安全血线，急需防御保命牌"
                                : $"手牌缺防御（防御系数×{hero.DefenseReserveWeight:0.0}），建议补一张保底";
                        }
                        else if (defCards >= 3)
                        {
                            score -= 0.35;
                            reason = "手牌防御牌已充足，优先级降低";
                        }
                        break;

                    case CardSemanticRole.AttackBattle:
                        if (atkCards <= 1)
                        {
                            score += 0.44 * hero.CombatAggression;
                            reason = hero.CombatAggression >= 1.30
                                ? $"贴合{hero.Name}高攻强战打法（×{hero.CombatAggression:0.0}），补足爆发"
                                : "补足战斗进攻火力";
                        }
                        else if (atkCards >= 3)
                        {
                            score -= 0.32;
                            reason = "进攻牌较多，注意防卡手";
                        }
                        break;

                    case CardSemanticRole.HealSustain:
                        if (hpRatio <= hero.HpSweetSpotRatio)
                        {
                            score += 0.56 * hero.HealSafetyWeight;
                            reason = $"低血量回复增益契合{hero.Name}安全线，价值极高";
                        }
                        else if (hero.HeroId == 106)
                        {
                            score -= 0.20;
                            reason = "帕帕拉控半血期，回复牌优先级低";
                        }
                        break;

                    case CardSemanticRole.CardDrawEconomy:
                        score += (freeSlots >= 2 ? 0.50 : 0.15) * hero.EconomyShopWeight;
                        reason = "过牌/经济滚雪球，前期收益高";
                        break;

                    case CardSemanticRole.BuildingCard:
                        score += 0.48 * Math.Max(hero.EconomyShopWeight, hero.EffectDamageWeight * 0.85);
                        reason = "部署建筑且不占出牌次数，稳赚不亏";
                        break;

                    case CardSemanticRole.TrapObstacle:
                        score += spec.GrantsExtraPlay ? 0.35 : 0.08;
                        reason = spec.GrantsExtraPlay ? "不占出牌位控场卡，可按需购入" : "常规控场陷阱，非核心不必花大钱";
                        break;

                    case CardSemanticRole.AllyBuff:
                    case CardSemanticRole.SelfDefBuff:
                        score += 0.32 * hero.DefenseReserveWeight;
                        reason = "团队/自身属性增益，按阵容选配";
                        break;
                }

                // Hand fullness pressure
                if (freeSlots <= 1 && price > 0)
                {
                    score -= 0.55;
                    reason = "手牌接近上限，仅建议买核心卡";
                }

                // Crazy Moses empirical card affinity (防御大/特大, 闪避反击, 暗影突袭, 攻击大/特大)
                if (self.HeroId == 125)
                {
                    score += HeroTacticalCatalog.GetCrazyMosesCardBonus(cardId);
                }

                // Team-coop rescue boost when teammates are low HP
                if (policy.TeamCoopPriority && self.IsPveMode && self.TeamLowHpCount > 0
                    && (spec.Role == CardSemanticRole.HealSustain || spec.Role == CardSemanticRole.AllyBuff))
                {
                    score += policy.Preset == PlaystylePreset.TeamSupport ? 0.55 : 0.28;
                    reason = $"队友残血({self.TeamLowHpCount}人)，团队续航/增益卡价值提升";
                }

                // =================================================================
                // STAR-UP GOLD PROTECTION ("在钱够时以升星为最优，除非特例")
                // Empirical proof (5,962 Crazy Moses matches): 3★ = 97.52% WR vs 1★ = 75.47% WR!
                // =================================================================
                bool breaksStarUp = canStarUpNow && price > 0 && (self.Gold - price) < starCost;
                bool isSurvivalException = (hpRatio <= 0.55 && defCards == 0)
                    && (spec.Role == CardSemanticRole.DefendBattle || spec.Role == CardSemanticRole.HealSustain);
                bool isParunanException = self.HeroId == 101 && price <= 4; // 帕露南开店返币特例
                bool isAggressiveGodCardException = policy.Preset == PlaystylePreset.AggressiveCarry
                    && (cardId == 20005 || cardId == 20032); // 激进速推特例: 遥控骰子/命运的指引

                if (affordable)
                {
                    if (price == 0)
                    {
                        hasFreeOrSurplusBuy = true;
                        reason = canStarUpNow
                            ? "免费白嫖不占升星钱，直接拿下"
                            : "免费白嫖卡牌，直接拿下";
                    }
                    else if (canStarUpNow && !breaksStarUp)
                    {
                        hasFreeOrSurplusBuy = true;
                        int remainAfter = self.Gold - price;
                        reason = $"余币充足(买后剩{remainAfter}≥升{self.Level + 1}★需{starCost}) · " + reason;
                    }
                    else if (breaksStarUp)
                    {
                        if (isSurvivalException)
                        {
                            hasEmergencyException = true;
                            score += 0.45;
                            reason = $"残血缺防特例(血{self.Hp}/{self.MaxHp}·0防牌)，先买保命再升星";
                        }
                        else if (isParunanException)
                        {
                            score -= 0.45;
                            reason = $"帕露南返币特例(价{price})，可酌情购入";
                        }
                        else if (isAggressiveGodCardException)
                        {
                            hasEmergencyException = true;
                            reason = "激进速推特例：抢控格神卡";
                        }
                        else
                        {
                            // Standard Star-Up protection: DO NOT break Star-Up gold!
                            score -= 2.10;
                            reason = $"钱已够升{self.Level + 1}★(持{self.Gold}≥{starCost}币)，买此牌会断升星！建议留钱";
                        }
                    }
                    else if (almostStarUp && price >= 4 && !isSurvivalException && !isParunanException)
                    {
                        score -= 0.95;
                        reason = $"距升{self.Level + 1}★仅差{starCost - self.Gold}币，谨慎花钱";
                    }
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
                double leaveThreshold = hero.EconomyShopWeight >= 1.35 ? 1.02 : 1.18;
                double skipScore;
                string skipReason;

                if (canStarUpNow && !hasFreeOrSurplusBuy && !hasEmergencyException)
                {
                    // Protect Star-Up gold strongly!
                    skipScore = Math.Max(2.25, bestBuyScore + 0.85);
                    skipReason = $"持{self.Gold}币已够升{self.Level + 1}★(需{starCost}币)，保升星最优，直奔保障点！";
                }
                else if (almostStarUp && bestBuyScore < leaveThreshold + 0.25)
                {
                    skipScore = Math.Max(1.65, bestBuyScore + 0.40);
                    skipReason = $"距升{self.Level + 1}★仅差{starCost - self.Gold}币，建议省钱冲星";
                }
                else
                {
                    skipScore = bestBuyScore < leaveThreshold ? 1.42 : 0.78;
                    skipReason = bestBuyScore < leaveThreshold ? "本轮货架契合度偏低，建议省钱留经济" : "买完核心牌后即可离开";
                }

                scored.Add(new ActionRecommendation
                {
                    ActionIndex = skipAction.Index,
                    ActionType = "skip_shop",
                    ItemId = 0,
                    Label = canStarUpNow ? "保升星留钱" : "留钱离开",
                    Score = skipScore,
                    Reason = skipReason,
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(scored, temperature: 0.70);

            for (int i = 0; i < scored.Count; i++)
            {
                var r = scored[i];
                if (r.ActionType == "skip_shop")
                {
                    r.Badge = i == 0 ? (canStarUpNow ? "保升星留钱" : "建议省钱") : "可跳过";
                }
                else if (r.GuardLocked)
                {
                    r.Badge = "不可购";
                }
                else if (canStarUpNow && r.Score < 0.40)
                {
                    r.Badge = "会断升星";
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
                string heroTag = hero.HeroId > 0 ? $"{hero.Name}·{hero.ArchetypeTag}" : "商店购牌";
                bool canTransferTeam = policy.TeamCoopPriority && self.IsPveMode && self.TeamStarShortfallCount > 0
                    && (self.Level >= 3 || (starCost > 0 && self.Gold >= starCost + 8));
                string atmHint = canTransferTeam ? " · 余币可[星币转账]助队友升星" : "";
                string starTag = self.Level < 3 && starCost > 0 ? $" · {self.Level}★({self.Gold}/{starCost})" : $" · {self.Level}★";

                result.Headline = result.Top1.ActionType == "skip_shop"
                    ? (canStarUpNow ? $"[{hero.Name}] 保升星留钱（{pct}%）" : $"[{hero.Name}] 建议留钱离开（{pct}%）")
                    : $"[{hero.Name}] 推荐购买 [{result.Top1.Label}]（{pct}%）";
                result.Summary = $"{heroTag}{starTag} · 空位{freeSlots} · {result.Top1.Reason}{atmHint}";
            }
            return result;
        }
    }
}
