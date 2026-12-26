using System;
using System.IO;
using XingShuRuntime.Engine;

namespace XingShu.OfflinePve.Plugin
{
    public sealed class OfflinePveConfig
    {
        public static readonly int[][] PresetSquads = new int[][]
        {
            new int[] { 114, 107, 125, 120 }, // 0: 稳健破绽队 (P1蓝海晴/P2恋 辅助 · P3摩西/P4南希露 输出)
            new int[] { 101, 112, 125, 122 }, // 1: 商奶双核队 (P1帕露南/P2璐璐 辅助 · P3摩西/P4梅加斯 输出)
            new int[] { 127, 108, 120, 122 }, // 2: 产金过牌队 (P1邦妮/P2米米 辅助 · P3南希露/P4梅加斯 输出)
            new int[] { 114, 101, 122, 307 }, // 3: 易伤爆发队 (P1蓝海晴/P2帕露南 辅助 · P3梅加斯/P4希罗 输出)
        };

        public static readonly string[] PresetSquadNames = new string[]
        {
            "稳健破绽队(1-2辅:蓝海晴/恋 · 3-4攻:摩西/南希露)",
            "商奶双核队(1-2辅:帕露南/璐璐 · 3-4攻:摩西/梅加斯)",
            "产金过牌队(1-2辅:邦妮/米米 · 3-4攻:南希露/梅加斯)",
            "易伤爆发队(1-2辅:蓝海晴/帕露南 · 3-4攻:梅加斯/希罗)",
        };

        public static readonly string[] DifficultyNames = new string[]
        {
            "普通(D0)", "困难(D1)", "噩梦(D2)", "疯狂(D3)"
        };

        public static readonly string[] AiModeNames = new string[]
        {
            "全手动(4席自操)", "AI代打P2-P4队友", "4席AI自博弈训练"
        };

        private readonly IXingShuConfigStore _store;

        public int DifficultyIndex { get; set; } = 0;
        public bool TutorialBoost { get; set; } = false;
        public int PresetSquadIndex { get; set; } = 0;
        public int AiDriverMode { get; set; } = 0; // 0=Manual, 1=AI P2-P4, 2=AI All 4
        public float AiTimeScale { get; set; } = 3f;
        public bool AutoRestartEpisodes { get; set; } = false;
        public float AiEpsilon { get; set; } = 0.15f;
        public bool RecordEpisodes { get; set; } = true;
        public bool UseOnnxSidecar { get; set; } = false;
        public string SidecarHost { get; set; } = "127.0.0.1";
        public int SidecarPort { get; set; } = 47820;
        public string EpisodesOutputPath { get; set; } = "";

        public event Action Changed;

        public OfflinePveConfig(IXingShuConfigStore store, string pluginsDirectory)
        {
            _store = store;
            Load(pluginsDirectory);
        }

        public int[] GetActivePresetHeroIds()
        {
            int idx = PresetSquadIndex;
            if (idx < 0 || idx >= PresetSquads.Length) idx = 0;
            return (int[])PresetSquads[idx].Clone();
        }

        public void Load(string pluginsDirectory)
        {
            string defaultEp = ResolveDefaultEpisodesPath(pluginsDirectory);
            if (_store == null)
            {
                EpisodesOutputPath = defaultEp;
                return;
            }
            DifficultyIndex = Clamp(_store.GetInt("difficulty_index", 0), 0, 3);
            TutorialBoost = _store.GetBool("tutorial_boost", false);
            PresetSquadIndex = Clamp(_store.GetInt("preset_squad_index", 0), 0, PresetSquads.Length - 1);
            AiDriverMode = Clamp(_store.GetInt("ai_driver_mode", 0), 0, 2);
            AiTimeScale = ClampFloat(_store.GetFloat("ai_time_scale", 3f), 1f, 10f);
            AutoRestartEpisodes = _store.GetBool("auto_restart_episodes", false);
            AiEpsilon = ClampFloat(_store.GetFloat("ai_epsilon", 0.15f), 0f, 0.5f);
            RecordEpisodes = _store.GetBool("record_episodes", true);
            UseOnnxSidecar = _store.GetBool("use_onnx_sidecar", false);
            SidecarHost = _store.GetString("sidecar_host", "127.0.0.1");
            if (string.IsNullOrWhiteSpace(SidecarHost)) SidecarHost = "127.0.0.1";
            SidecarPort = Clamp(_store.GetInt("sidecar_port", 47820), 1024, 65535);
            string savedPath = _store.GetString("episodes_output_path", "");
            EpisodesOutputPath = string.IsNullOrWhiteSpace(savedPath) ? defaultEp : savedPath;
        }

        public void Save()
        {
            DifficultyIndex = Clamp(DifficultyIndex, 0, 3);
            PresetSquadIndex = Clamp(PresetSquadIndex, 0, PresetSquads.Length - 1);
            AiDriverMode = Clamp(AiDriverMode, 0, 2);
            AiTimeScale = ClampFloat(AiTimeScale, 1f, 10f);
            AiEpsilon = ClampFloat(AiEpsilon, 0f, 0.5f);
            if (_store != null)
            {
                _store.SetInt("difficulty_index", DifficultyIndex);
                _store.SetBool("tutorial_boost", TutorialBoost);
                _store.SetInt("preset_squad_index", PresetSquadIndex);
                _store.SetInt("ai_driver_mode", AiDriverMode);
                _store.SetFloat("ai_time_scale", AiTimeScale);
                _store.SetBool("auto_restart_episodes", AutoRestartEpisodes);
                _store.SetFloat("ai_epsilon", AiEpsilon);
                _store.SetBool("record_episodes", RecordEpisodes);
                _store.SetBool("use_onnx_sidecar", UseOnnxSidecar);
                _store.SetString("sidecar_host", SidecarHost);
                _store.SetInt("sidecar_port", SidecarPort);
                _store.SetString("episodes_output_path", EpisodesOutputPath ?? "");
                _store.Save();
            }
            Changed?.Invoke();
        }

        private static string ResolveDefaultEpisodesPath(string pluginsDirectory)
        {
            try
            {
                string repoData = @"E:\工作流\星枢战术顾问\ml\data";
                if (Directory.Exists(repoData))
                    return Path.Combine(repoData, "offline_episodes.jsonl");
                if (!string.IsNullOrEmpty(pluginsDirectory))
                    return Path.Combine(pluginsDirectory, "XingShu.OfflinePve", "offline_episodes.jsonl");
            }
            catch { }
            return "offline_episodes.jsonl";
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
        private static float ClampFloat(float v, float min, float max) => (float.IsNaN(v) || float.IsInfinity(v)) ? min : (v < min ? min : (v > max ? max : v));
    }
}
