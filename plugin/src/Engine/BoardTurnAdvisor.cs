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
        public int DistanceSteps = 99; // BFS shortest graph distance from self
        public int LandId = -1;
    }

    public sealed class BoardHandCardInfo
    {
        public int SlotIndex;
        public int CardId;
        public string Name = "";
        public int CardType; // 1=AttackBattle, 2=DefendBattle, 3=Effect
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
        public string ShortTag = ""; // 1-2 chars for compact 6-cell radar pill
        public int Flags;
        public float MonsterHp;
        public float MonsterAtk;
    }

    public sealed class BoardTeammateInfo
    {
        public int HeroId;
        public string HeroName = "";
        public int Hp;
        public int MaxHp;
        public int Gold;
        public int HandCount;
        public bool IsAlive;
    }

    public sealed class BoardTurnSnapshot
    {
        public int Round;
        public int ModeId;
        public bool IsMyTurn;
        public bool CanMoveNow;
        public bool CanUseSkillNow;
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
        public int Priority;          // 1, 2, 3
        public string Kind = "";      // "effect_card", "skill", "move", "defense_prep", "danger"
        public string Badge = "";     // "优先出牌", "技能就绪", "推荐掷骰", "高危预警"
        public string Title = "";
        public string Detail = "";
        public string NativeTargetKey = ""; // "card:<slot>", "skill", "move"
        public double Score;
        public bool IsAlert;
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
        public string Tag = ""; // "可斩杀" / "高危" / "可压血" / "安全"
        public bool IsDanger;
    }

    public sealed class BoardTurnPlan
    {
        public string PhaseLabel = "";
        public string Headline = "";
        public string CompactTicker = "";
        public string HandComposition = "";
        public string BuildSummary = "";
        public string TeamSummary = "";
        public string Signature = "";
        public List<CopilotStepAdvice> Steps = new List<CopilotStepAdvice>(4);
        public List<DiceCellSummary> DiceRadar = new List<DiceCellSummary>(6);
        public List<MonsterThreatRow> MonsterRadar = new List<MonsterThreatRow>(8);
    }

    /// <summary>
    /// Pure-C# real-time tactical copilot evaluator for the main board turn
    /// (when no modal Relic/Shop/Fight/RemoteDice popup is open).
    /// Computes exact 1d6 monster kill/counter-KO probabilities, effect card &amp; active skill timing,
    /// and 1..6 dice landing expectations so the player always has live tactical guidance on the board.
    /// </summary>
    public static class BoardTurnAdvisor
    {
        public static BoardTurnPlan Evaluate(BoardTurnSnapshot snap)
        {
            var plan = new BoardTurnPlan
            {
                Signature = snap?.Signature ?? "",
            };
            if (snap == null) return plan;

            HeroSnapshot self = snap.Self ?? new HeroSnapshot();
            double hpRatio = self.MaxHp > 0 ? (double)self.Hp / self.MaxHp : 1.0;

            // 1. Hand composition summary
            int atkCnt = 0, defCnt = 0, effCnt = 0;
            for (int i = 0; i < snap.HandCards.Count; i++)
            {
                var c = snap.HandCards[i];
                if (c.CardType == 1 || c.Role == 1) atkCnt++;
                else if (c.CardType == 2 || c.Role == 2) defCnt++;
                else effCnt++;
            }
            plan.HandComposition = $"手牌 {self.HandCount}/{self.HandLimit} (攻{atkCnt} 守{defCnt} 效{effCnt}) · 星币 {self.Gold}";

            // 2. Build archetype summary
            plan.BuildSummary = SummarizeBuild(self);

            // 3. Monster threat & kill probability radar (exact 1d6 convolution)
            var d6 = CombatAdvisorMath.DiscreteDist.Uniform(1, 6);
            var ourAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Atk)), d6);
            var ourDefDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, self.Def)), d6);

            MonsterThreatRow nearestMonster = null;
            MonsterThreatRow killableNearby = null;
            MonsterThreatRow highThreatNearby = null;

            for (int i = 0; i < snap.Monsters.Count; i++)
            {
                var m = snap.Monsters[i];
                if (m == null || m.Hp <= 0) continue;

                var mDefDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, m.Def)), d6);
                var strike = CombatAdvisorMath.EvaluateAttackVsDefense(ourAtkDist, mDefDist, m.Hp, 0);

                double counterKo = 0.0;
                if (m.CanCounter)
                {
                    var mAtkDist = CombatAdvisorMath.DiscreteDist.Convolve(CombatAdvisorMath.DiscreteDist.Fixed(Math.Max(0, m.Atk)), d6);
                    var counter = CombatAdvisorMath.EvaluateAttackVsDefense(mAtkDist, ourDefDist, Math.Max(1, self.Hp), 0);
                    counterKo = (1.0 - strike.KoProbability) * counter.KoProbability;
                }

                bool danger = counterKo >= 0.30 || (m.DistanceSteps <= 5 && m.Atk >= self.Def + 3 && hpRatio <= 0.65);
                string tag = strike.KoProbability >= 0.70
                    ? "可斩杀"
                    : (danger ? "高危" : (strike.KoProbability >= 0.25 ? "可压血" : "平稳"));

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
            }

            // 4. 1..6 Dice Landing Expectimax Radar
            double bestDiceScore = double.NegativeInfinity;
            int bestDiceIdx = -1;
            int dangerDiceCount = 0;
            for (int i = 0; i < snap.DicePreviews.Count; i++)
            {
                var dp = snap.DicePreviews[i];
                double util = MoveRouteScorer.EvaluateTileUtility(
                    dp.TileLabel, dp.Flags, dp.MonsterHp, dp.MonsterAtk, self, snap.Round, out _);
                bool isDanger = util <= -0.60 || ((dp.Flags & MoveRouteScorer.FlagHasHazard) != 0);
                if (isDanger) dangerDiceCount++;
                var cell = new DiceCellSummary
                {
                    DiceFace = dp.DiceFace,
                    EffectiveSteps = dp.EffectiveSteps,
                    ShortTag = string.IsNullOrEmpty(dp.ShortTag) ? ToShortTag(dp.TileLabel) : dp.ShortTag,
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

            // 5. Teammate status summary
            int lowHpAllies = 0;
            int aliveAllies = 0;
            for (int i = 0; i < snap.Teammates.Count; i++)
            {
                var tm = snap.Teammates[i];
                if (!tm.IsAlive) continue;
                aliveAllies++;
                if (tm.MaxHp > 0 && (double)tm.Hp / tm.MaxHp <= 0.45) lowHpAllies++;
            }
            plan.TeamSummary = snap.Teammates.Count > 0
                ? (lowHpAllies > 0 ? $"队友存活 {aliveAllies}/{snap.Teammates.Count} · {lowHpAllies} 人残血需支援" : $"队友状态良好（{aliveAllies}/{snap.Teammates.Count} 存活）")
                : "单人 / 局势正常";

            // 6. Generate actionable turn plan
            var candidates = new List<CopilotStepAdvice>(6);
            bool activeTurn = snap.IsMyTurn || snap.CanMoveNow || snap.CanUseSkillNow;
            plan.PhaseLabel = activeTurn ? "我的回合" : (string.IsNullOrEmpty(snap.ActiveActorName) ? "等待回合" : $"观战 · {snap.ActiveActorName}");

            if (activeTurn)
            {
                // A) Active skill opportunity
                if (snap.CanUseSkillNow && self.SkillCd <= 0)
                {
                    string skillDetail;
                    double skillScore = 2.4;
                    if (self.HeroId == 122) // Megath
                    {
                        skillDetail = self.HandCount >= 5
                            ? $"手牌 {self.HandCount} 张，开技能可最大化轨道轰炸火力"
                            : $"技能已就绪，手牌 {self.HandCount} 张（可先摸牌或视斩杀开炮）";
                        skillScore = self.HandCount >= 5 ? 3.2 : 1.7;
                    }
                    else if (self.HeroId == 101) // Parunan shop
                    {
                        skillDetail = self.Gold >= 8 ? $"持有 {self.Gold} 星币，可远程开商店补强关键牌" : "星币偏少，可延后至攒够星币再开店";
                        skillScore = self.Gold >= 8 ? 2.9 : 1.1;
                    }
                    else
                    {
                        skillDetail = "主动技能冷却已完毕，建议在掷骰移动前优先评估释放";
                    }

                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "skill",
                        Badge = "技能就绪",
                        Title = $"评估释放 [{self.HeroName}] 主动技能",
                        Detail = skillDetail,
                        NativeTargetKey = "skill",
                        Score = skillScore,
                    });
                }

                // B) Best playable effect card in hand
                BoardHandCardInfo bestEff = null;
                double bestEffScore = 0.0;
                string bestEffReason = "";
                for (int i = 0; i < snap.HandCards.Count; i++)
                {
                    var card = snap.HandCards[i];
                    if (card == null || card.CardType == 1 || card.CardType == 2) continue;
                    if (!card.IsPlayableNow) continue;

                    double sc = card.BaseValue * 2.0;
                    string reason = "效果牌可用，可提前触发收益";

                    if (card.Role == 5 && card.BaseValue >= 0.85f) // Remote dice / teleport
                    {
                        bool worthControl = bestDiceScore >= 1.65 || dangerDiceCount >= 2;
                        sc = worthControl ? 3.35 : 1.55;
                        reason = worthControl
                            ? (bestDiceIdx >= 0 ? $"精准直达 {plan.DiceRadar[bestDiceIdx].TileLabel}（或规避前方危险格）" : "可精准控点走高收益格")
                            : "当前普通掷骰风险较低，遥控牌可留作关键控格";
                    }
                    else if (card.Role == 3) // Direct damage effect card
                    {
                        if (nearestMonster != null && nearestMonster.DistanceSteps <= 8)
                        {
                            sc = 3.10;
                            reason = $"附近有 {nearestMonster.Name}（{nearestMonster.DistanceSteps}格 · {nearestMonster.Hp}血），先打直伤压血/斩杀";
                        }
                        else
                        {
                            sc = 1.30;
                            reason = "射程内暂无近距高危怪，可留牌或先走近";
                        }
                    }
                    else if (card.Role == 4) // Heal / buff
                    {
                        if (hpRatio <= 0.70)
                        {
                            sc = 3.25;
                            reason = $"当前血量 {self.Hp}/{self.MaxHp} 偏低，优先回复保生存";
                        }
                        else
                        {
                            sc = 0.90;
                            reason = "当前满血/健康，回复牌建议留到掉血后使用";
                        }
                    }
                    else if (card.Role == 6) // Economy / draw
                    {
                        sc = self.HandCount < self.HandLimit ? 2.65 : 1.00;
                        reason = self.HandCount < self.HandLimit ? "无损补经济/手牌，建议移动前打出" : "手牌已满，慎防爆牌";
                    }
                    else if (card.Role == 7) // Building
                    {
                        sc = 2.45;
                        reason = "部署建筑推进地图进度或触发流派联动";
                    }

                    if (sc > bestEffScore)
                    {
                        bestEffScore = sc;
                        bestEff = card;
                        bestEffReason = reason;
                    }
                }

                if (bestEff != null && bestEffScore >= 1.60)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "effect_card",
                        Badge = "优先出牌",
                        Title = $"打出效果牌 [{bestEff.Name}]",
                        Detail = bestEffReason,
                        NativeTargetKey = "card:" + bestEff.SlotIndex,
                        Score = bestEffScore,
                    });
                }

                // C) Roll & Move recommendation with 1..6 landing outlook
                if (snap.CanMoveNow)
                {
                    string moveDetail;
                    if (bestDiceIdx >= 0)
                    {
                        var bestCell = plan.DiceRadar[bestDiceIdx];
                        moveDetail = $"最优落点 {bestCell.DiceFace}点({bestCell.EffectiveSteps}步)→{bestCell.TileLabel}"
                            + (dangerDiceCount > 0 ? $" · 注意 {dangerDiceCount} 个高危点数" : " · 前方路线安全");
                    }
                    else
                    {
                        moveDetail = "点击移动掷骰推进回合";
                    }

                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "move",
                        Badge = candidates.Count == 0 ? "推荐行动" : "随后移动",
                        Title = "掷骰移动推进回合",
                        Detail = moveDetail,
                        NativeTargetKey = "move",
                        Score = 2.15,
                    });
                }

                // D) High-threat warning if dangerous monster is close
                if (highThreatNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "danger",
                        Badge = "高危预警",
                        Title = $"警惕 {highThreatNearby.Name}（{highThreatNearby.DistanceSteps}格 · {highThreatNearby.Hp}血）",
                        Detail = defCnt == 0
                            ? $"手牌缺防御牌！反击阵亡风险 {highThreatNearby.CounterKoRisk * 100.0:0.#}%，避免硬碰"
                            : $"手握 {defCnt} 张防御牌，留好防御费用防反击",
                        Score = 2.50,
                        IsAlert = true,
                    });
                }
            }
            else
            {
                // Waiting turn: concise situational briefing
                if (highThreatNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "danger",
                        Badge = "防御预案",
                        Title = $"近距高危: {highThreatNearby.Name}（{highThreatNearby.DistanceSteps}格）",
                        Detail = defCnt > 0
                            ? $"已备 {defCnt} 张防御牌 · 当前防御 {self.Def} · 血量 {self.Hp}/{self.MaxHp}"
                            : $"当前无防御牌，若遭攻击优先评估闪避（血量 {self.Hp}/{self.MaxHp}）",
                        Score = 3.0,
                        IsAlert = true,
                    });
                }
                else if (killableNearby != null)
                {
                    candidates.Add(new CopilotStepAdvice
                    {
                        Kind = "effect_card",
                        Badge = "下轮机会",
                        Title = $"下回合可斩杀 {killableNearby.Name}（击飞 {killableNearby.KillProb * 100.0:0.#}%）",
                        Detail = $"距离 {killableNearby.DistanceSteps} 格 · 怪 {killableNearby.Hp} 血 · 我方攻击 {self.Atk}",
                        Score = 2.5,
                    });
                }

                candidates.Add(new CopilotStepAdvice
                {
                    Kind = "defense_prep",
                    Badge = "回合蓄力",
                    Title = $"轮次 R{Math.Max(1, snap.Round)} · {self.HeroName} 状态稳定",
                    Detail = plan.HandComposition + (self.SkillCd == 0 ? " · 技能就绪" : $" · 技能CD {self.SkillCd}"),
                    Score = 1.5,
                });
            }

            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            int keep = Math.Min(3, candidates.Count);
            for (int i = 0; i < keep; i++)
            {
                candidates[i].Priority = i + 1;
                plan.Steps.Add(candidates[i]);
            }

            if (plan.Steps.Count > 0)
            {
                var top = plan.Steps[0];
                plan.Headline = $"{top.Badge}: {top.Title}";
                plan.CompactTicker = $"{plan.PhaseLabel} · {top.Title}";
            }
            else
            {
                plan.Headline = $"{plan.PhaseLabel} · 实时监控中";
                plan.CompactTicker = $"{plan.PhaseLabel} · R{Math.Max(1, snap.Round)}";
            }

            return plan;
        }

        private static string SummarizeBuild(HeroSnapshot self)
        {
            string hero = string.IsNullOrEmpty(self.HeroName) ? ChipPriorCatalog.GetHeroName(self.HeroId) : self.HeroName;
            int chipCount = self.OwnedChipIds != null ? self.OwnedChipIds.Length : 0;
            if (chipCount == 0)
            {
                return $"{hero} · 暂无筹码（开局发育期）";
            }
            int combinedMask = 0;
            for (int i = 0; i < self.OwnedChipIds.Length; i++)
            {
                if (ChipPriorCatalog.TryGetChip(self.OwnedChipIds[i], out var cm))
                {
                    combinedMask |= cm.ArchetypeMask;
                }
            }
            return $"{hero} · {chipCount}筹码 · 核心流派: {ChipPriorCatalog.FormatArchetypeTag(combinedMask)}";
        }

        private static string ToShortTag(string tileLabel)
        {
            if (string.IsNullOrEmpty(tileLabel)) return "普";
            if (tileLabel.Contains("筹码")) return "筹";
            if (tileLabel.Contains("商店")) return "商";
            if (tileLabel.Contains("治疗")) return "治";
            if (tileLabel.Contains("礼物")) return "礼";
            if (tileLabel.Contains("追击") || tileLabel.Contains("陷阱")) return "险";
            if (tileLabel.Contains("机关") || tileLabel.Contains("事件")) return "事";
            if (tileLabel.Contains("训练")) return "训";
            return "普";
        }
    }
}
