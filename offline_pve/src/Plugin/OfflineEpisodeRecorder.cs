using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using JxpdPve;

namespace XingShu.OfflinePve.Plugin
{
    public sealed class RecordedStep
    {
        public int Seat;
        public int Round;
        public string Kind;
        public string PolicySource;
        public int ChosenIndex;
        public double[] Probs;
        public string FrameJson;
    }

    /// <summary>
    /// Zero-PII canonical offline_episodes.jsonl writer (Schema v2).
    /// Matches ml/advisor_ml/episodes.py verbatim so real in-game offline 82016 games
    /// feed directly into Stage 2 AWR RL fine-tuning without any PII (no UIDs, no nicks).
    /// </summary>
    public sealed class OfflineEpisodeRecorder
    {
        private readonly List<RecordedStep> _steps = new List<RecordedStep>(256);
        private int _difficulty;
        private int[] _heroIds = new int[4];
        private string _episodeId = "";
        private bool _active;

        public int CompletedEpisodes { get; private set; }
        public int WonEpisodes { get; private set; }
        public int TotalRecordedSteps { get; private set; }
        public int CurrentEpisodeSteps => _steps.Count;

        public void BeginEpisode(int difficulty, int[] heroIds)
        {
            _steps.Clear();
            _difficulty = difficulty;
            _heroIds = new int[4];
            if (heroIds != null)
            {
                for (int i = 0; i < 4 && i < heroIds.Length; i++) _heroIds[i] = heroIds[i];
            }
            _episodeId = "ingame_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            _active = true;
        }

        public void RecordStep(int seat, int round, string kind, string policySource, int chosenIndex, double[] probs, string frameJson)
        {
            if (!_active || string.IsNullOrEmpty(frameJson)) return;
            if (_steps.Count >= 2000) return; // safety cap
            _steps.Add(new RecordedStep
            {
                Seat = seat,
                Round = round,
                Kind = kind ?? "Unknown",
                PolicySource = policySource ?? "heuristic",
                ChosenIndex = chosenIndex,
                Probs = probs,
                FrameJson = frameJson,
            });
        }

        public void FinishAndFlush(string outputPath, bool win, int finalRound, int cluesCollected, int deaths, int bossRemainingHp, float teamAvgLevel)
        {
            CompletedEpisodes++;
            if (win) WonEpisodes++;

            if (!_active || _steps.Count == 0 || string.IsNullOrWhiteSpace(outputPath))
            {
                _steps.Clear();
                _active = false;
                return;
            }

            try
            {
                string dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder(32768);
                sb.Append("{\"schemaVersion\":2,\"source\":\"ingame_offline_82016\",\"episodeId\":\"");
                sb.Append(_episodeId);
                sb.Append("\",\"mapId\":82016,\"difficulty\":");
                sb.Append(_difficulty);
                sb.Append(",\"heroes\":[");
                for (int i = 0; i < _heroIds.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(_heroIds[i]);
                }
                sb.Append("],\"outcome\":{\"win\":");
                sb.Append(win ? "true" : "false");
                sb.Append(",\"finalRound\":");
                sb.Append(finalRound);
                sb.Append(",\"cluesCollected\":");
                sb.Append(cluesCollected);
                sb.Append(",\"bossKilled\":");
                sb.Append((win && bossRemainingHp <= 0) ? "true" : "false");
                sb.Append(",\"bossRemainingHp\":");
                sb.Append(bossRemainingHp);
                sb.Append(",\"teamAvgLevel\":");
                sb.Append(teamAvgLevel.ToString("0.###", CultureInfo.InvariantCulture));
                sb.Append(",\"teamDeaths\":");
                sb.Append(deaths);
                sb.Append("},\"steps\":[");

                for (int i = 0; i < _steps.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var st = _steps[i];
                    sb.Append("{\"seat\":");
                    sb.Append(st.Seat);
                    sb.Append(",\"round\":");
                    sb.Append(st.Round);
                    sb.Append(",\"kind\":\"");
                    sb.Append(Escape(st.Kind));
                    sb.Append("\",\"policySource\":\"");
                    sb.Append(Escape(st.PolicySource));
                    sb.Append("\",\"chosenIndex\":");
                    sb.Append(st.ChosenIndex);
                    sb.Append(",\"probs\":[");
                    if (st.Probs != null)
                    {
                        for (int j = 0; j < st.Probs.Length; j++)
                        {
                            if (j > 0) sb.Append(',');
                            sb.Append(st.Probs[j].ToString("0.####", CultureInfo.InvariantCulture));
                        }
                    }
                    sb.Append("],\"frame\":");
                    sb.Append(st.FrameJson);
                    sb.Append('}');
                }
                sb.Append("]}\n");

                File.AppendAllText(outputPath, sb.ToString(), new UTF8Encoding(false));
                TotalRecordedSteps += _steps.Count;
                PveLog.W("[recorder] flushed episode " + _episodeId + " steps=" + _steps.Count + " win=" + win + " -> " + outputPath);
            }
            catch (Exception e)
            {
                PveLog.W("[recorder] flush EX " + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                _steps.Clear();
                _active = false;
            }
        }

        public void AbortEpisode()
        {
            _steps.Clear();
            _active = false;
        }

        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
        }
    }
}
