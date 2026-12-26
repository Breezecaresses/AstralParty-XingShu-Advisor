using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace XingShu.Advisor.Protocol
{
    public enum DecisionKind
    {
        None = 0,
        ChipSelect = 1,
        ShopBuy = 2,
        FightChallenge = 3,
        FightCard = 4,
        FightDefendDodge = 5,
        MoveDice = 6,
        TargetSelect = 7,
        ForkRoute = 8,
        FillingStation = 9,
    }

    public enum PlaystylePreset
    {
        BalancedStarFirst = 0, // 稳健升星(推荐): 钱够升星绝对优先 + 团队协同 + 平衡攻防
        CrazyHardcore = 1,     // 疯狂攻坚: 9.6万场疯狂难度校准，严控反击暴毙与核心流派构筑
        AggressiveCarry = 2,   // 激进速推: 强化主动输出与抢节奏，适度放宽爆发购牌阈值
        TeamSupport = 3,       // 团队保排: 强保护残血队友、星币转账助升星与团队破绽覆盖
    }

    public sealed class TacticalPolicyOptions
    {
        public static readonly TacticalPolicyOptions Default = new TacticalPolicyOptions();

        public PlaystylePreset Preset = PlaystylePreset.BalancedStarFirst;
        public bool PrioritizeStarUp = true;
        public bool SkipAlreadyMarkedTargets = true;
        public bool TeamCoopPriority = true;

        public static string GetPresetShortName(PlaystylePreset preset)
        {
            switch (preset)
            {
                case PlaystylePreset.CrazyHardcore: return "疯狂攻坚";
                case PlaystylePreset.AggressiveCarry: return "激进速推";
                case PlaystylePreset.TeamSupport: return "团队保排";
                default: return "稳健升星";
            }
        }
    }

    public sealed class HeroSnapshot
    {
        public int SeatIndex = -1;     // 0-3 in 4-seat PVE (0-1 Support, 2-3 DPS); -1 if unknown
        public string TeamRole = "";   // "support" | "dps" | ""
        public int HeroId;
        public string HeroName = "";
        public int Hp;
        public int MaxHp;
        public int Atk;
        public int Def;
        public int Gold;
        public int Level;
        public int NextStarGold; // Exact upgrade gold needed for next star (0 if already 3★ or unknown)
        public bool IsPveMode = true;
        public float TeamAvgLevel;
        public int TeamLowHpCount;
        public int TeamStarShortfallCount; // Teammates (<3★) short by <=12 gold who benefit from ATM transfer
        public int MosesPassiveStacks;     // Buff 1251201 (精密技巧): +2 ATK & +1 min dodge die per stack
        public int ExtraMovePoint;
        public int SkillCd;
        public int RerollLeft;
        public int HandCount;
        public int HandLimit = 8;
        public int CardUseTimes;
        public int CardMaxUseCount = 1;
        public int[] OwnedChipIds = new int[0];
        public int[] HandCardIds = new int[0];
    }

    public sealed class FightSnapshot
    {
        public bool IsPlayerAttacker;
        public bool IsMonsterOpponent;
        public bool OpponentCanCounter;
        public bool DodgeAvailable;
        public bool CanSkipChallenge = true;
        public bool OpponentHasMosesZeroDiceMark; // Buff 1250201: vs Moses, monster ATK & DEF dice are fixed at 0!
        public int OpponentHeroOrMonsterId;
        public string OpponentName = "";
        public int OpponentHp;
        public int OpponentMaxHp;
        public int OpponentAtkMin;
        public int OpponentAtkMax;
        public int OpponentDefMin;
        public int OpponentDefMax;
        public int SelfAtkMin;
        public int SelfAtkMax;
        public int SelfDefMin;
        public int SelfDefMax;
        public int RevealedAttackerDie; // 0 = unknown, 1..6 = revealed
        public int BonusDamage;
        public int PendingPoisonDamage;
        public int FlatDamageReduction;
        public int ResidueCost;
    }

    public sealed class LegalAction
    {
        public int Index;            // UI slot index (0-based)
        public string ActionType = ""; // "chip", "reroll", "buy_card", "skip_shop", "challenge", "skip_challenge", "play_card", "finish_cards", "defend", "dodge", "dice"
        public int ItemId;           // chipId / cardId / dicePoint / landId
        public string Label = "";
        public int Cost;             // gold or battle cost
        public int Quality;          // chip quality 1..4
        public int AuxInt1;          // cardType / targetLandId / minBonus
        public int AuxInt2;          // maxBonus / tileType
        public int AuxInt3;          // monsterCount / flags (bit0=monster, bit1=hazard, bit2=ally, bit3=stoppable, bit4=fork)
        public float AuxFloat1;      // enemy HP or distance or extra metric
        public float AuxFloat2;      // enemy ATK or danger metric
        public float AuxFloat3;      // 2-step next-turn lookahead utility
        public bool Enabled = true;
    }

    /// <summary>
    /// Canonical public-information decision frame shared across Phase 1 (C# deterministic engine)
    /// and Phase 2 (Python Entity-Attention Pointer Network ONNX sidecar).
    /// Strictly zero PII: no UIDs, nicknames, or room codes.
    /// </summary>
    public sealed class DecisionFrame
    {
        public int SchemaVersion = 1;
        public DecisionKind Kind = DecisionKind.None;
        public int ModeId;
        public int ArenaId;
        public int Difficulty;
        public int Round;
        public long TimestampMs;
        public string Signature = "";
        public HeroSnapshot Self = new HeroSnapshot();
        public FightSnapshot Fight;
        public List<LegalAction> Actions = new List<LegalAction>(8);
    }

    public sealed class ActionRecommendation
    {
        public int ActionIndex;
        public string ActionType = "";
        public int ItemId;
        public string Label = "";
        public double Probability;   // 0..1 normalized softmax probability
        public double Score;         // raw tactical utility score
        public string Badge = "";    // e.g. "T0 推荐", "必买", "建议闪避", "最优"
        public string Reason = "";   // concise Chinese explanation
        public bool GuardLocked;     // true if deterministic UXGuard overrode neural score
    }

    public sealed class AdvisorResult
    {
        public DecisionKind Kind;
        public string EngineSource = "phase1-rules"; // "phase1-rules" or "phase2-onnx" or "phase2-onnx+uxguard"
        public double LatencyMs;
        public string Headline = "";
        public string Summary = "";
        public string FrameSignature = "";
        public double WinProbability = -1.0; // Optional v2 Value Head win-rate estimate (-1 = absent)
        public List<ActionRecommendation> Ranked = new List<ActionRecommendation>(8);

        public ActionRecommendation Top1 => Ranked.Count > 0 ? Ranked[0] : null;
    }

    /// <summary>
    /// Dependency-free compact JSON writer &amp; minimal reply parser for DecisionFrame / AdvisorResult.
    /// Compatible with .NET 4.0 NoStdLib &amp; HybridCLR (no Newtonsoft / System.Text.Json required).
    /// </summary>
    public static class AdvisorJsonCodec
    {
        public static string SerializeInferRequest(DecisionFrame frame, int requestId)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"cmd\":\"infer\",\"reqId\":");
            sb.Append(requestId);
            sb.Append(",\"frame\":");
            WriteFrame(sb, frame);
            sb.Append('}');
            return sb.ToString();
        }

        public static string SerializeHelloRequest(string pluginVersion, int schemaVersion)
        {
            var sb = new StringBuilder(128);
            sb.Append("{\"cmd\":\"hello\",\"pluginVersion\":\"");
            AppendEscaped(sb, pluginVersion);
            sb.Append("\",\"schemaVersion\":");
            sb.Append(schemaVersion);
            sb.Append('}');
            return sb.ToString();
        }

        public static string SerializeRecordedLine(DecisionFrame frame, AdvisorResult rec)
        {
            var sb = new StringBuilder(1536);
            sb.Append("{\"frame\":");
            WriteFrame(sb, frame);
            sb.Append(",\"engine\":\"");
            AppendEscaped(sb, rec != null ? rec.EngineSource : "none");
            sb.Append("\",\"topActionIndex\":");
            sb.Append(rec?.Top1 != null ? rec.Top1.ActionIndex : -1);
            sb.Append(",\"topItemId\":");
            sb.Append(rec?.Top1 != null ? rec.Top1.ItemId : 0);
            sb.Append(",\"topProb\":");
            sb.Append((rec?.Top1 != null ? rec.Top1.Probability : 0.0).ToString("0.####", CultureInfo.InvariantCulture));
            sb.Append('}');
            return sb.ToString();
        }

        public static void WriteFrame(StringBuilder sb, DecisionFrame f)
        {
            if (f == null)
            {
                sb.Append("null");
                return;
            }
            sb.Append("{\"schemaVersion\":");
            sb.Append(f.SchemaVersion);
            sb.Append(",\"kind\":\"");
            sb.Append(f.Kind.ToString());
            sb.Append("\",\"modeId\":");
            sb.Append(f.ModeId);
            sb.Append(",\"arenaId\":");
            sb.Append(f.ArenaId);
            sb.Append(",\"difficulty\":");
            sb.Append(f.Difficulty);
            sb.Append(",\"round\":");
            sb.Append(f.Round);
            sb.Append(",\"ts\":");
            sb.Append(f.TimestampMs);
            sb.Append(",\"self\":");
            WriteHero(sb, f.Self);
            if (f.Fight != null)
            {
                sb.Append(",\"fight\":");
                WriteFight(sb, f.Fight);
            }
            sb.Append(",\"actions\":[");
            if (f.Actions != null)
            {
                for (int i = 0; i < f.Actions.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteAction(sb, f.Actions[i]);
                }
            }
            sb.Append("]}");
        }

        private static void WriteHero(StringBuilder sb, HeroSnapshot h)
        {
            if (h == null) { sb.Append("null"); return; }
            sb.Append("{\"heroId\":"); sb.Append(h.HeroId);
            if (h.SeatIndex >= 0) { sb.Append(",\"seatIndex\":"); sb.Append(h.SeatIndex); }
            if (!string.IsNullOrEmpty(h.TeamRole)) { sb.Append(",\"teamRole\":\""); AppendEscaped(sb, h.TeamRole); sb.Append('"'); }
            sb.Append(",\"hp\":"); sb.Append(h.Hp);
            sb.Append(",\"maxHp\":"); sb.Append(h.MaxHp);
            sb.Append(",\"atk\":"); sb.Append(h.Atk);
            sb.Append(",\"def\":"); sb.Append(h.Def);
            sb.Append(",\"gold\":"); sb.Append(h.Gold);
            sb.Append(",\"level\":"); sb.Append(h.Level);
            sb.Append(",\"nextStarGold\":"); sb.Append(h.NextStarGold);
            sb.Append(",\"isPveMode\":"); sb.Append(h.IsPveMode ? "true" : "false");
            sb.Append(",\"teamAvgLevel\":"); sb.Append(h.TeamAvgLevel.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(",\"teamLowHpCount\":"); sb.Append(h.TeamLowHpCount);
            sb.Append(",\"teamStarShortfallCount\":"); sb.Append(h.TeamStarShortfallCount);
            sb.Append(",\"mosesPassiveStacks\":"); sb.Append(h.MosesPassiveStacks);
            sb.Append(",\"extraMove\":"); sb.Append(h.ExtraMovePoint);
            sb.Append(",\"skillCd\":"); sb.Append(h.SkillCd);
            sb.Append(",\"rerollLeft\":"); sb.Append(h.RerollLeft);
            sb.Append(",\"handCount\":"); sb.Append(h.HandCount);
            sb.Append(",\"handLimit\":"); sb.Append(h.HandLimit);
            sb.Append(",\"ownedChips\":"); WriteIntArray(sb, h.OwnedChipIds);
            sb.Append(",\"handCards\":"); WriteIntArray(sb, h.HandCardIds);
            sb.Append('}');
        }

        private static void WriteFight(StringBuilder sb, FightSnapshot ft)
        {
            sb.Append("{\"isAttacker\":"); sb.Append(ft.IsPlayerAttacker ? "true" : "false");
            sb.Append(",\"isMonster\":"); sb.Append(ft.IsMonsterOpponent ? "true" : "false");
            sb.Append(",\"canCounter\":"); sb.Append(ft.OpponentCanCounter ? "true" : "false");
            sb.Append(",\"dodgeAvail\":"); sb.Append(ft.DodgeAvailable ? "true" : "false");
            sb.Append(",\"canSkip\":"); sb.Append(ft.CanSkipChallenge ? "true" : "false");
            sb.Append(",\"mosesZeroMark\":"); sb.Append(ft.OpponentHasMosesZeroDiceMark ? "true" : "false");
            sb.Append(",\"oppId\":"); sb.Append(ft.OpponentHeroOrMonsterId);
            sb.Append(",\"oppHp\":"); sb.Append(ft.OpponentHp);
            sb.Append(",\"oppMaxHp\":"); sb.Append(ft.OpponentMaxHp);
            sb.Append(",\"oppAtkMin\":"); sb.Append(ft.OpponentAtkMin);
            sb.Append(",\"oppAtkMax\":"); sb.Append(ft.OpponentAtkMax);
            sb.Append(",\"oppDefMin\":"); sb.Append(ft.OpponentDefMin);
            sb.Append(",\"oppDefMax\":"); sb.Append(ft.OpponentDefMax);
            sb.Append(",\"selfAtkMin\":"); sb.Append(ft.SelfAtkMin);
            sb.Append(",\"selfAtkMax\":"); sb.Append(ft.SelfAtkMax);
            sb.Append(",\"selfDefMin\":"); sb.Append(ft.SelfDefMin);
            sb.Append(",\"selfDefMax\":"); sb.Append(ft.SelfDefMax);
            sb.Append(",\"revealedDie\":"); sb.Append(ft.RevealedAttackerDie);
            sb.Append(",\"bonusDmg\":"); sb.Append(ft.BonusDamage);
            sb.Append(",\"poisonDmg\":"); sb.Append(ft.PendingPoisonDamage);
            sb.Append(",\"flatRed\":"); sb.Append(ft.FlatDamageReduction);
            sb.Append(",\"residueCost\":"); sb.Append(ft.ResidueCost);
            sb.Append('}');
        }

        private static void WriteAction(StringBuilder sb, LegalAction a)
        {
            sb.Append("{\"index\":"); sb.Append(a.Index);
            sb.Append(",\"type\":\""); AppendEscaped(sb, a.ActionType);
            sb.Append("\",\"itemId\":"); sb.Append(a.ItemId);
            sb.Append(",\"label\":\""); AppendEscaped(sb, a.Label);
            sb.Append("\",\"cost\":"); sb.Append(a.Cost);
            sb.Append(",\"quality\":"); sb.Append(a.Quality);
            sb.Append(",\"a1\":"); sb.Append(a.AuxInt1);
            sb.Append(",\"a2\":"); sb.Append(a.AuxInt2);
            sb.Append(",\"a3\":"); sb.Append(a.AuxInt3);
            sb.Append(",\"f1\":"); sb.Append(a.AuxFloat1.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(",\"f2\":"); sb.Append(a.AuxFloat2.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(",\"f3\":"); sb.Append(a.AuxFloat3.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(",\"enabled\":"); sb.Append(a.Enabled ? "true" : "false");
            sb.Append('}');
        }

        private static void WriteIntArray(StringBuilder sb, int[] arr)
        {
            sb.Append('[');
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(arr[i]);
                }
            }
            sb.Append(']');
        }

        private static void AppendEscaped(StringBuilder sb, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// Parses a compact Phase 2 ONNX sidecar JSON response:
        /// {"ok":true,"engine":"phase2-onnx","latencyMs":3.2,"headline":"...","summary":"...",
        ///  "ranked":[{"index":0,"prob":0.74,"score":2.1,"badge":"ONNX T0","reason":"...","guard":false},...]}
        /// </summary>
        public static bool TryParseSidecarReply(string json, DecisionFrame frame, out AdvisorResult result)
        {
            result = null;
            if (string.IsNullOrEmpty(json)) return false;
            try
            {
                var root = MiniJson.Parse(json) as Dictionary<string, object>;
                if (root == null) return false;
                if (!GetBool(root, "ok", false)) return false;

                var res = new AdvisorResult
                {
                    Kind = frame != null ? frame.Kind : DecisionKind.None,
                    FrameSignature = frame != null ? frame.Signature : "",
                    EngineSource = GetString(root, "engine", "phase2-onnx"),
                    LatencyMs = GetDouble(root, "latencyMs", 0.0),
                    Headline = GetString(root, "headline", ""),
                    Summary = GetString(root, "summary", ""),
                    WinProbability = root.ContainsKey("winProb") ? Clamp01(GetDouble(root, "winProb", -1.0)) : -1.0,
                };

                if (root.TryGetValue("ranked", out object rankedObj) && rankedObj is List<object> list)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!(list[i] is Dictionary<string, object> item)) continue;
                        int idx = (int)Math.Round(GetDouble(item, "index", -1));
                        LegalAction matched = FindAction(frame, idx);
                        res.Ranked.Add(new ActionRecommendation
                        {
                            ActionIndex = idx,
                            ActionType = matched != null ? matched.ActionType : GetString(item, "type", ""),
                            ItemId = matched != null ? matched.ItemId : (int)Math.Round(GetDouble(item, "itemId", 0)),
                            Label = matched != null && !string.IsNullOrEmpty(matched.Label) ? matched.Label : GetString(item, "label", ""),
                            Probability = Clamp01(GetDouble(item, "prob", 0.0)),
                            Score = GetDouble(item, "score", 0.0),
                            Badge = GetString(item, "badge", i == 0 ? "AI 推荐" : ""),
                            Reason = GetString(item, "reason", ""),
                            GuardLocked = GetBool(item, "guard", false),
                        });
                    }
                }

                if (res.Ranked.Count == 0) return false;
                result = res;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static LegalAction FindAction(DecisionFrame frame, int index)
        {
            if (frame?.Actions == null) return null;
            for (int i = 0; i < frame.Actions.Count; i++)
            {
                if (frame.Actions[i].Index == index) return frame.Actions[i];
            }
            return null;
        }

        private static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);

        private static string GetString(Dictionary<string, object> d, string k, string def)
        {
            return d.TryGetValue(k, out object v) && v is string s ? s : def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            return d.TryGetValue(k, out object v) && v is bool b ? b : def;
        }

        private static double GetDouble(Dictionary<string, object> d, string k, double def)
        {
            if (!d.TryGetValue(k, out object v) || v == null) return def;
            if (v is double dd) return dd;
            if (v is long ll) return ll;
            if (v is int ii) return ii;
            return def;
        }

        /// <summary>Tiny self-contained RFC 8259 JSON parser (zero external assemblies).</summary>
        private sealed class MiniJson
        {
            private readonly string _s;
            private int _pos;

            private MiniJson(string s) { _s = s; }

            public static object Parse(string s)
            {
                var p = new MiniJson(s);
                return p.ReadValue();
            }

            private void SkipWs()
            {
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                    else break;
                }
            }

            private object ReadValue()
            {
                SkipWs();
                if (_pos >= _s.Length) return null;
                char c = _s[_pos];
                if (c == '{') return ReadObject();
                if (c == '[') return ReadArray();
                if (c == '"') return ReadString();
                if (c == 't' && _s.IndexOf("true", _pos, StringComparison.Ordinal) == _pos) { _pos += 4; return true; }
                if (c == 'f' && _s.IndexOf("false", _pos, StringComparison.Ordinal) == _pos) { _pos += 5; return false; }
                if (c == 'n' && _s.IndexOf("null", _pos, StringComparison.Ordinal) == _pos) { _pos += 4; return null; }
                return ReadNumber();
            }

            private Dictionary<string, object> ReadObject()
            {
                var dict = new Dictionary<string, object>();
                _pos++; // '{'
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == '}') { _pos++; return dict; }
                while (_pos < _s.Length)
                {
                    SkipWs();
                    string key = ReadString();
                    SkipWs();
                    if (_pos < _s.Length && _s[_pos] == ':') _pos++;
                    object val = ReadValue();
                    dict[key] = val;
                    SkipWs();
                    if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                    if (_pos < _s.Length && _s[_pos] == '}') { _pos++; break; }
                    break;
                }
                return dict;
            }

            private List<object> ReadArray()
            {
                var list = new List<object>();
                _pos++; // '['
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == ']') { _pos++; return list; }
                while (_pos < _s.Length)
                {
                    list.Add(ReadValue());
                    SkipWs();
                    if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                    if (_pos < _s.Length && _s[_pos] == ']') { _pos++; break; }
                    break;
                }
                return list;
            }

            private string ReadString()
            {
                if (_pos >= _s.Length || _s[_pos] != '"') return "";
                _pos++;
                var sb = new StringBuilder();
                while (_pos < _s.Length)
                {
                    char c = _s[_pos++];
                    if (c == '"') break;
                    if (c == '\\' && _pos < _s.Length)
                    {
                        char e = _s[_pos++];
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 <= _s.Length)
                                {
                                    string hex = _s.Substring(_pos, 4);
                                    if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                    {
                                        sb.Append((char)code);
                                    }
                                    _pos += 4;
                                }
                                break;
                            default: sb.Append(e); break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            private object ReadNumber()
            {
                int start = _pos;
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _pos++;
                    else break;
                }
                string sub = _s.Substring(start, _pos - start);
                if (double.TryParse(sub, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    return d;
                }
                return 0.0;
            }
        }
    }
}
