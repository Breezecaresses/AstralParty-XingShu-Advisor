using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    /// <summary>
    /// Unified decision evaluator:
    ///   - Always produces an instant (<0.2ms) Phase 1 deterministic recommendation.
    ///   - When a Phase 2 ONNX sidecar result is available for the exact same FrameSignature,
    ///     merges neural rankings with deterministic UXGuard safety locks so neural models
    ///     never violate exact combat arithmetic (e.g., 100% lethal, impossible dodge, unaffordable item).
    /// </summary>
    public static class TacticalEngine
    {
        public static AdvisorResult Evaluate(
            DecisionFrame frame,
            AdvisorResult phase2Candidate = null,
            TacticalPolicyOptions policy = null)
        {
            if (frame == null || frame.Kind == DecisionKind.None || frame.Actions == null || frame.Actions.Count == 0)
            {
                return new AdvisorResult { Kind = DecisionKind.None };
            }

            policy = policy ?? TacticalPolicyOptions.Default;
            AdvisorResult p1 = EvaluatePhase1(frame, policy);

            if (phase2Candidate == null || phase2Candidate.Ranked == null || phase2Candidate.Ranked.Count == 0)
            {
                return p1;
            }

            return FuseWithUxGuard(frame, p1, phase2Candidate);
        }

        public static AdvisorResult EvaluatePhase1(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            switch (frame.Kind)
            {
                case DecisionKind.ChipSelect:
                    return ChipPriorCatalog.ScoreChipDecision(frame, policy);
                case DecisionKind.ShopBuy:
                    return ShopScorer.ScoreShopDecision(frame, policy);
                case DecisionKind.FightDefendDodge:
                    return CombatAdvisorMath.ScoreDefendDodge(frame, policy);
                case DecisionKind.FightChallenge:
                    return CombatAdvisorMath.ScoreChallengeDecision(frame, policy);
                case DecisionKind.FightCard:
                    return CombatAdvisorMath.ScoreBattleCards(frame, policy);
                case DecisionKind.MoveDice:
                    return MoveRouteScorer.ScoreMoveDiceDecision(frame, policy);
                case DecisionKind.ForkRoute:
                    return MoveRouteScorer.ScoreForkRouteDecision(frame, policy);
                case DecisionKind.TargetSelect:
                    return TargetSelectScorer.ScoreTargetDecision(frame, policy);
                case DecisionKind.FillingStation:
                    return MoveRouteScorer.ScoreFillingStationDecision(frame, policy);
                default:
                    return new AdvisorResult { Kind = frame.Kind, FrameSignature = frame.Signature ?? "" };
            }
        }

        /// <summary>
        /// Astral Party UXGuard: if Phase 1 exact math marks Top-1 as GuardLocked (e.g. defend is 100% lethal
        /// so must dodge, or already 100% lethal so save battle cards, or item unaffordable), enforce it over
        /// Phase 2 neural logits while preserving Phase 2's probability ordering on unconstrained choices.
        /// </summary>
        public static AdvisorResult FuseWithUxGuard(DecisionFrame frame, AdvisorResult p1, AdvisorResult p2)
        {
            // Rule 1: Combat exact arithmetic & Star-Up station locks ALWAYS override neural output
            bool p1TopLocked = p1?.Top1 != null && p1.Top1.GuardLocked &&
                (frame.Kind == DecisionKind.FightDefendDodge
                 || frame.Kind == DecisionKind.FightChallenge
                 || frame.Kind == DecisionKind.FightCard
                 || frame.Kind == DecisionKind.FillingStation);

            if (p1TopLocked)
            {
                p1.EngineSource = "phase2-onnx+uxguard";
                p1.LatencyMs = p2.LatencyMs;
                p1.Headline = "[UXGuard] " + p1.Headline;
                return p1;
            }

            // Rule 2: Mask any disabled / unaffordable actions in Phase 2 output
            var disabledIndices = new HashSet<int>();
            for (int i = 0; i < frame.Actions.Count; i++)
            {
                var a = frame.Actions[i];
                if (a != null && !a.Enabled) disabledIndices.Add(a.Index);
            }
            if (p1?.Ranked != null)
            {
                for (int i = 0; i < p1.Ranked.Count; i++)
                {
                    if (p1.Ranked[i].GuardLocked && p1.Ranked[i].Score <= -4.0)
                    {
                        disabledIndices.Add(p1.Ranked[i].ActionIndex);
                    }
                }
            }

            var merged = new AdvisorResult
            {
                Kind = frame.Kind,
                EngineSource = string.IsNullOrEmpty(p2.EngineSource) ? "phase2-onnx" : p2.EngineSource,
                LatencyMs = p2.LatencyMs,
                FrameSignature = frame.Signature ?? "",
                Headline = p2.Headline,
                Summary = p2.Summary,
            };

            var p1ByIndex = new Dictionary<int, ActionRecommendation>();
            if (p1?.Ranked != null)
            {
                for (int i = 0; i < p1.Ranked.Count; i++) p1ByIndex[p1.Ranked[i].ActionIndex] = p1.Ranked[i];
            }

            for (int i = 0; i < p2.Ranked.Count; i++)
            {
                var r = p2.Ranked[i];
                bool masked = disabledIndices.Contains(r.ActionIndex);
                p1ByIndex.TryGetValue(r.ActionIndex, out var p1Match);

                merged.Ranked.Add(new ActionRecommendation
                {
                    ActionIndex = r.ActionIndex,
                    ActionType = !string.IsNullOrEmpty(r.ActionType) ? r.ActionType : (p1Match?.ActionType ?? ""),
                    ItemId = r.ItemId != 0 ? r.ItemId : (p1Match?.ItemId ?? 0),
                    Label = !string.IsNullOrEmpty(r.Label) ? r.Label : (p1Match?.Label ?? ""),
                    Score = masked ? -10.0 : r.Score,
                    Probability = masked ? 0.0 : r.Probability,
                    Badge = masked ? "不可选" : (string.IsNullOrEmpty(r.Badge) ? (p1Match?.Badge ?? "") : r.Badge),
                    Reason = !string.IsNullOrEmpty(r.Reason) ? r.Reason : (p1Match?.Reason ?? ""),
                    GuardLocked = masked || r.GuardLocked,
                });
            }

            if (disabledIndices.Count > 0)
            {
                ChipPriorCatalog.SoftmaxAndSort(merged.Ranked, temperature: 0.65);
                merged.EngineSource = "phase2-onnx+uxguard";
            }

            if (string.IsNullOrEmpty(merged.Headline) && merged.Top1 != null)
            {
                int pct = (int)Math.Round(merged.Top1.Probability * 100.0);
                merged.Headline = $"ONNX 首选 [{merged.Top1.Label}]（{pct}%）";
                merged.Summary = merged.Top1.Reason;
            }

            return merged;
        }
    }
}
