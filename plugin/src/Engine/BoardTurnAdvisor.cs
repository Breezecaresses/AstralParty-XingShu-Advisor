using System;
using System.Collections.Generic;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Engine
{
    public sealed class BoardMonsterInfo
    {
        public int MonsterConfigId;
        public string Name = "";
        public int Hp;
        public int MaxHp;
        public int Atk;
        public int Def;
        public bool CanCounter = true;
        public int DistanceSteps = 99;
        public int LandId = -1;
        public int MonsterTier; // 0=Normal, 1=Boss, 2=Elite
        public bool HasSelfMark;          // Already marked by self's debuff (e.g. Moses 1250201 / Haiqing 1140101)
        public bool ThreatensLowHpAlly;   // Within 4 tiles of a <=50% HP teammate
    }

    public sealed class BoardHandCardInfo
    {
        public int SlotIndex;
        public int CardGuid;
        public int CardId;
        public string Name = "";
        public int CardType; // 1=AttackBattle, 2=DefendBattle, 3=Effect, 4=Counter, 8=Curse, 9=Building
        public int Cost;
        public int Role;
        public float BaseValue;
        public bool IsPlayableNow;
    }

    public sealed class BoardDicePreview
    {
        public int DiceFace;       // 1..6
        public int EffectiveSteps; // max(1, DiceFace + ExtraMovePoint)
        public int BestLandId = -1;
        public string TileLabel = "";
        public string ShortTag = "";
        public int Flags;
        public float MonsterHp;
        public float MonsterAtk;
        public float LookaheadUtility;
    }

    public sealed class BoardTeammateInfo
    {
        public int HeroId;
        public string HeroName = "";
        public int Hp;
        public int MaxHp;
        public int Atk;
        public int Gold;
        public int Level; // PVP Stars/Level
        public int HandCount;
        public bool IsAlive;
    }

    public sealed class BoardTurnSnapshot
    {
        public int Round;
        public int ModeId;
        public int Difficulty;
        public bool IsPveMode = true;
        public bool IsMyTurn;
        public bool CanMoveNow;
        public bool CanUseSkillNow;
        public bool CanPlayAnyCardNow = true;
        public string ActiveActorName = "";
        public string Signature = "";
        public HeroSnapshot Self = new HeroSnapshot();
        public List<BoardHandCardInfo> HandCards = new List<BoardHandCardInfo>(10);
        public List<BoardMonsterInfo> Monsters = new List<BoardMonsterInfo>(12);
        public List<BoardDicePreview> DicePreviews = new List<BoardDicePreview>(6);
        public List<BoardTeammateInfo> Teammates = new List<BoardTeammateInfo>(4);
    }

    public sealed class CopilotStepAdvice
    {
        public int Priority;
        public string Kind = "";
        public string Badge = "";
        public string Title = "";
        public string Detail = "";
        public string NativeTargetKey = ""; // "guid:<guid>", "card:<slot>", "skill", "move"
        public double Score;
        public double Probability;          // 0..1 calibrated softmax probability
        public bool IsAlert;
    }

    public sealed class HandCardAdvice
    {
        public int CardGuid;
        public int SlotIndex;
        public int CardId;
        public string Name = "";
        public double Score;
        public double Probability;
        public string Badge = "";
        public string Reason = "";
        public bool IsRecommended;
    }

    public sealed class DiceCellSummary
    {
        public int DiceFace;
        public int EffectiveSteps;
        public string ShortTag = "";
        public string TileLabel = "";
        public double Utility;
        public bool IsBest;
        public bool IsDanger;
    }

    public sealed class MonsterThreatRow
    {
        public string Name = "";
        public int Hp;
        public int MaxHp;
        public int Atk;
        public int Def;
        public int DistanceSteps;
        public bool CanCounter;
        public double KillProb;
        public double CounterKoRisk;
        public string Tag = "";
        public bool IsDanger;
        public bool HasSelfMark;
        public bool ThreatensLowHpAlly;
        public int MonsterTier;
    }

    public sealed class BoardTurnPlan
    {
        public string HeroTag = "";          // e.g. "南希露 · 远程狙击"
        public string PhaseLabel = "";
        public string Headline = "";
        public string CompactTicker = "";
        public string HandComposition = "";
        public string BuildSummary = "";
        public string TeamSummary = "";
        public string Signature = "";
        public MatchWinRateReport WinRate;
        public List<CopilotStepAdvice> Steps = new List<CopilotStepAdvice>(4);
        public List<HandCardAdvice> PlayableCardAdvices = new List<HandCardAdvice>(6);
        public List<DiceCellSummary> DiceRadar = new List<DiceCellSummary>(6);
        public List<MonsterThreatRow> MonsterRadar = new List<MonsterThreatRow>(8);
    }

    /// <summary>
    /// Hero-aware main-board tactical copilot engine.
    /// Uses each hero's dedicated <see cref="HeroTacticalProfile"/> coefficients and exact
    /// <see cref="CardTacticalSpec"/> semantics (never misclassifying self-buffs like 王之力
    /// or traps like 路障 as direct-damage spells!), outputs calibrated probabilities for
    /// turn steps AND individual playable hand cards for pixel-accurate card box-framing.
    /// </summary>
    public static class BoardTurnAdvisor
    {
        public static BoardTurnPlan Evaluate(BoardTurnSnapshot snap, TacticalPolicyOptions policy = null)
        {
            policy = policy ?? TacticalPolicyOptions.Default;
            var plan = new BoardTurnPlan
            {
                Signature = snap?.Signature ?? "",
            };
            if (snap == null) return plan;

            HeroSnapshot self = snap.Self ?? new HeroSnapshot();
            HeroTacticalProfile hero = HeroTacticalCatalog.GetHero(self.HeroId);
            string heroName = !string.IsNullOrEmpty(hero.Name) && hero.HeroId > 0
                ? hero.Name
                : (string.IsNullOrEmpty(self.HeroName) ? "当前角色" : self.HeroName);
            plan.HeroTag = $"{heroName} · {hero.ArchetypeTag}";
            plan.WinRate = MatchWinRateEstimator.Evaluate(snap);

            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;
            int starCost = HeroTacticalCatalog.ResolveEffectiveStarCost(self);
            bool canStarUpNow = policy.PrioritizeStarUp && self.Level < 3 && starCost > 0 && self.Gold >= starCost;

            // 1. Hand composition summary (with exact play count 出牌 0/1 & Star-Up readiness!)
            int atkCnt = 0, defCnt = 0, effCnt = 0;
            for (int i = 0; i < snap.HandCards.Count; i++)
            {
                var c = snap.HandCards[i];
                if (c.CardType == 1 || c.Role == 1) atkCnt++;
                else if (c.CardType == 2 || c.Role == 2) defCnt++;
                else effCnt++;
            }
            string playQuota = self.CardMaxUseCount > 0 ? $" · 出{self.CardUseTimes}/{self.CardMaxUseCount}" : "";
            string starNote = canStarUpNow ? $" · ★可升{self.Level + 1}★" : (self.Level < 3 && starCost > 0 ? $" · {self.Level}★({self.Gold}/{starCost})" : $" · {self.Level}★");
            plan.HandComposition = $"牌{self.HandCount}/{self.HandLimit}(攻{atkCnt}守{defCnt}效{effCnt}) · 币{self.Gold}{starNote}{playQuota}";
            plan.BuildSummary = SummarizeBuild(self, hero);

            // 2. Exact 1d6 Monster Threat & Kill-Rate Radar
            var d6 = CombatAdvisorMath.DiscreteDist.Uniform(1, 6);
            var ourAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Atk)), d6);
            var ourDefDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Def)), d6);

            MonsterThreatRow nearestMonster = null;
            MonsterThreatRow killableNearby = null;
            MonsterThreatRow highThreatNearby = null;
            MonsterThreatRow remoteSafeTarget = null;

            for (int i = 0; i < snap.Monsters.Count; i++)
            {
                var m = snap.Monsters[i];
                if (m == null || m.Hp <= 0) continue;

                var mDie = (self.HeroId == 125 && m.HasSelfMark) ? CombatAdvisorMath.DiscreteDist.Fixed(0) : d6;
                var mDefDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, m.Def)), mDie);
                var strike = CombatAdvisorMath.EvaluateAttackVsDefense(ourAtkDist, mDefDist, m.Hp, 0);

                double counterKo = 0.0;
                if (m.CanCounter)
                {
                    var mAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, m.Atk)), mDie);
                    var counter = CombatAdvisorMath.EvaluateAttackVsDefense(mAtkDist, ourDefDist, Math.Max(1, self.Hp), 0);
                    counterKo = (1.0 - strike.KoProbability) * counter.KoProbability;
                }

                bool danger = counterKo >= 0.30 || (m.DistanceSteps <= 5 && m.Atk >= self.Def + 3 && hpRatio <= hero.HpSweetSpotRatio && !(self.HeroId == 125 && m.HasSelfMark));
                string tag = m.HasSelfMark && self.HeroId == 125
                    ? "已破绽"
                    : (strike.KoProbability >= 0.70
                        ? "可斩杀"
                        : (danger ? "高危" : (strike.KoProbability >= 0.25 ? "可压血" : "平稳")));

                var row = new MonsterThreatRow
                {
                    Name = string.IsNullOrEmpty(m.Name) ? "怪物" : m.Name,
                    Hp = m.Hp,
                    MaxHp = Math.Max(m.Hp, m.MaxHp),
                    Atk = m.Atk,
                    Def = m.Def,
                    DistanceSteps = m.DistanceSteps,
                    CanCounter = m.CanCounter,
                    KillProb = strike.KoProbability,
                    CounterKoRisk = counterKo,
                    Tag = tag,
                    IsDanger = danger,
                    HasSelfMark = m.HasSelfMark,
                    ThreatensLowHpAlly = m.ThreatensLowHpAlly,
                    MonsterTier = m.MonsterTier,
                };
                plan.MonsterRadar.Add(row);
            }

            plan.MonsterRadar.Sort((a, b) =>
            {
                int cmp = a.DistanceSteps.CompareTo(b.DistanceSteps);
                return cmp != 0 ? cmp : b.CounterKoRisk.CompareTo(a.CounterKoRisk);
            });

            if (plan.MonsterRadar.Count > 0) nearestMonster = plan.MonsterRadar[0];
            for (int i = 0; i < plan.MonsterRadar.Count; i++)
            {
                var r = plan.MonsterRadar[i];
                if (killableNearby == null && r.DistanceSteps <= 7 && r.KillProb >= 0.50) killableNearby = r;
                if (highThreatNearby == null && r.DistanceSteps <= 7 && r.IsDanger) highThreatNearby = r;
                if (r.DistanceSteps > 2 && (remoteSafeTarget == null || r.Def < remoteSafeTarget.Def || (r.Def == remoteSafeTarget.Def && r.Hp < remoteSafeTarget.Hp)))
                {
                    remoteSafeTarget = r;
                }
            }

            // 3. 1..6 Dice Landing Expectimax Radar (using hero-specific + Star-Up MoveRouteScorer!)
            double bestDiceScore = double.NegativeInfinity;
            int bestDiceIdx = -1;
            int dangerDiceCount = 0;
            bool starTileInDiceRange = false;
            for (int i = 0; i < snap.DicePreviews.Count; i++)
            {
                var dp = snap.DicePreviews[i];
                double util = MoveRouteScorer.EvaluateTileUtility(
                    dp.TileLabel, dp.Flags, dp.MonsterHp, dp.MonsterAtk, self, snap.Round, out _, dp.DiceFace, policy)
                    + dp.LookaheadUtility * 0.25;
                bool isDanger = util <= -0.60 || ((dp.Flags & MoveRouteScorer.FlagHasHazard) != 0);
                if (isDanger) dangerDiceCount++;
                string shortTag = ToShortTag(dp.TileLabel, dp.Flags, canStarUpNow);
                if (shortTag == "星") starTileInDiceRange = true;
                var cell = new DiceCellSummary
                {
                    DiceFace = dp.DiceFace,
                    EffectiveSteps = dp.EffectiveSteps,
                    ShortTag = string.IsNullOrEmpty(dp.ShortTag) ? shortTag : dp.ShortTag,
                    TileLabel = dp.TileLabel,
                    Utility = util,
                    IsDanger = isDanger,
                };
                plan.DiceRadar.Add(cell);
                if (util > bestDiceScore)
                {
                    bestDiceScore = util;
                    bestDiceIdx = i;
                }
            }
            if (bestDiceIdx >= 0 && bestDiceIdx < plan.DiceRadar.Count)
            {
                plan.DiceRadar[bestDiceIdx].IsBest = true;
            }

            // 4. Teammate status summary + Team Star-Up ATM coop hint
            int lowHpAllies = 0, aliveAllies = 0;
            BoardTeammateInfo lowestAlly = null;
            double lowestAllyRatio = 2.0;
            for (int i = 0; i < snap.Teammates.Count; i++)
            {
                var tm = snap.Teammates[i];
                if (!tm.IsAlive) continue;
                aliveAllies++;
                double r = (double)tm.Hp / Math.Max(1, tm.MaxHp);
                if (r <= 0.50) lowHpAllies++;
                if (r < lowestAllyRatio) { lowestAllyRatio = r; lowestAlly = tm; }
            }
            bool canTransferToTeam = policy.TeamCoopPriority && snap.IsPveMode && self.TeamStarShortfallCount > 0
                && (self.Level >= 3 || (starCost > 0 && self.Gold >= starCost + 8));
            string atmTeamNote = canTransferToTeam ? " · 余币可转账助队友升星" : "";
            plan.TeamSummary = snap.Teammates.Count > 0
                ? (lowHpAllies > 0
                    ? $"队友存活 {aliveAllies}/{snap.Teammates.Count} · {lowHpAllies}人残血需援{atmTeamNote}"
                    : $"队友状态良好({aliveAllies}/{snap.Teammates.Count}存活){atmTeamNote}")
                : "单人 / 局势正常";

            // 5. Build Hero-Specific Action Queue + Per-Card Recommendations
            var candidates = new List<CopilotStepAdvice>(6);
            bool activeTurn = snap.IsMyTurn || snap.CanMoveNow || snap.CanUseSkillNow;
            plan.PhaseLabel = activeTurn ? "我的回合" : (string.IsNullOrEmpty(snap.ActiveActorName) ? "等待回合" : $"观战·{snap.ActiveActorName}");

            if (activeTurn)
            {
                // A) Score ONLY genuinely usable effect cards (strictly obeying server UsableCards + play-count quota!)
                if (snap.CanPlayAnyCardNow)
                {
                    EvaluatePlayableHandCards(
                        snap, self, hero, policy, hpRatio, canStarUpNow, starTileInDiceRange,
                        nearestMonster, remoteSafeTarget, lowestAlly, lowestAllyRatio,
                        bestDiceScore, bestDiceIdx, dangerDiceCount, plan.DiceRadar,
                        plan.PlayableCardAdvices);
                }

                if (plan.PlayableCardAdvices.Count > 0 && plan.PlayableCardAdvices[0].IsRecommended)
                {
                    var topCard = plan.PlayableCardAdvices[0];
                    string targetKey = topCard.CardGuid > 0 ? ("guid:" + topCard.CardGuid) : ("card:" + topCard.SlotIndex);
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "effect_card",
                        Badge = topCard.Badge,
                        Title = $"出牌 [{topCard.Name}]",
                        Detail = topCard.Reason,
                        NativeTargetKey = targetKey,
                        Score = topCard.Score,
                    });
                }

                // B) Hero-Specific Active Skill Timing & Target Preview (with Already-Marked Skip!)
                if (snap.CanUseSkillNow && self.SkillCd <= 0)
                {
                    double skillScore = EvaluateHeroSkillTiming(
                        hero, self, policy, hpRatio,
                        plan.MonsterRadar, nearestMonster, remoteSafeTarget, highThreatNearby, lowestAlly, lowestAllyRatio,
                        plan.PlayableCardAdvices,
                        out string skillDetail, out string skillBadge);

                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "skill",
                        Badge = skillBadge,
                        Title = $"技能 [{hero.SkillName}]",
                        Detail = skillDetail,
                        NativeTargetKey = "skill",
                        Score = skillScore,
                    });
                }

                // C) Roll & Move step (with Star-Up priority highlight!)
                if (snap.CanMoveNow)
                {
                    string moveDetail;
                    double moveBoost = 0.0;
                    string moveBadge = candidates.Count == 0 ? "推荐行动" : "掷骰移动";
                    if (bestDiceIdx >= 0)
                    {
                        var bestCell = plan.DiceRadar[bestDiceIdx];
                        string stepStr = bestCell.EffectiveSteps != bestCell.DiceFace
                            ? $"{bestCell.DiceFace}点({bestCell.EffectiveSteps}步)"
                            : $"{bestCell.DiceFace}点";
                        if (canStarUpNow && bestCell.ShortTag == "星")
                        {
                            moveBadge = "冲星移动";
                            moveBoost = 0.85;
                            moveDetail = $"钱已够升{self.Level + 1}★！{stepStr}直达{bestCell.TileLabel}升星";
                        }
                        else
                        {
                            moveDetail = $"最优 {stepStr}→{bestCell.TileLabel}"
                                + (dangerDiceCount > 0 ? $" · 注意{dangerDiceCount}个高危落点" : " · 前方路线安全");
                            if (bestCell.Utility >= 1.8) moveBoost = 0.35;
                        }
                    }
                    else
                    {
                        moveDetail = canStarUpNow ? $"钱已够升{self.Level + 1}★，掷骰推进找保障点" : "点击移动掷骰推进回合";
                    }

                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "move",
                        Badge = moveBadge,
                        Title = canStarUpNow ? $"掷骰推进(冲{self.Level + 1}★)" : "掷骰移动推进回合",
                        Detail = moveDetail,
                        NativeTargetKey = "move",
                        Score = (2.15 + moveBoost) * Math.Max(0.95, hero.MoveControlWeight * 0.92),
                    });
                }

                // D) High-threat warning if dangerous monster nearby
                if (highThreatNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "danger",
                        Badge = "高危预警",
                        Title = $"警惕 {highThreatNearby.Name}({highThreatNearby.DistanceSteps}格·{highThreatNearby.Hp}血)",
                        Detail = defCnt == 0
                            ? $"缺防御牌！反击险 {highThreatNearby.CounterKoRisk * 100.0:0.#}%，避免贴脸"
                            : $"手握 {defCnt} 张防御牌，注意留费防反击",
                        Score = 2.35 * hero.HealSafetyWeight,
                        IsAlert = true,
                    });
                }
            }
            else
            {
                if (highThreatNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "danger",
                        Badge = "防御预案",
                        Title = $"近距高危: {highThreatNearby.Name}({highThreatNearby.DistanceSteps}格)",
                        Detail = defCnt > 0
                            ? $"已备 {defCnt} 张防御牌 · 血量 {self.Hp}/{self.MaxHp}"
                            : $"当前无防御牌，遇袭优先看闪避（血{self.Hp}/{self.MaxHp}）",
                        Score = 2.9,
                        IsAlert = true,
                    });
                }
                else if (killableNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "effect_card",
                        Badge = "下轮机会",
                        Title = $"下回合可斩 {killableNearby.Name}（{killableNearby.KillProb * 100.0:0.#}%）",
                        Detail = $"距离 {killableNearby.DistanceSteps} 格 · 怪 {killableNearby.Hp} 血 · 我方攻 {self.Atk}",
                        Score = 2.4,
                    });
                }

                candidates.Add(new CopilotStepAdvice
                {
                    Kind = "defense_prep",
                    Badge = "局势蓄力",
                    Title = $"R{Math.Max(1, snap.Round)} · {heroName} [{hero.ArchetypeTag}]",
                    Detail = plan.HandComposition + (self.SkillCd == 0 ? " · 技能就绪" : $" · 技能CD {self.SkillCd}"),
                    Score = 1.6,
                });
            }

            // Sort & compute calibrated softmax probabilities for Turn Action Queue!
            NormalizeSteps(candidates, temperature: 0.72);
            int keep = Math.Min(3, candidates.Count);
            for (int i = 0; i < keep; i++)
            {
                candidates[i].Priority = i + 1;
                plan.Steps.Add(candidates[i]);
            }

            if (plan.Steps.Count > 0)
            {
                var top = plan.Steps[0];
                int pct = (int)Math.Round(top.Probability * 100.0);
                plan.Headline = $"{top.Badge}: {top.Title} ({pct}%)";
                plan.CompactTicker = $"{heroName} · {top.Title} {pct}%";
            }
            else
            {
                plan.Headline = $"{plan.PhaseLabel} · 实时监控中";
                plan.CompactTicker = $"{heroName} · R{Math.Max(1, snap.Round)}";
            }

            return plan;
        }

        private static void EvaluatePlayableHandCards(
            BoardTurnSnapshot snap,
            HeroSnapshot self,
            HeroTacticalProfile hero,
            TacticalPolicyOptions policy,
            double hpRatio,
            bool canStarUpNow,
            bool starTileInDiceRange,
            MonsterThreatRow nearestMonster,
            MonsterThreatRow remoteSafeTarget,
            BoardTeammateInfo lowestAlly,
            double lowestAllyRatio,
            double bestDiceScore,
            int bestDiceIdx,
            int dangerDiceCount,
            List<DiceCellSummary> diceRadar,
            List<HandCardAdvice> outList)
        {
            outList.Clear();

            for (int i = 0; i < snap.HandCards.Count; i++)
            {
                var card = snap.HandCards[i];
                if (card == null || !card.IsPlayableNow) continue;
                var spec = HeroTacticalCatalog.GetCardSpec(card.CardId, card.CardType, card.Role);
                if (spec.Role == CardSemanticRole.AttackBattle
                    || spec.Role == CardSemanticRole.DefendBattle
                    || spec.Role == CardSemanticRole.CounterReaction)
                {
                    continue;
                }

                double score = 0.6;
                string reason = "可用效果牌";
                string badge = "可出牌";

                switch (spec.Role)
                {
                    case CardSemanticRole.CurseHotPotato:
                        score = 4.20;
                        badge = "必须甩出";
                        reason = "回合末留手会扣血/受惩罚，务必优先打出";
                        break;

                    case CardSemanticRole.SelfAtkBuffHpCost:
                        // e.g. 王之力 (-4HP, +5ATK for 3 turns)
                        int remainHp = self.Hp - spec.SelfHpCost;
                        if (remainHp <= 1)
                        {
                            score = 0.25;
                            badge = "血量不足";
                            reason = $"需耗{spec.SelfHpCost}血（剩{remainHp}血太危险），暂勿使用";
                        }
                        else if (hero.TargetPolicy == SkillTargetPolicy.RemoteNoCounterRangeGt2 && snap.CanUseSkillNow && remoteSafeTarget != null)
                        {
                            score = 3.65 * hero.SelfAtkBuffWeight;
                            badge = "先手爆发";
                            reason = $"耗{spec.SelfHpCost}血换+{spec.AtkGain}攻，配合[{hero.SkillName}]远程无反击打{remoteSafeTarget.Name}极强";
                        }
                        else if (hero.HeroId == 106) // 帕帕拉控半血被动!
                        {
                            score = 3.50 * hero.SelfAtkBuffWeight;
                            badge = "控血核心";
                            reason = $"耗{spec.SelfHpCost}血主动触发帕帕拉半血加攻并叠+{spec.AtkGain}攻";
                        }
                        else if (remainHp >= 4 && (nearestMonster != null && nearestMonster.DistanceSteps <= 7))
                        {
                            score = 2.45 * hero.SelfAtkBuffWeight;
                            badge = "增伤爆发";
                            reason = $"耗{spec.SelfHpCost}血换+{spec.AtkGain}攻(剩{remainHp}血安全)，备战附近{nearestMonster.Name}";
                        }
                        else
                        {
                            score = 1.35 * hero.SelfAtkBuffWeight;
                            badge = "按需增伤";
                            reason = $"耗{spec.SelfHpCost}血换+{spec.AtkGain}攻，建议等开技能/贴近目标前交";
                        }
                        break;

                    case CardSemanticRole.DirectDamageMonster:
                        MonsterThreatRow inRangeTarget = null;
                        for (int m = 0; m < snap.Monsters.Count; m++)
                        {
                            var mon = snap.Monsters[m];
                            if (mon.Hp > 0 && (spec.Range <= 0 || mon.DistanceSteps <= spec.Range))
                            {
                                if (inRangeTarget == null || mon.Hp < inRangeTarget.Hp)
                                {
                                    inRangeTarget = new MonsterThreatRow { Name = mon.Name, Hp = mon.Hp, DistanceSteps = mon.DistanceSteps };
                                }
                            }
                        }
                        if (inRangeTarget != null)
                        {
                            bool kills = spec.BaseDamage >= inRangeTarget.Hp;
                            score = (kills ? 3.80 : 2.75) * hero.EffectDamageWeight;
                            badge = kills ? "必杀直伤" : "优先直伤";
                            reason = kills
                                ? $"射程内可直杀 {inRangeTarget.Name}({inRangeTarget.DistanceSteps}格·{inRangeTarget.Hp}血)"
                                : $"射程内命中 {inRangeTarget.Name}({inRangeTarget.DistanceSteps}格·{inRangeTarget.Hp}血) 造{spec.BaseDamage}伤";
                        }
                        else
                        {
                            score = 0.70;
                            badge = "暂缺目标";
                            reason = $"射程{spec.Range}格内暂无怪物，先移动接近再出";
                        }
                        break;

                    case CardSemanticRole.RemoteDiceMove:
                        if (canStarUpNow && starTileInDiceRange)
                        {
                            score = 4.35 * hero.MoveControlWeight;
                            badge = "控点升星";
                            reason = $"钱已够升{self.Level + 1}★！出控点卡直达保障点立即升星";
                        }
                        else
                        {
                            bool worthCtrl = bestDiceScore >= 1.50 || dangerDiceCount >= 2 || hero.MoveControlWeight >= 1.45;
                            score = (worthCtrl ? 3.05 : 1.50) * hero.MoveControlWeight;
                            badge = worthCtrl ? "控格神卡" : "留作控点";
                            reason = (worthCtrl && bestDiceIdx >= 0 && bestDiceIdx < diceRadar.Count)
                                ? $"精准控点直达 {diceRadar[bestDiceIdx].TileLabel}（{hero.Name}机动系数×{hero.MoveControlWeight:0.0}）"
                                : "当前普通掷骰风险较低，遥控牌可留作关键控格";
                        }
                        break;

                    case CardSemanticRole.HealSustain:
                        bool needHeal = hpRatio <= hero.HpSweetSpotRatio || (lowestAlly != null && lowestAllyRatio <= 0.55);
                        if (needHeal)
                        {
                            score = 3.15 * hero.HealSafetyWeight;
                            badge = "优先续航";
                            reason = hpRatio <= hero.HpSweetSpotRatio
                                ? $"血量 {self.Hp}/{self.MaxHp} 低于{hero.Name}安全线，优先回复"
                                : $"队友 {lowestAlly.HeroName} 残血({lowestAlly.Hp}/{lowestAlly.MaxHp})，建议救援";
                        }
                        else
                        {
                            score = 0.75 * hero.HealSafetyWeight;
                            badge = "满血留牌";
                            reason = "当前血线健康，回复牌留到掉血后使用";
                        }
                        break;

                    case CardSemanticRole.CardDrawEconomy:
                        score = (self.HandCount < self.HandLimit ? 2.65 : 0.90) * hero.EconomyShopWeight;
                        badge = self.HandCount < self.HandLimit ? "补牌增益" : "防爆手牌";
                        reason = self.HandCount < self.HandLimit
                            ? "无损补牌/赚星币，建议移动前直接打出"
                            : "手牌已满，先出牌腾位再补牌";
                        break;

                    case CardSemanticRole.BuildingCard:
                        score = 2.85 * (spec.GrantsExtraPlay ? 1.15 : 1.0);
                        badge = "不占出牌";
                        reason = "部署建筑且本回合出牌数+1，移动前免费铺场";
                        break;

                    case CardSemanticRole.AllyBuff:
                    case CardSemanticRole.SelfDefBuff:
                        score = 2.10 * hero.DefenseReserveWeight;
                        badge = "增益强化";
                        reason = "为本轮交战提供攻防加成，可按节奏施放";
                        break;

                    case CardSemanticRole.TrapObstacle:
                        // 路障 / 陷阱: lower priority unless free extra play (强化拒止) or monster close
                        bool freePlay = spec.GrantsExtraPlay;
                        bool monsterClose = nearestMonster != null && nearestMonster.DistanceSteps <= 5;
                        score = freePlay ? 2.55 : (monsterClose ? 1.55 : 0.85);
                        badge = freePlay ? "免费控场" : (monsterClose ? "卡位控怪" : "可留牌");
                        reason = freePlay
                            ? "放路障且出牌数+1，免费卡位/加速"
                            : (monsterClose ? $"可卡住 {nearestMonster.Name}({nearestMonster.DistanceSteps}格) 前进路线" : "非刚需控场牌，可先留作关键卡位");
                        break;

                    default:
                        score = 1.20;
                        break;
                }

                if (spec.GrantsExtraPlay && score >= 1.2)
                {
                    score += 0.55;
                }

                outList.Add(new HandCardAdvice
                {
                    CardGuid = card.CardGuid,
                    SlotIndex = card.SlotIndex,
                    CardId = card.CardId,
                    Name = card.Name,
                    Score = score,
                    Badge = badge,
                    Reason = reason,
                    IsRecommended = score >= 1.80,
                });
            }

            if (outList.Count == 0) return;

            outList.Sort((a, b) => b.Score.CompareTo(a.Score));
            // Compute softmax probability across playable cards + an implicit "save/skip card" baseline (1.65)
            double baselineSkip = 1.65;
            double maxS = Math.Max(baselineSkip, outList[0].Score);
            double sum = Math.Exp(Math.Max(-20.0, (baselineSkip - maxS) / 0.70));
            for (int i = 0; i < outList.Count; i++)
            {
                double e = Math.Exp(Math.Max(-20.0, (outList[i].Score - maxS) / 0.70));
                outList[i].Probability = e;
                sum += e;
            }
            for (int i = 0; i < outList.Count; i++)
            {
                outList[i].Probability /= Math.Max(sum, 1e-9);
            }
        }

        private static double EvaluateHeroSkillTiming(
            HeroTacticalProfile hero,
            HeroSnapshot self,
            TacticalPolicyOptions policy,
            double hpRatio,
            List<MonsterThreatRow> allMonsters,
            MonsterThreatRow nearestMonster,
            MonsterThreatRow remoteSafeTarget,
            MonsterThreatRow highThreatNearby,
            BoardTeammateInfo lowestAlly,
            double lowestAllyRatio,
            List<HandCardAdvice> playableCards,
            out string detail,
            out string badge)
        {
            badge = "技能就绪";
            double baseScore = 2.15 * hero.SkillPriorityWeight;

            switch (hero.TargetPolicy)
            {
                case SkillTargetPolicy.RemoteNoCounterRangeGt2:
                    // 南希露 [远程侵入]
                    bool hasAtkBuffReady = playableCards.Count > 0 && playableCards[0].CardId == 21004 && playableCards[0].IsRecommended;
                    if (remoteSafeTarget != null)
                    {
                        detail = hasAtkBuffReady
                            ? $"先交[王之力]再远程侵入 {remoteSafeTarget.Name}({remoteSafeTarget.DistanceSteps}格无反击)"
                            : $"推荐目标 {remoteSafeTarget.Name}（{remoteSafeTarget.DistanceSteps}格免反击·防{remoteSafeTarget.Def}）";
                        badge = hasAtkBuffReady ? "连招技能" : "推荐开技";
                        return hasAtkBuffReady ? baseScore * 0.90 : baseScore * 1.18;
                    }
                    detail = "暂无 >2 格无反击怪物，注意近战反击风险";
                    return baseScore * 0.65;

                case SkillTargetPolicy.HighHpBossDebuff:
                    // 摩西 [弱点反击], 蓝海晴 [虚弱印记], 邦妮 [隐匿行动] — Skip already-marked monsters!
                    MonsterThreatRow bestUnmarked = null;
                    int totalLive = 0;
                    int unmarkedCount = 0;
                    if (allMonsters != null)
                    {
                        for (int i = 0; i < allMonsters.Count; i++)
                        {
                            var mr = allMonsters[i];
                            if (mr.Hp <= 0) continue;
                            totalLive++;
                            if (policy.SkipAlreadyMarkedTargets && mr.HasSelfMark) continue;
                            unmarkedCount++;
                            if (bestUnmarked == null
                                || mr.MonsterTier == 1 && bestUnmarked.MonsterTier != 1
                                || (mr.MonsterTier == bestUnmarked.MonsterTier && mr.Hp > bestUnmarked.Hp))
                            {
                                bestUnmarked = mr;
                            }
                        }
                    }

                    if (policy.SkipAlreadyMarkedTargets && totalLive > 0 && unmarkedCount == 0)
                    {
                        detail = $"场上{totalLive}只怪均已持有我方印记，留[{hero.SkillName}]勿重复浪费！";
                        badge = "均已标记";
                        return 0.35;
                    }

                    if (hero.HeroId == 125) // 摩西: 弱点反击 (怪攻防骰归0!)
                    {
                        if (bestUnmarked != null)
                        {
                            detail = $"给未标记 {bestUnmarked.Name}({bestUnmarked.Hp}血·攻{bestUnmarked.Atk}) 挂破绽(怪骰归0)";
                            badge = bestUnmarked.MonsterTier == 1 ? "必标Boss" : "推荐挂标";
                            return bestUnmarked.MonsterTier == 1 ? baseScore * 1.28 : baseScore * 1.12;
                        }
                        detail = "场上暂无未标记怪物，先移动推进";
                        badge = "先移动";
                        return baseScore * 0.60;
                    }
                    if (bestUnmarked != null)
                    {
                        detail = $"优先给未标记 {bestUnmarked.Name}({bestUnmarked.Hp}血) 挂[{hero.SkillName}]增幅全队输出";
                        badge = "推荐开技";
                        return baseScore * 1.12;
                    }
                    detail = "场上暂无高价值挂标目标，可先走位推进";
                    return baseScore * 0.70;

                case SkillTargetPolicy.SelfBurstHighHand:
                    if (hero.HeroId == 122) // 梅加斯
                    {
                        detail = self.HandCount >= 5
                            ? $"手牌 {self.HandCount} 张，开[轨道轰炸]可打出高额炮击爆发"
                            : $"当前仅 {self.HandCount} 张手牌，建议先攒牌再轰炸";
                        badge = self.HandCount >= 5 ? "爆发开炮" : "攒牌待发";
                        return self.HandCount >= 5 ? baseScore * 1.25 : baseScore * 0.62;
                    }
                    detail = $"手牌 {self.HandCount}/{self.HandLimit}，适合触发[{hero.SkillName}]循环";
                    return baseScore;

                case SkillTargetPolicy.SelfRichShop:
                    detail = self.Gold >= 8
                        ? $"持 {self.Gold} 星币，立即远程开店享受帕露南额外商品+返币"
                        : $"星币仅 {self.Gold}，建议攒到 8+ 再开[网络购物]";
                    badge = self.Gold >= 8 ? "远程扫店" : "攒币开店";
                    return self.Gold >= 8 ? baseScore * 1.22 : baseScore * 0.58;

                case SkillTargetPolicy.LowestHpAlly:
                    if (lowestAlly != null && lowestAllyRatio <= 0.65)
                    {
                        detail = $"优先保队友 {lowestAlly.HeroName}（{lowestAlly.Hp}/{lowestAlly.MaxHp}）";
                        badge = "救急技能";
                        return baseScore * 1.28;
                    }
                    detail = "全队血线健康，可按 CD 节奏给前排挂盾/治愈";
                    return baseScore * 0.86;

                case SkillTargetPolicy.LowestHpKillable:
                    if (nearestMonster != null && nearestMonster.DistanceSteps <= 7)
                    {
                        detail = $"优先点名 {nearestMonster.Name}（{nearestMonster.Hp}血·{nearestMonster.DistanceSteps}格）打爆发/处决";
                        badge = "推荐开技";
                        return baseScore * 1.18;
                    }
                    detail = "射程内暂无近距目标，可先走近再开技能";
                    return baseScore * 0.68;

                case SkillTargetPolicy.SelfLowHpThreshold:
                    if (hero.HeroId == 106) // 帕帕拉
                    {
                        detail = hpRatio > 0.50
                            ? "开[嘬你一口]压低血线触发半血+3攻并获得战斗吸血"
                            : "已达半血爆发线，开技吸血续航极强";
                        return baseScore * 1.12;
                    }
                    detail = $"[{hero.SkillName}]冷却完毕，配合当前血量 {self.Hp}/{self.MaxHp} 择机释放";
                    return baseScore;

                case SkillTargetPolicy.SelfSafetyShield:
                    if (highThreatNearby != null || hpRatio <= hero.HpSweetSpotRatio)
                    {
                        detail = "附近存在高危反击/威胁，先开减伤免伤技再推进";
                        badge = "护盾开技";
                        return baseScore * 1.15;
                    }
                    detail = "当前局势平稳，可留护盾技应对高危回合";
                    badge = "可留技能";
                    return baseScore * 0.72;

                default:
                    detail = $"[{hero.SkillName}]冷却就绪（{hero.Name}专属权重×{hero.SkillPriorityWeight:0.0}）";
                    return baseScore;
            }
        }

        private static void NormalizeSteps(List<CopilotStepAdvice> steps, double temperature)
        {
            if (steps == null || steps.Count == 0) return;
            steps.Sort((a, b) => b.Score.CompareTo(a.Score));
            double maxS = steps[0].Score;
            double sum = 0.0;
            for (int i = 0; i < steps.Count; i++)
            {
                double e = Math.Exp(Math.Max(-20.0, Math.Min(20.0, (steps[i].Score - maxS) / temperature)));
                steps[i].Probability = e;
                sum += e;
            }
            if (sum > 0.0)
            {
                for (int i = 0; i < steps.Count; i++) steps[i].Probability /= sum;
            }
        }

        private static string SummarizeBuild(HeroSnapshot self, HeroTacticalProfile hero)
        {
            string name = hero.HeroId > 0 ? hero.Name : ChipPriorCatalog.GetHeroName(self.HeroId);
            int chipCount = self.OwnedChipIds != null ? self.OwnedChipIds.Length : 0;
            if (chipCount == 0) return $"{name} [{hero.ArchetypeTag}] · 开局发育期";
            int combinedMask = 0;
            for (int i = 0; i < self.OwnedChipIds.Length; i++)
            {
                if (ChipPriorCatalog.TryGetChip(self.OwnedChipIds[i], out var cm)) combinedMask |= cm.ArchetypeMask;
            }
            return $"{name} [{hero.ArchetypeTag}] · {chipCount}筹码 ({ChipPriorCatalog.FormatArchetypeTag(combinedMask)})";
        }

        private static string ToShortTag(string tileLabel, int flags, bool canStarUpNow = false)
        {
            if (canStarUpNow && !string.IsNullOrEmpty(tileLabel)
                && (tileLabel.Contains("保障") || tileLabel.Contains("出生") || tileLabel.Contains("加油")))
            {
                return "星";
            }
            if ((flags & MoveRouteScorer.FlagHasMonster) != 0) return "怪";
            if ((flags & MoveRouteScorer.FlagHasHazard) != 0) return "险";
            if (string.IsNullOrEmpty(tileLabel)) return "普";
            if (tileLabel.Contains("筹码")) return "筹";
            if (tileLabel.Contains("再动")) return "动";
            if (tileLabel.Contains("商店") || tileLabel.Contains("贩卖")) return "商";
            if (tileLabel.Contains("医院") || tileLabel.Contains("回血") || tileLabel.Contains("治疗")) return "医";
            if (tileLabel.Contains("抽卡")) return "抽";
            if (tileLabel.Contains("保障") || tileLabel.Contains("出生") || tileLabel.Contains("加油")) return "保";
            if (tileLabel.Contains("星币") || tileLabel.Contains("悬赏")) return "币";
            if (tileLabel.Contains("礼物")) return "礼";
            if (tileLabel.Contains("传送") || tileLabel.Contains("飞门") || tileLabel.Contains("跳跃")) return "传";
            if (tileLabel.Contains("掉血") || tileLabel.Contains("陷阱") || tileLabel.Contains("突击") || tileLabel.Contains("炮台")) return "险";
            if (tileLabel.Contains("事件") || tileLabel.Contains("命运") || tileLabel.Contains("机关") || tileLabel.Contains("训练") || tileLabel.Contains("占卜")) return "事";
            return "普";
        }
    }
}
