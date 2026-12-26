using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Exact discrete dice probability engine (1..6 convolution) for Astral Party combat:
    ///   - FightDefendDodge (STEP_CHOOSEACTIVE): exact defend survival % &amp; expected damage vs dodge %
    ///   - FightChallenge (STEP_CHALLENGE): attack kill % &amp; expected damage vs counter-attack KO risk
    ///   - FightCard (STEP_USECARD): marginal kill/survival EV per battle card vs saving card
    /// Also provides deterministic UXGuard safety overrides for Phase 2 ONNX inference.
    /// </summary>
    public static class CombatAdvisorMath
    {
        public readonly struct DiscreteDist
        {
            public readonly int Min;
            public readonly double[] Probs; // Probs[v - Min]

            public int Max => Min + (Probs != null ? Probs.Length - 1 : 0);

            public DiscreteDist(int min, double[] probs)
            {
                Min = min;
                Probs = probs;
            }

            public static DiscreteDist Fixed(int value) => new DiscreteDist(value, new[] { 1.0 });

            public static DiscreteDist Uniform(int min, int max)
            {
                if (max < min) { int t = min; min = max; max = t; }
                int len = max - min + 1;
                double[] p = new double[len];
                double w = 1.0 / len;
                for (int i = 0; i < len; i++) p[i] = w;
                return new DiscreteDist(min, p);
            }

            public static DiscreteDist Convolve(DiscreteDist a, DiscreteDist b)
            {
                int min = a.Min + b.Min;
                int len = a.Probs.Length + b.Probs.Length - 1;
                double[] p = new double[len];
                for (int i = 0; i < a.Probs.Length; i++)
                {
                    double pa = a.Probs[i];
                    if (pa <= 0.0) continue;
                    for (int j = 0; j < b.Probs.Length; j++)
                    {
                        p[i + j] += pa * b.Probs[j];
                    }
                }
                return new DiscreteDist(min, p);
            }
        }

        public readonly struct CombatOutcome
        {
            public readonly double KoProbability;
            public readonly double ExpectedDamage;
            public readonly double MinDamageProbability; // damage == 1

            public CombatOutcome(double koProb, double expectedDmg, double minDmgProb)
            {
                KoProbability = koProb;
                ExpectedDamage = expectedDmg;
                MinDamageProbability = minDmgProb;
            }
        }

        /// <summary>
        /// Astral Party damage rule: damage = max(1, attackTotal - defenseTotal) + bonusDamage.
        /// </summary>
        public static CombatOutcome EvaluateAttackVsDefense(
            DiscreteDist attackTotal,
            DiscreteDist defenseTotal,
            int defenderEffectiveHp,
            int bonusDamage)
        {
            double ko = 0.0;
            double expDmg = 0.0;
            double minProb = 0.0;
            int hp = Math.Max(1, defenderEffectiveHp);
            int bonus = Math.Max(0, bonusDamage);

            for (int i = 0; i < attackTotal.Probs.Length; i++)
            {
                double pa = attackTotal.Probs[i];
                if (pa <= 0.0) continue;
                int atk = attackTotal.Min + i;

                for (int j = 0; j < defenseTotal.Probs.Length; j++)
                {
                    double pd = defenseTotal.Probs[j];
                    if (pd <= 0.0) continue;
                    int def = defenseTotal.Min + j;

                    double prob = pa * pd;
                    int raw = Math.Max(1, atk - def);
                    int dmg = raw + bonus;
                    expDmg += prob * dmg;
                    if (dmg >= hp) ko += prob;
                    if (raw == 1) minProb += prob;
                }
            }
            return new CombatOutcome(Clamp01(ko), expDmg, Clamp01(minProb));
        }

        /// <summary>
        /// Astral Party dodge rule: defender rolls minDodgeDie..6 (normally 1..6; Moses passive 1251201 adds +1 min die per stack)
        /// and succeeds if dodgeRoll > attackerDie (0 if opponent has Moses mark 1250201!).
        /// </summary>
        public static double ComputeDodgeSuccessProbability(
            int revealedAttackerDie,
            bool dodgeAvailable,
            int minDodgeDie = 1,
            bool opponentZeroDie = false)
        {
            if (!dodgeAvailable) return 0.0;
            int dMin = Math.Max(1, Math.Min(6, minDodgeDie));
            int dCount = 6 - dMin + 1;
            if (opponentZeroDie) return 1.0; // 1..6 > 0 always succeeds!
            if (revealedAttackerDie >= 1 && revealedAttackerDie <= 6)
            {
                int wins = Math.Max(0, 6 - Math.Max(revealedAttackerDie, dMin - 1));
                return (double)wins / dCount;
            }
            int totalWins = 0;
            for (int a = 1; a <= 6; a++)
            {
                for (int d = dMin; d <= 6; d++)
                {
                    if (d > a) totalWins++;
                }
            }
            return (double)totalWins / (6.0 * dCount);
        }

        public static AdvisorResult ScoreDefendDodge(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.FightDefendDodge,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            FightSnapshot ft = frame.Fight ?? new FightSnapshot();
            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            int effectiveHp = Math.Max(1, self.Hp + Math.Max(0, ft.FlatDamageReduction) - Math.Max(0, ft.PendingPoisonDamage));

            var d6 = DiscreteDist.Uniform(1, 6);
            var atkBase = DiscreteDist.Uniform(ft.OpponentAtkMin, Math.Max(ft.OpponentAtkMin, ft.OpponentAtkMax));
            var atkDie = ft.OpponentHasMosesZeroDiceMark
                ? DiscreteDist.Fixed(0)
                : ((ft.RevealedAttackerDie >= 1 && ft.RevealedAttackerDie <= 6)
                    ? DiscreteDist.Fixed(ft.RevealedAttackerDie)
                    : d6);
            var atkTotal = DiscreteDist.Convolve(atkBase, atkDie);

            var defBase = DiscreteDist.Uniform(ft.SelfDefMin, Math.Max(ft.SelfDefMin, ft.SelfDefMax));
            var defTotal = DiscreteDist.Convolve(defBase, d6);

            CombatOutcome defendOutcome = EvaluateAttackVsDefense(atkTotal, defTotal, effectiveHp, ft.BonusDamage);
            double defendSurvive = Clamp01(1.0 - defendOutcome.KoProbability);

            // Dodge: account for Moses passive 1251201 (+1 min dodge die per stack) and 1250201 (monster die=0)!
            int minDodgeDie = self.HeroId == 125 ? Math.Min(6, 1 + Math.Max(0, self.MosesPassiveStacks)) : 1;
            double dodgeSuccess = ComputeDodgeSuccessProbability(
                ft.RevealedAttackerDie, ft.DodgeAvailable, minDodgeDie, ft.OpponentHasMosesZeroDiceMark);
            double dodgeFailSurvive = 0.0;
            double dodgeFailExpDmg = 0.0;
            for (int i = 0; i < atkTotal.Probs.Length; i++)
            {
                int dmg = Math.Max(1, atkTotal.Min + i) + Math.Max(0, ft.BonusDamage);
                dodgeFailExpDmg += atkTotal.Probs[i] * dmg;
                if (dmg < effectiveHp) dodgeFailSurvive += atkTotal.Probs[i];
            }
            double dodgeSurvive = ft.DodgeAvailable
                ? Clamp01(dodgeSuccess + (1.0 - dodgeSuccess) * dodgeFailSurvive)
                : 0.0;
            double dodgeExpDmg = ft.DodgeAvailable ? (1.0 - dodgeSuccess) * dodgeFailExpDmg : 99.0;

            double defendScore = defendSurvive * 10.0 - defendOutcome.ExpectedDamage * 0.45;
            double dodgeScore = ft.DodgeAvailable
                ? (dodgeSurvive * 10.0 - dodgeExpDmg * 0.45)
                : -99.0;

            bool guardLockDefend = !ft.DodgeAvailable || (defendSurvive >= 0.999 && defendOutcome.ExpectedDamage <= dodgeExpDmg + 0.35);
            bool guardLockDodge = ft.DodgeAvailable && ((defendSurvive <= 0.001 && dodgeSurvive > 0.01) || (dodgeSuccess >= 0.999 && defendOutcome.ExpectedDamage > 0.5));
            string markTag = ft.OpponentHasMosesZeroDiceMark ? " [破绽·怪骰归0]" : (minDodgeDie > 1 ? $" [精密闪避≥{minDodgeDie}]" : "");

            var recs = new List<ActionRecommendation>(2);
            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;
                bool isDodge = string.Equals(act.ActionType, "dodge", StringComparison.OrdinalIgnoreCase);
                if (isDodge)
                {
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = "dodge",
                        ItemId = 0,
                        Label = "闪避",
                        Score = dodgeScore,
                        GuardLocked = guardLockDodge || !ft.DodgeAvailable,
                        Reason = ft.DodgeAvailable
                            ? $"闪避率 {dodgeSuccess * 100.0:0.#}% · 总存活 {dodgeSurvive * 100.0:0.#}% · 均伤 {dodgeExpDmg:0.1}{markTag}"
                            : "本次攻击不可闪避",
                    });
                }
                else
                {
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = "defend",
                        ItemId = 0,
                        Label = "防御",
                        Score = defendScore,
                        GuardLocked = guardLockDefend,
                        Reason = $"防御存活 {defendSurvive * 100.0:0.#}% · 均伤 {defendOutcome.ExpectedDamage:0.1} · 1伤率 {defendOutcome.MinDamageProbability * 100.0:0.#}%{markTag}",
                    });
                }
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.60);
            for (int i = 0; i < recs.Count; i++)
            {
                if (i == 0)
                {
                    recs[i].Badge = recs[i].ActionType == "dodge"
                        ? (guardLockDodge ? "必点闪避" : "建议闪避")
                        : (guardLockDefend ? "稳选防御" : "建议防御");
                }
                else
                {
                    recs[i].Badge = recs[i].ActionType == "dodge" && !ft.DodgeAvailable ? "不可闪避" : "次选";
                }
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                result.Headline = result.Top1.ActionType == "dodge"
                    ? $"推荐闪避（存活 {dodgeSurvive * 100.0:0.#}% vs 防御 {defendSurvive * 100.0:0.#}%）"
                    : $"推荐防御（存活 {defendSurvive * 100.0:0.#}% · 均伤 {defendOutcome.ExpectedDamage:0.1}）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        public static AdvisorResult ScoreChallengeDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.FightChallenge,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            FightSnapshot ft = frame.Fight ?? new FightSnapshot();
            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;
            var d6 = DiscreteDist.Uniform(1, 6);

            // Exact Moses Buff 1250201 (弱点反击): opponent's ATK & DEF dice are FIXED at 0!
            var oppDie = ft.OpponentHasMosesZeroDiceMark ? DiscreteDist.Fixed(0) : d6;

            var ourAtk = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.SelfAtkMin, Math.Max(ft.SelfAtkMin, ft.SelfAtkMax)), d6);
            var oppDef = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.OpponentDefMin, Math.Max(ft.OpponentDefMin, ft.OpponentDefMax)), oppDie);
            CombatOutcome ourStrike = EvaluateAttackVsDefense(ourAtk, oppDef, Math.Max(1, ft.OpponentHp), ft.BonusDamage);

            double selfKoRisk = 0.0;
            double counterExpDmg = 0.0;
            if (ft.OpponentCanCounter)
            {
                var oppAtk = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.OpponentAtkMin, Math.Max(ft.OpponentAtkMin, ft.OpponentAtkMax)), oppDie);
                var ourDef = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.SelfDefMin, Math.Max(ft.SelfDefMin, ft.SelfDefMax)), d6);
                CombatOutcome counter = EvaluateAttackVsDefense(oppAtk, ourDef, Math.Max(1, self.Hp), 0);
                double oppSurvive = Clamp01(1.0 - ourStrike.KoProbability);
                selfKoRisk = oppSurvive * counter.KoProbability;
                counterExpDmg = oppSurvive * counter.ExpectedDamage;
            }

            // Playstyle preset calibration (CrazyHardcore mirrors 5,962-match finding: deaths=1.75 LOSS vs 0.20 WIN!)
            double aggroPreset = policy.Preset == PlaystylePreset.AggressiveCarry ? 1.25 : 1.0;
            double safetyPreset = policy.Preset == PlaystylePreset.CrazyHardcore ? 1.35
                : (policy.Preset == PlaystylePreset.AggressiveCarry ? 0.85 : (policy.Preset == PlaystylePreset.TeamSupport ? 1.18 : 1.0));

            double safetyMult = hero.HealSafetyWeight * safetyPreset * (hpRatio <= hero.HpSweetSpotRatio ? 1.18 : 0.96);
            double bossChipValue = (ft.OpponentHp >= 60 && ourStrike.ExpectedDamage >= 3.5 && selfKoRisk < 0.08)
                ? (ourStrike.ExpectedDamage * 0.22)
                : 0.0;
            double teamInterceptBonus = (policy.TeamCoopPriority && self.TeamLowHpCount > 0 && selfKoRisk < 0.15) ? 0.45 : 0.0;

            double attackEv = (ourStrike.KoProbability * 4.2 + (ourStrike.ExpectedDamage / Math.Max(1.0, ft.OpponentHp)) * 1.8 + bossChipValue)
                * hero.CombatAggression * aggroPreset
                + teamInterceptBonus
                - (selfKoRisk * 6.8 + (counterExpDmg / Math.Max(1.0, self.Hp)) * 1.7) * safetyMult;
            double skipEv = ft.CanSkipChallenge ? 0.85 : -99.0;

            bool guardAttack = !ft.CanSkipChallenge || ourStrike.KoProbability >= 0.999 || (!ft.OpponentCanCounter && ourStrike.ExpectedDamage >= 2.0);
            bool guardSkip = ft.CanSkipChallenge && selfKoRisk >= 0.50 && ourStrike.KoProbability < 0.25;
            string markTag = ft.OpponentHasMosesZeroDiceMark ? " · [破绽:怪骰归0]" : "";

            var recs = new List<ActionRecommendation>(2);
            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;
                bool isChallenge = string.Equals(act.ActionType, "challenge", StringComparison.OrdinalIgnoreCase);
                if (isChallenge)
                {
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = "challenge",
                        ItemId = ft.OpponentHeroOrMonsterId,
                        Label = "攻击!",
                        Score = attackEv,
                        GuardLocked = guardAttack,
                        Reason = $"击飞 {ourStrike.KoProbability * 100.0:0.#}% · 均伤 {ourStrike.ExpectedDamage:0.1} · 反击险 {selfKoRisk * 100.0:0.#}%{markTag}",
                    });
                }
                else
                {
                    bool canSkip = ft.CanSkipChallenge && act.Enabled;
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = "skip_challenge",
                        ItemId = 0,
                        Label = "放过",
                        Score = canSkip ? skipEv : -99.0,
                        GuardLocked = guardSkip || !canSkip,
                        Reason = !canSkip
                            ? "当前格子强制迎战，无法放过"
                            : (selfKoRisk >= 0.25
                                ? $"反击阵亡风险 {selfKoRisk * 100.0:0.#}%，建议放过保血线"
                                : $"对{ft.OpponentName}压血收益低(均伤{ourStrike.ExpectedDamage:0.1})，放过更稳"),
                    });
                }
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.75);
            for (int i = 0; i < recs.Count; i++)
            {
                if (i == 0)
                {
                    recs[i].Badge = recs[i].ActionType == "challenge"
                        ? (!ft.CanSkipChallenge ? "必须迎战" : (ourStrike.KoProbability >= 0.95 ? "必杀开打" : "推荐攻击"))
                        : (guardSkip ? "高危放过" : "建议放过");
                }
                else
                {
                    recs[i].Badge = !ft.CanSkipChallenge && recs[i].ActionType == "skip_challenge" ? "不可放过" : "备选";
                }
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                result.Headline = result.Top1.ActionType == "challenge"
                    ? $"推荐攻击 {ft.OpponentName}（均伤 {ourStrike.ExpectedDamage:0.1} · 击飞 {ourStrike.KoProbability * 100.0:0.#}%）"
                    : $"建议放过 {ft.OpponentName}（反击险 {selfKoRisk * 100.0:0.#}%）";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        public static AdvisorResult ScoreBattleCards(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.FightCard,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            FightSnapshot ft = frame.Fight ?? new FightSnapshot();
            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            var d6 = DiscreteDist.Uniform(1, 6);
            var oppDie = ft.OpponentHasMosesZeroDiceMark ? DiscreteDist.Fixed(0) : d6;

            var recs = new List<ActionRecommendation>(frame.Actions.Count);
            LegalAction finishAction = null;
            double bestMarginal = 0.0;

            if (ft.IsPlayerAttacker)
            {
                var baseAtk = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.SelfAtkMin, Math.Max(ft.SelfAtkMin, ft.SelfAtkMax)), d6);
                var oppDef = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.OpponentDefMin, Math.Max(ft.OpponentDefMin, ft.OpponentDefMax)), oppDie);
                CombatOutcome baseOut = EvaluateAttackVsDefense(baseAtk, oppDef, Math.Max(1, ft.OpponentHp), ft.BonusDamage);

                for (int i = 0; i < frame.Actions.Count; i++)
                {
                    LegalAction act = frame.Actions[i];
                    if (act == null) continue;
                    if (string.Equals(act.ActionType, "finish_cards", StringComparison.OrdinalIgnoreCase))
                    {
                        finishAction = act;
                        continue;
                    }
                    int minB = Math.Max(0, act.AuxInt1);
                    int maxB = Math.Max(minB, act.AuxInt2);
                    var bonusDist = DiscreteDist.Uniform(minB, maxB);
                    var boostedAtk = DiscreteDist.Convolve(baseAtk, bonusDist);
                    CombatOutcome boosted = EvaluateAttackVsDefense(boostedAtk, oppDef, Math.Max(1, ft.OpponentHp), ft.BonusDamage);

                    double dKo = boosted.KoProbability - baseOut.KoProbability;
                    double dDmg = boosted.ExpectedDamage - baseOut.ExpectedDamage;
                    bool playable = act.Enabled && act.Cost <= ft.ResidueCost;
                    double marginal = (dKo * 5.0 + dDmg * 0.45) * hero.CombatAggression - Math.Max(0, act.Cost) * 0.25;
                    if (!playable) marginal = -8.0;
                    if (marginal > bestMarginal) bestMarginal = marginal;

                    string name = !string.IsNullOrEmpty(act.Label) ? act.Label : ChipPriorCatalog.GetCardName(act.ItemId);
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = act.ActionType,
                        ItemId = act.ItemId,
                        Label = name,
                        Score = marginal,
                        GuardLocked = !playable,
                        Reason = playable
                            ? $"击飞率 {baseOut.KoProbability * 100.0:0.#}%→{boosted.KoProbability * 100.0:0.#}%（+{dDmg:0.1}均伤）"
                            : "费用不足或当前不可用",
                    });
                }

                if (finishAction != null)
                {
                    // If already guaranteed kill without playing cards, UXGuard recommends saving cards!
                    bool alreadyLethal = baseOut.KoProbability >= 0.995;
                    double finishScore = alreadyLethal ? 3.5 : (bestMarginal < 0.45 ? 0.90 : 0.25);
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = finishAction.Index,
                        ActionType = "finish_cards",
                        ItemId = 0,
                        Label = "直接出拳(省牌)",
                        Score = finishScore,
                        GuardLocked = alreadyLethal,
                        Reason = alreadyLethal ? "当前已稳定击飞，无需交战斗牌" : "伤害增幅有限，可保留手牌",
                    });
                }
            }
            else
            {
                // Defender battle card selection
                int effHp = Math.Max(1, self.Hp + Math.Max(0, ft.FlatDamageReduction) - Math.Max(0, ft.PendingPoisonDamage));
                var atkBase = DiscreteDist.Uniform(ft.OpponentAtkMin, Math.Max(ft.OpponentAtkMin, ft.OpponentAtkMax));
                var atkDie = ft.OpponentHasMosesZeroDiceMark
                    ? DiscreteDist.Fixed(0)
                    : ((ft.RevealedAttackerDie >= 1 && ft.RevealedAttackerDie <= 6)
                        ? DiscreteDist.Fixed(ft.RevealedAttackerDie)
                        : d6);
                var atkTotal = DiscreteDist.Convolve(atkBase, atkDie);
                var baseDef = DiscreteDist.Convolve(DiscreteDist.Uniform(ft.SelfDefMin, Math.Max(ft.SelfDefMin, ft.SelfDefMax)), d6);
                CombatOutcome baseOut = EvaluateAttackVsDefense(atkTotal, baseDef, effHp, ft.BonusDamage);

                for (int i = 0; i < frame.Actions.Count; i++)
                {
                    LegalAction act = frame.Actions[i];
                    if (act == null) continue;
                    if (string.Equals(act.ActionType, "finish_cards", StringComparison.OrdinalIgnoreCase))
                    {
                        finishAction = act;
                        continue;
                    }
                    int minB = Math.Max(0, act.AuxInt1);
                    int maxB = Math.Max(minB, act.AuxInt2);
                    var boostedDef = DiscreteDist.Convolve(baseDef, DiscreteDist.Uniform(minB, maxB));
                    CombatOutcome boosted = EvaluateAttackVsDefense(atkTotal, boostedDef, effHp, ft.BonusDamage);

                    double dSurv = (1.0 - boosted.KoProbability) - (1.0 - baseOut.KoProbability);
                    double dDmgSaved = baseOut.ExpectedDamage - boosted.ExpectedDamage;
                    bool playable = act.Enabled && act.Cost <= ft.ResidueCost;
                    double marginal = (dSurv * 8.0 + dDmgSaved * 0.65) * Math.Max(0.85, hero.DefenseReserveWeight) - Math.Max(0, act.Cost) * 0.28;
                    if (!playable) marginal = -8.0;
                    if (marginal > bestMarginal) bestMarginal = marginal;

                    string name = !string.IsNullOrEmpty(act.Label) ? act.Label : ChipPriorCatalog.GetCardName(act.ItemId);
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = act.Index,
                        ActionType = act.ActionType,
                        ItemId = act.ItemId,
                        Label = name,
                        Score = marginal,
                        GuardLocked = !playable,
                        Reason = playable
                            ? $"存活 {(1.0 - baseOut.KoProbability) * 100.0:0.#}%→{(1.0 - boosted.KoProbability) * 100.0:0.#}%（少掉{dDmgSaved:0.1}血）"
                            : "费用不足或当前不可用",
                    });
                }

                if (finishAction != null)
                {
                    bool alreadySafe = baseOut.KoProbability <= 0.001 && baseOut.MinDamageProbability >= 0.99;
                    double finishScore = alreadySafe ? 3.5 : (bestMarginal < 0.40 ? 0.85 : 0.20);
                    recs.Add(new ActionRecommendation
                    {
                        ActionIndex = finishAction.Index,
                        ActionType = "finish_cards",
                        ItemId = 0,
                        Label = "省牌直接防御",
                        Score = finishScore,
                        GuardLocked = alreadySafe,
                        Reason = alreadySafe ? "裸防已稳吃最低伤害，直接省牌" : "交牌收益不大，可留牌",
                    });
                }
            }

            ChipPriorCatalog.SoftmaxAndSort(recs, temperature: 0.65);
            for (int i = 0; i < recs.Count; i++)
            {
                if (i == 0)
                {
                    recs[i].Badge = recs[i].ActionType == "finish_cards" ? "建议省牌" : "推荐出牌";
                }
                else if (recs[i].GuardLocked)
                {
                    recs[i].Badge = "不可出";
                }
                else
                {
                    recs[i].Badge = "备选";
                }
            }

            result.Ranked = recs;
            if (result.Top1 != null)
            {
                result.Headline = result.Top1.ActionType == "finish_cards"
                    ? "建议省牌直接进入掷骰"
                    : $"推荐出 [{result.Top1.Label}]";
                result.Summary = result.Top1.Reason;
            }
            return result;
        }

        private static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);
    }
}
