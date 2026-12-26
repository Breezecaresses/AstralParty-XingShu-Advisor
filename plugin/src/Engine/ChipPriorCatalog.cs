using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    [Flags]
    public enum ChipArchetypeFlags
    {
        None = 0,
        Attack = 1 << 0,
        Defense = 1 << 1,
        Card = 1 << 2,
        Economy = 1 << 3,
        Skill = 1 << 4,
        Mark = 1 << 5,
        Move = 1 << 6,
        Support = 1 << 7,
        Building = 1 << 8,
        Curse = 1 << 9,
    }

    public readonly struct HeroPriorEntry
    {
        public readonly int HeroId;
        public readonly string Name;
        public readonly float WinRate;
        public readonly float PickRate;
        public readonly int Matches;
        public readonly int ArchetypeMask;

        public HeroPriorEntry(int heroId, string name, float winRate, float pickRate, int matches, int archetypeMask)
        {
            HeroId = heroId;
            Name = name;
            WinRate = winRate;
            PickRate = pickRate;
            Matches = matches;
            ArchetypeMask = archetypeMask;
        }
    }

    public readonly struct ChipMetaEntry
    {
        public readonly int ChipId;
        public readonly string Name;
        public readonly int Quality;
        public readonly string Tag;
        public readonly int ArchetypeMask;
        public readonly float GlobalPickRate;
        public readonly int GlobalCount;

        public ChipMetaEntry(int chipId, string name, int quality, string tag, int archetypeMask, float globalPickRate, int globalCount)
        {
            ChipId = chipId;
            Name = name;
            Quality = quality;
            Tag = tag;
            ArchetypeMask = archetypeMask;
            GlobalPickRate = globalPickRate;
            GlobalCount = globalCount;
        }
    }

    public readonly struct CardMetaEntry
    {
        public readonly int CardId;
        public readonly string Name;
        public readonly int CardType;
        public readonly int Cost;
        public readonly int Role;      // 1=AtkBattle, 2=DefBattle, 3=EffectDmg, 4=HealBuff, 5=UtilityMove, 6=Economy, 7=Building
        public readonly float BaseValue;
        public readonly int MinBonus;
        public readonly int MaxBonus;

        public CardMetaEntry(int cardId, string name, int cardType, int cost, int role, float baseValue, int minBonus, int maxBonus)
        {
            CardId = cardId;
            Name = name;
            CardType = cardType;
            Cost = cost;
            Role = role;
            BaseValue = baseValue;
            MinBonus = minBonus;
            MaxBonus = maxBonus;
        }
    }

    public readonly struct HeroChipAffinity
    {
        public readonly float PickRate;
        public readonly float Lift;
        public readonly int Count;

        public HeroChipAffinity(float pickRate, float lift, int count)
        {
            PickRate = pickRate;
            Lift = lift;
            Count = count;
        }
    }

    public static partial class ChipPriorCatalog
    {
        private static readonly Dictionary<int, HeroPriorEntry> _heroes = new Dictionary<int, HeroPriorEntry>(64);
        private static readonly Dictionary<int, ChipMetaEntry> _chips = new Dictionary<int, ChipMetaEntry>(128);
        private static readonly Dictionary<int, CardMetaEntry> _cards = new Dictionary<int, CardMetaEntry>(128);
        private static readonly Dictionary<long, HeroChipAffinity> _heroChips = new Dictionary<long, HeroChipAffinity>(512);

        static ChipPriorCatalog()
        {
            PopulateGeneratedData(_heroes, _chips, _cards, _heroChips);
        }

        public static bool TryGetHero(int heroId, out HeroPriorEntry entry) => _heroes.TryGetValue(heroId, out entry);
        public static bool TryGetChip(int chipId, out ChipMetaEntry entry) => _chips.TryGetValue(chipId, out entry);
        public static bool TryGetCard(int cardId, out CardMetaEntry entry) => _cards.TryGetValue(cardId, out entry);

        public static bool TryGetHeroChipAffinity(int heroId, int chipId, out HeroChipAffinity affinity)
        {
            long key = ((long)heroId << 32) | (uint)chipId;
            return _heroChips.TryGetValue(key, out affinity);
        }

        public static string GetHeroName(int heroId)
        {
            return _heroes.TryGetValue(heroId, out var h) && !string.IsNullOrEmpty(h.Name) ? h.Name : ("角色#" + heroId);
        }

        public static string GetChipName(int chipId)
        {
            return _chips.TryGetValue(chipId, out var c) && !string.IsNullOrEmpty(c.Name) ? c.Name : ("筹码#" + chipId);
        }

        public static string GetCardName(int cardId)
        {
            return _cards.TryGetValue(cardId, out var c) && !string.IsNullOrEmpty(c.Name) ? c.Name : ("卡牌#" + cardId);
        }

        public static AdvisorResult ScoreChipDecision(DecisionFrame frame, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var result = new AdvisorResult
            {
                Kind = DecisionKind.ChipSelect,
                EngineSource = "phase1-rules",
                FrameSignature = frame.Signature ?? "",
            };

            HeroSnapshot self = frame.Self ?? new HeroSnapshot();
            HeroTacticalProfile heroProfile = HeroTacticalCatalog.GetHero(self.HeroId);
            bool hasHero = TryGetHero(self.HeroId, out HeroPriorEntry heroMeta);
            int heroMask = hasHero ? heroMeta.ArchetypeMask : (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Card);
            bool isCrazyOrHardcore = policy.Preset == PlaystylePreset.CrazyHardcore || frame.Difficulty >= 3;

            // Aggregate owned build archetypes + detect owned chip duplicates
            var ownedSet = new HashSet<int>();
            var ownedMaskCounts = new int[10];
            if (self.OwnedChipIds != null)
            {
                for (int i = 0; i < self.OwnedChipIds.Length; i++)
                {
                    int oid = self.OwnedChipIds[i];
                    if (oid <= 0) continue;
                    ownedSet.Add(oid);
                    if (TryGetChip(oid, out var om))
                    {
                        for (int bit = 0; bit < 10; bit++)
                        {
                            if ((om.ArchetypeMask & (1 << bit)) != 0) ownedMaskCounts[bit]++;
                        }
                    }
                }
            }

            var scored = new List<ActionRecommendation>(frame.Actions.Count);
            double bestChipScore = double.NegativeInfinity;
            bool hasEmpiricalCoreOnScreen = false;
            LegalAction rerollAction = null;

            for (int i = 0; i < frame.Actions.Count; i++)
            {
                LegalAction act = frame.Actions[i];
                if (act == null) continue;
                if (string.Equals(act.ActionType, "reroll", StringComparison.OrdinalIgnoreCase))
                {
                    rerollAction = act;
                    continue;
                }

                int chipId = act.ItemId;
                bool hasMeta = TryGetChip(chipId, out ChipMetaEntry meta);
                int quality = act.Quality > 0 ? act.Quality : (hasMeta ? meta.Quality : 1);
                string chipName = !string.IsNullOrEmpty(act.Label) ? act.Label : (hasMeta ? meta.Name : ("筹码#" + chipId));
                int chipMask = hasMeta ? meta.ArchetypeMask : 0;

                // 1) Quality baseline (Blue=0.35, Purple=0.70, Gold=1.15, Red=1.45)
                double qScore = quality switch
                {
                    1 => 0.35,
                    2 => 0.70,
                    3 => 1.15,
                    >= 4 => 1.45,
                    _ => 0.30,
                };

                // 2) Global empirical pickrate from 47k+ player builds
                double globalPr = hasMeta ? meta.GlobalPickRate : 0.025;
                double globalScore = Math.Min(1.25, globalPr * 4.2);

                // 3) Hero x Chip empirical affinity (lift & hero pickrate)
                double heroScore = 0.0;
                bool hasHeroAff = TryGetHeroChipAffinity(self.HeroId, chipId, out HeroChipAffinity aff);
                if (hasHeroAff)
                {
                    heroScore = Math.Min(1.85, aff.PickRate * 3.8 + Math.Max(0.0, aff.Lift - 1.0) * 0.55);
                }
                else
                {
                    // Fallback archetype alignment with hero
                    int overlap = PopCount(chipMask & heroMask);
                    heroScore = overlap * 0.24;
                }

                // 4) Synergy with already owned chips
                double synScore = 0.0;
                int synHits = 0;
                for (int bit = 0; bit < 10; bit++)
                {
                    if ((chipMask & (1 << bit)) != 0 && ownedMaskCounts[bit] > 0)
                    {
                        synHits += ownedMaskCounts[bit];
                    }
                }
                synScore = Math.Min(0.95, synHits * 0.26);

                // 5) Hero bespoke profile bias & round tempo adjustment
                double tempoScore = 0.0;
                if ((chipMask & (int)(ChipArchetypeFlags.Card | ChipArchetypeFlags.Mark)) != 0)
                    tempoScore += (heroProfile.EffectDamageWeight - 1.0) * 0.45;
                if ((chipMask & (int)ChipArchetypeFlags.Skill) != 0)
                    tempoScore += (heroProfile.SkillPriorityWeight - 1.0) * 0.45;
                if ((chipMask & (int)ChipArchetypeFlags.Attack) != 0)
                    tempoScore += (heroProfile.CombatAggression - 1.0) * 0.40;
                if ((chipMask & (int)ChipArchetypeFlags.Defense) != 0)
                    tempoScore += (heroProfile.DefenseReserveWeight - 1.0) * 0.40;
                if ((chipMask & (int)ChipArchetypeFlags.Economy) != 0)
                    tempoScore += (heroProfile.EconomyShopWeight - 1.0) * 0.45;
                if ((chipMask & (int)ChipArchetypeFlags.Move) != 0)
                    tempoScore += (heroProfile.MoveControlWeight - 1.0) * 0.45;
                if ((chipMask & (int)ChipArchetypeFlags.Support) != 0)
                    tempoScore += (heroProfile.HealSafetyWeight - 1.0) * 0.40;

                if (frame.Round <= 4)
                {
                    if ((chipMask & (int)(ChipArchetypeFlags.Economy | ChipArchetypeFlags.Card | ChipArchetypeFlags.Skill)) != 0)
                        tempoScore += 0.25;
                }
                else if (frame.Round >= 7)
                {
                    if ((chipMask & (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Defense)) != 0)
                        tempoScore += 0.22;
                    if ((chipMask & (int)ChipArchetypeFlags.Economy) != 0)
                        tempoScore -= 0.15;
                }

                // Low HP defensive value bump calibrated by hero's own sweet-spot ratio
                if (self.MaxHp > 0 && self.Hp > 0 && (double)self.Hp / self.MaxHp <= heroProfile.HpSweetSpotRatio)
                {
                    if ((chipMask & (int)ChipArchetypeFlags.Defense) != 0) tempoScore += 0.28 * heroProfile.HealSafetyWeight;
                }

                // 6) Already-owned diminishing / duplicate guard
                double dupPenalty = ownedSet.Contains(chipId) ? -0.90 : 0.0;

                // 7) Empirical Crazy-Moses (5,962-match) refinement & Playstyle/Team-Coop adjustment
                double empiricalBonus = 0.0;
                string empiricalNote = "";
                if (self.HeroId == 125 && dupPenalty >= 0.0)
                {
                    empiricalBonus = HeroTacticalCatalog.GetCrazyMosesChipAdjustment(
                        chipId, self.OwnedChipIds, isCrazyOrHardcore, out empiricalNote, out bool isCore);
                    if (isCore) hasEmpiricalCoreOnScreen = true;
                }

                // Playstyle & Team-Coop adjustments
                double policyBonus = 0.0;
                if (policy.TeamCoopPriority && self.IsPveMode)
                {
                    if (chipId == 50041 || (chipMask & (int)ChipArchetypeFlags.Support) != 0)
                    {
                        policyBonus += policy.Preset == PlaystylePreset.TeamSupport ? 0.55 : 0.22;
                    }
                    if (self.TeamLowHpCount > 0 && (chipMask & (int)(ChipArchetypeFlags.Support | ChipArchetypeFlags.Defense)) != 0)
                    {
                        policyBonus += 0.25;
                    }
                }
                if (policy.Preset == PlaystylePreset.CrazyHardcore)
                {
                    if ((chipMask & (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Defense)) != 0) policyBonus += 0.16;
                }
                else if (policy.Preset == PlaystylePreset.AggressiveCarry)
                {
                    if ((chipMask & (int)(ChipArchetypeFlags.Attack | ChipArchetypeFlags.Card)) != 0) policyBonus += 0.24;
                }

                double total = qScore + globalScore + heroScore + synScore + tempoScore + dupPenalty + empiricalBonus + policyBonus;
                if (total > bestChipScore) bestChipScore = total;

                // Concise human-readable tactical rationale
                string reason = !string.IsNullOrEmpty(empiricalNote) && dupPenalty >= 0.0
                    ? empiricalNote
                    : BuildChipReason(hasHeroAff, aff, globalPr, synHits, quality, dupPenalty < 0, chipMask, heroMask);
                scored.Add(new ActionRecommendation
                {
                    ActionIndex = act.Index,
                    ActionType = act.ActionType,
                    ItemId = chipId,
                    Label = chipName,
                    Score = total,
                    Reason = reason,
                });
            }

            // Evaluate reroll option if player has rerolls remaining
            if (rerollAction != null && rerollAction.Enabled && self.RerollLeft > 0)
            {
                // Threshold: if best offered chip is weak (< 1.45), reroll is strongly attractive.
                // Never tell Moses (or CrazyHardcore) to throw away an empirical Tier-S core chip!
                double rerollThreshold = frame.Round >= 5 ? 1.52 : 1.32;
                if (isCrazyOrHardcore && hasEmpiricalCoreOnScreen)
                {
                    rerollThreshold -= 0.30;
                }
                double rerollScore = rerollThreshold + (self.RerollLeft >= 2 ? 0.10 : 0.0);
                if (hasEmpiricalCoreOnScreen && bestChipScore >= 1.55)
                {
                    rerollScore = Math.Min(rerollScore, bestChipScore - 0.55);
                }
                scored.Add(new ActionRecommendation
                {
                    ActionIndex = rerollAction.Index,
                    ActionType = "reroll",
                    ItemId = 0,
                    Label = "刷新筹码",
                    Score = rerollScore,
                    Reason = bestChipScore < rerollScore
                        ? $"当前三选一契合度偏低，剩余{self.RerollLeft}次刷新建议重随"
                        : "当前已有核心筹码，保留刷新留给后续关键轮",
                });
            }

            SoftmaxAndSort(scored, temperature: 0.65);

            // Assign crisp tier badges
            for (int i = 0; i < scored.Count; i++)
            {
                var r = scored[i];
                if (r.ActionType == "reroll")
                {
                    r.Badge = i == 0 ? "建议刷新" : "保留刷新";
                }
                else if (i == 0)
                {
                    r.Badge = r.Score >= 2.25 ? "T0 核心" : (r.Score >= 1.60 ? "推荐首选" : "次优可选");
                }
                else if (i == 1)
                {
                    r.Badge = r.Probability >= 0.25 ? "备选" : "一般";
                }
                else
                {
                    r.Badge = "不推荐";
                }
            }

            result.Ranked = scored;
            if (result.Top1 != null)
            {
                string heroTag = heroProfile.HeroId > 0
                    ? $"{heroProfile.Name}·{heroProfile.ArchetypeTag}"
                    : (hasHero ? heroMeta.Name : "当前角色");
                int pct = (int)Math.Round(result.Top1.Probability * 100.0);
                result.Headline = result.Top1.ActionType == "reroll"
                    ? $"[{heroProfile.Name}] 建议刷新筹码（{pct}%）"
                    : $"[{heroProfile.Name}] 首选 [{result.Top1.Label}]（{pct}%）";
                result.Summary = $"{heroTag} · {result.Top1.Reason}";
            }
            return result;
        }

        private static string BuildChipReason(
            bool hasHeroAff,
            HeroChipAffinity aff,
            double globalPr,
            int synHits,
            int quality,
            bool isDup,
            int chipMask,
            int heroMask)
        {
            if (isDup) return "已持有同类筹码，收益边际递减";
            if (hasHeroAff && aff.PickRate >= 0.16f)
            {
                return $"角色高频核心（选用率{(aff.PickRate * 100f):0.#}% · 契合度{aff.Lift:0.0}x）";
            }
            if (synHits >= 2)
            {
                return $"与已有流派高度联动（{FormatArchetypeTag(chipMask)}协同）";
            }
            if (globalPr >= 0.15)
            {
                return $"全服泛用强卡（选用率{(globalPr * 100.0):0.#}%）";
            }
            if (quality >= 3)
            {
                return $"高品质{FormatArchetypeTag(chipMask)}增益，综合强度靠前";
            }
            if ((chipMask & heroMask) != 0)
            {
                return $"契合角色{FormatArchetypeTag(chipMask & heroMask)}定位";
            }
            return $"常规{FormatArchetypeTag(chipMask)}过渡选择";
        }

        public static string FormatArchetypeTag(int mask)
        {
            if ((mask & (int)ChipArchetypeFlags.Card) != 0) return "效果牌";
            if ((mask & (int)ChipArchetypeFlags.Mark) != 0) return "标记";
            if ((mask & (int)ChipArchetypeFlags.Skill) != 0) return "技能冷却";
            if ((mask & (int)ChipArchetypeFlags.Attack) != 0) return "输出";
            if ((mask & (int)ChipArchetypeFlags.Defense) != 0) return "生存";
            if ((mask & (int)ChipArchetypeFlags.Economy) != 0) return "经济";
            if ((mask & (int)ChipArchetypeFlags.Support) != 0) return "辅助";
            if ((mask & (int)ChipArchetypeFlags.Move) != 0) return "机动";
            if ((mask & (int)ChipArchetypeFlags.Building) != 0) return "建筑";
            return "泛用";
        }

        public static int PopCount(int v)
        {
            int c = 0;
            uint u = (uint)v;
            while (u != 0) { c += (int)(u & 1u); u >>= 1; }
            return c;
        }

        public static void SoftmaxAndSort(List<ActionRecommendation> items, double temperature)
        {
            if (items == null || items.Count == 0) return;
            items.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.ActionIndex.CompareTo(b.ActionIndex);
            });

            double temp = temperature > 0.05 ? temperature : 0.5;
            double maxScore = items[0].Score;
            double sum = 0.0;
            for (int i = 0; i < items.Count; i++)
            {
                double e = Math.Exp(Math.Max(-20.0, Math.Min(20.0, (items[i].Score - maxScore) / temp)));
                items[i].Probability = e;
                sum += e;
            }
            if (sum > 0.0)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    items[i].Probability /= sum;
                }
            }
        }
    }
}
