using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Hero-aware target selector for BattleSelectMonsterWindow / skill &amp; effect-card target picking.
    /// Uses each hero's bespoke <see cref="HeroTacticalProfile"/> and exact 1d6 combat math to
    /// recommend the optimal monster or teammate target with calibrated probabilities.
    /// </summary>
    public static class TargetSelectScorer
    {
        public static AdvisorResult ScoreTargetDecision(DecisionFrame frame)
        {
            var result = new AdvisorResult
            {
                Kind = DecisionKind.TargetSelect,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);

            var d6 = CombatAdvisorMath.DiscreteDist.Uniform(1, 6);
            var ourAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(
                CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Atk)), d6);
            var ourDefDist = CombatAdvisorMath.DiscreteDist.Convolve(
                CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Def)), d6);

            var recs = new List<ActionRecommendation>(frame.Actions.Count);

            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;

                bool isAlly = string.Equals(act.ActionType, "target_ally", StringComparison.OrdinalIgnoreCase);
                int dist = Math.Max(0, act.Cost);
                int monsterTier = act.Quality; // 0=Normal, 1=Boss, 2=Elite
                int tHp = Math.Max(1, act.AuxInt1);
                int tMaxHp = Math.Max(tHp, act.AuxInt2);
                int tAtk = act.AuxInt3 & 0xFF;
                int tDef = (act.AuxInt3 >> 8) & 0xFF;
                bool canCounter = ((act.AuxInt3 >> 16) & 1) != 0;
                string label = string.IsNullOrEmpty(act.Label) ? $"目标#{i + 1}" : act.Label;

                double score;
                string reason;

                if (isAlly)
                {
                    score = ScoreAllyTarget(hero, self, tHp, tMaxHp, tAtk, dist, out reason);
                }
                else
                {
                    score = ScoreMonsterTarget(
                        hero, self, ourAtkDist, ourDefDist, d6,
                        tHp, tMaxHp, tAtk, tDef, canCounter, monsterTier, dist, out reason);
                }

                if (!act.Enabled)
                {
                    score = -10.0;
                    reason = "当前不可选目标";
                }

                recs.Add(new ActionRecommendation
                {
                    ActionIndex = act.Index,
                    ActionType = act.ActionType,
                    ItemId = act.ItemId,
                    Label = label,
                    Score = score,
                    GuardLocked = !act.Enabled,
                    Reason = reason,
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.68);

            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (r.GuardLocked)
                {
                    r.Badge = "不可选";
                }
                else if (i == 0)
                {
                    r.Badge = r.Probability >= 0.45 ? "首选目标" : "推荐目标";
                }
                else if (i == 1 && r.Probability >= 0.18)
                {
                    r.Badge = "次选";
                }
                else
                {
                    r.Badge = "";
                }
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = $"[{hero.Name}·{hero.SkillName}] 首选 {result.Top1.Label}（{pct}%）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        private static double ScoreMonsterTarget(
            HeroTacticalProfile hero,
            HeroSnapshot self,
            CombatAdvisorMath.DiscreteDist ourAtkDist,
            CombatAdvisorMath.DiscreteDist ourDefDist,
            CombatAdvisorMath.DiscreteDist d6,
            int hp,
            int maxHp,
            int atk,
            int def,
            bool canCounter,
            int monsterTier,
            int dist,
            out string reason)
        {
            var mDefDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(def), d6);
            var strike = CombatAdvisorMath.EvaluateAttackVsDefense(ourAtkDist, mDefDist, hp, 0);

            bool effectiveCounter = canCounter;
            if (hero.TargetPolicy == SkillTargetPolicy.RemoteNoCounterRangeGt2 && dist > 2)
            {
                // 南希露 [远程侵入]: >2格免疫反击!
                effectiveCounter = false;
            }

            double selfKoRisk = 0.0;
            double counterDmg = 0.0;
            if (effectiveCounter)
            {
                var mAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(atk), d6);
                var counter = CombatAdvisorMath.EvaluateAttackVsDefense(mAtkDist, ourDefDist, Math.Max(1, self.Hp), 0);
                selfKoRisk = (1.0 - strike.KoProbability) * counter.KoProbability;
                counterDmg = (1.0 - strike.KoProbability) * counter.ExpectedDamage;
            }

            double tierBonus = monsterTier == 1 ? 0.55 : (monsterTier == 2 ? 0.30 : 0.0);
            double dmgEfficiency = strike.ExpectedDamage / Math.Max(1.0, hp);

            double score;
            switch (hero.TargetPolicy)
            {
                case SkillTargetPolicy.RemoteNoCounterRangeGt2:
                    // 南希露: strongly favors >2 tiles (zero counter!), low DEF (max expected damage & kill %), and efficient HP trade
                    double noCounterBonus = dist > 2 ? 1.85 : -1.20;
                    score = noCounterBonus
                        + strike.KoProbability * 4.0
                        + strike.ExpectedDamage * 0.42
                        + dmgEfficiency * 1.45
                        - def * 0.38
                        + tierBonus * (hero.BossFocusBias - 0.6)
                        - selfKoRisk * 4.5
                        - counterDmg * 0.25;
                    reason = dist > 2
                        ? $"距{dist}格免反击 · 防{def}均伤{strike.ExpectedDamage:0.1} · 击飞{strike.KoProbability * 100.0:0.#}%"
                        : $"距{dist}格会吃反击(险{selfKoRisk * 100.0:0.#}%) · 均伤{strike.ExpectedDamage:0.1}";
                    break;

                case SkillTargetPolicy.LowestHpKillable:
                    // Z3000 / 美咲 / 二阶堂希罗: kill-focused (triggers CD reset or multi-hit finish)
                    score = strike.KoProbability * 5.2
                        + dmgEfficiency * 2.2
                        + (12.0 / Math.Max(2.0, hp)) * 0.6
                        - def * 0.25
                        - selfKoRisk * 3.0;
                    reason = strike.KoProbability >= 0.40
                        ? $"斩杀率 {strike.KoProbability * 100.0:0.#}%（剩{hp}血·防{def}），优先收割"
                        : $"低血目标（{hp}/{maxHp}·防{def}），均伤 {strike.ExpectedDamage:0.1}";
                    break;

                case SkillTargetPolicy.HighHpBossDebuff:
                    // 蓝海晴 / 摩西 / 邦妮: maximize debuff/mark uptime on Boss/Elite/High-HP monsters
                    score = tierBonus * 2.2 * hero.BossFocusBias
                        + Math.Min(2.4, hp / 10.0) * 1.15
                        + atk * 0.16
                        + (canCounter ? 0.25 : 0.0);
                    string tierTag = monsterTier == 1 ? "Boss" : (monsterTier == 2 ? "精英" : "高血怪");
                    reason = $"{tierTag}({hp}血·攻{atk})，挂易伤/印记收益覆盖最高";
                    break;

                default:
                    score = strike.KoProbability * 4.2 * hero.CombatAggression
                        + strike.ExpectedDamage * 0.34
                        + dmgEfficiency * 1.25
                        + tierBonus * hero.BossFocusBias
                        - def * 0.28
                        - selfKoRisk * 4.2
                        - counterDmg * 0.20;
                    reason = strike.KoProbability >= 0.35
                        ? $"击飞率 {strike.KoProbability * 100.0:0.#}% · 均伤 {strike.ExpectedDamage:0.1} · 防{def}"
                        : $"均伤 {strike.ExpectedDamage:0.1}（{hp}血·防{def}）" + (effectiveCounter ? $" · 反击险{selfKoRisk * 100.0:0.#}%" : " · 无反击");
                    break;
            }

            return score;
        }

        private static double ScoreAllyTarget(
            HeroTacticalProfile hero,
            HeroSnapshot self,
            int hp,
            int maxHp,
            int atk,
            int dist,
            out string reason)
        {
            double hpRatio = (double)hp / Math.Max(1, maxHp);

            if (hero.TargetPolicy == SkillTargetPolicy.LowestHpAlly)
            {
                // 恋 (<=50% triggers bonus shield+card!), 璐璐, 多萝西
                double underHalfBonus = hpRatio <= 0.50 ? 2.20 : 0.0;
                double score = (1.0 - hpRatio) * 4.5 + underHalfBonus + (1.0 / Math.Max(1.0, hp)) * 1.2;
                reason = hpRatio <= 0.50
                    ? $"残血队友（{hp}/{maxHp}，≤50%），急救保命收益拉满"
                    : $"血线 {hp}/{maxHp}（{hpRatio * 100.0:0}%），优先续航保护";
                return score;
            }

            if (hero.TargetPolicy == SkillTargetPolicy.HighestAtkAlly)
            {
                // 樱羽艾玛 / 姬梦朝 / 照 / 阿尔 / 吉尔: buff / feed main carry
                double score = atk * 0.55 + hpRatio * 1.1 + (dist <= 6 ? 0.25 : 0.0);
                reason = $"高输出队友（攻{atk} · 血{hp}/{maxHp}），赋能/供牌转化率最高";
                return score;
            }

            double genericScore = (1.0 - hpRatio) * 2.0 + atk * 0.30;
            reason = $"队友状态 血{hp}/{maxHp} · 攻{atk}";
            return genericScore;
        }
    }
}
