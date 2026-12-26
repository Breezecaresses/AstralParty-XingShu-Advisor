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
        public const int FlagTargetCanCounter = 1 << 16;
        public const int FlagTargetAlreadyMarked = 1 << 17;
        public const int FlagTargetThreatensLowHpAlly = 1 << 18;

        public static AdvisorResult ScoreTargetDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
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
            int enabledMonsterCount = 0;
            int alreadyMarkedMonsterCount = 0;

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
                bool canCounter = (act.AuxInt3 & FlagTargetCanCounter) != 0;
                bool alreadyMarked = (act.AuxInt3 & FlagTargetAlreadyMarked) != 0;
                bool threatensLowHpAlly = (act.AuxInt3 & FlagTargetThreatensLowHpAlly) != 0;
                string label = string.IsNullOrEmpty(act.Label) ? $"目标#{i + 1}" : act.Label;

                double score;
                string reason;
                bool skipMarkedLock = false;

                if (isAlly)
                {
                    score = ScoreAllyTarget(hero, self, policy, tHp, tMaxHp, tAtk, dist, out reason);
                }
                else
                {
                    if (act.Enabled) enabledMonsterCount++;
                    if (policy.SkipAlreadyMarkedTargets && alreadyMarked)
                    {
                        if (act.Enabled) alreadyMarkedMonsterCount++;
                        skipMarkedLock = true;
                        score = -9.5;
                        reason = "已持有我方标记，切勿重复浪费技能！";
                    }
                    else
                    {
                        score = ScoreMonsterTarget(
                            hero, self, policy, ourAtkDist, ourDefDist, d6,
                            tHp, tMaxHp, tAtk, tDef, canCounter, threatensLowHpAlly, monsterTier, dist, out reason);
                    }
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
                    GuardLocked = !act.Enabled || skipMarkedLock,
                    Reason = reason,
                    Badge = skipMarkedLock ? "已标记" : "",
                });
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.68);

            bool allMonstersMarked = enabledMonsterCount > 0 && alreadyMarkedMonsterCount == enabledMonsterCount;
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (r.Badge == "已标记")
                {
                    continue;
                }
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
            if (allMonstersMarked)
            {
                result.Headline = $"[{hero.Name}·{hero.SkillName}] 全场均已标记，建议点[取消]留技能";
                result.Summary = "所有候选怪物均已持有我方印记，勿浪费技能冷却";
            }
            else if (result.Top1 != null)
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
            TacticalPolicyOptions policy,
            CombatAdvisorMath.DiscreteDist ourAtkDist,
            CombatAdvisorMath.DiscreteDist ourDefDist,
            CombatAdvisorMath.DiscreteDist d6,
            int hp,
            int maxHp,
            int atk,
            int def,
            bool canCounter,
            bool threatensLowHpAlly,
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
            double teamThreatBoost = (policy.TeamCoopPriority && threatensLowHpAlly)
                ? (policy.Preset == PlaystylePreset.TeamSupport ? 2.05 : 1.35)
                : 0.0;

            double score;
            switch (hero.TargetPolicy)
            {
                case SkillTargetPolicy.RemoteNoCounterRangeGt2:
                    double noCounterBonus = dist > 2 ? 1.85 : -1.20;
                    score = noCounterBonus
                        + strike.KoProbability * 4.0
                        + strike.ExpectedDamage * 0.42
                        + dmgEfficiency * 1.45
                        - def * 0.38
                        + tierBonus * (hero.BossFocusBias - 0.6)
                        + teamThreatBoost
                        - selfKoRisk * 4.5
                        - counterDmg * 0.25;
                    reason = dist > 2
                        ? $"距{dist}格免反击 · 防{def}均伤{strike.ExpectedDamage:0.1} · 击飞{strike.KoProbability * 100.0:0.#}%"
                        : $"距{dist}格会吃反击(险{selfKoRisk * 100.0:0.#}%) · 均伤{strike.ExpectedDamage:0.1}";
                    break;

                case SkillTargetPolicy.LowestHpKillable:
                    score = strike.KoProbability * 5.2
                        + dmgEfficiency * 2.2
                        + (12.0 / Math.Max(2.0, hp)) * 0.6
                        + teamThreatBoost
                        - def * 0.25
                        - selfKoRisk * 3.0;
                    reason = strike.KoProbability >= 0.40
                        ? $"斩杀率 {strike.KoProbability * 100.0:0.#}%（剩{hp}血·防{def}），优先收割"
                        : $"低血目标（{hp}/{maxHp}·防{def}），均伤 {strike.ExpectedDamage:0.1}";
                    break;

                case SkillTargetPolicy.HighHpBossDebuff:
                    // 摩西 / 蓝海晴 / 邦妮: maximize debuff/mark uptime on unmarked Boss/Elite/high-ATK threats
                    double atkWeight = hero.HeroId == 125 ? 0.28 : 0.16; // 摩西破绽让怪攻防骰归0，高攻/高防怪收益极大!
                    double defWeight = hero.HeroId == 125 ? 0.24 : 0.08;
                    score = tierBonus * 2.4 * hero.BossFocusBias
                        + Math.Min(2.4, hp / 10.0) * 1.15
                        + atk * atkWeight
                        + def * defWeight
                        + teamThreatBoost
                        + (canCounter ? 0.35 : 0.0);
                    string tierTag = monsterTier == 1 ? "未标记Boss" : (monsterTier == 2 ? "未标记精英" : "未标记高威胁怪");
                    reason = hero.HeroId == 125
                        ? $"{tierTag}({hp}血·攻{atk}防{def})，挂破绽使怪攻防骰归0"
                        : $"{tierTag}({hp}血·攻{atk})，挂易伤/印记全队收益最高";
                    break;

                default:
                    score = strike.KoProbability * 4.2 * hero.CombatAggression
                        + strike.ExpectedDamage * 0.34
                        + dmgEfficiency * 1.25
                        + tierBonus * hero.BossFocusBias
                        + teamThreatBoost
                        - def * 0.28
                        - selfKoRisk * 4.2
                        - counterDmg * 0.20;
                    reason = strike.KoProbability >= 0.35
                        ? $"击飞率 {strike.KoProbability * 100.0:0.#}% · 均伤 {strike.ExpectedDamage:0.1} · 防{def}"
                        : $"均伤 {strike.ExpectedDamage:0.1}（{hp}血·防{def}）" + (effectiveCounter ? $" · 反击险{selfKoRisk * 100.0:0.#}%" : " · 无反击");
                    break;
            }

            if (teamThreatBoost > 0.0)
            {
                reason += " · 威慑残血队友";
            }

            return score;
        }

        private static double ScoreAllyTarget(
            HeroTacticalProfile hero,
            HeroSnapshot self,
            TacticalPolicyOptions policy,
            int hp,
            int maxHp,
            int atk,
            int dist,
            out string reason)
        {
            double hpRatio = (double)hp / Math.Max(1, maxHp);
            double supportBoost = (policy.TeamCoopPriority && policy.Preset == PlaystylePreset.TeamSupport) ? 1.25 : 1.0;

            if (hero.TargetPolicy == SkillTargetPolicy.LowestHpAlly)
            {
                double underHalfBonus = hpRatio <= 0.50 ? 2.20 : 0.0;
                double score = ((1.0 - hpRatio) * 4.5 + underHalfBonus + (1.0 / Math.Max(1.0, hp)) * 1.2) * supportBoost;
                reason = hpRatio <= 0.50
                    ? $"残血队友（{hp}/{maxHp}，≤50%），急救保命收益拉满"
                    : $"血线 {hp}/{maxHp}（{hpRatio * 100.0:0}%），优先续航保护";
                return score;
            }

            if (hero.TargetPolicy == SkillTargetPolicy.HighestAtkAlly)
            {
                double score = atk * 0.55 + hpRatio * 1.1 + (dist <= 6 ? 0.25 : 0.0);
                reason = $"高输出队友（攻{atk} · 血{hp}/{maxHp}），赋能/供牌转化率最高";
                return score;
            }

            double genericScore = (1.0 - hpRatio) * 2.0 * supportBoost + atk * 0.30;
            reason = $"队友状态 血{hp}/{maxHp} · 攻{atk}";
            return genericScore;
        }
    }
}
