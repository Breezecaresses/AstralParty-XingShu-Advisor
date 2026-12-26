using System;
using UnityEngine;
using UnityEngine.UI;
using XingShuRuntime.UI;

namespace XingShu.OfflinePve.Plugin
{
    /// <summary>
    /// Native XingShu Core Engine v2 Dual-Skin F1 Settings Page for 离线单机PVE (82016) & 本地 AI 训练.
    /// </summary>
    public sealed class OfflinePveSettingsBuilder
    {
        private static readonly Color TextPrimary = new Color(0.13f, 0.12f, 0.17f, 1f);
        private static readonly Color TextSecondary = new Color(0.35f, 0.32f, 0.40f, 1f);
        private static readonly Color NumericAccent = new Color(0.87f, 0.04f, 0.43f, 1f);
        private static readonly Color PositiveAccent = new Color(0.02f, 0.44f, 0.32f, 1f);

        private readonly OfflinePveConfig _config;
        private readonly Func<OfflineAiDriver> _driverGetter;

        private bool _suppress;
        private Text _statusText;
        private Text _diffSummaryText;
        private Text _squadSummaryText;
        private Text _aiModeSummaryText;
        private Text _speedSummaryText;
        private Text _trainerStatsText;
        private Toggle _boostToggle;
        private Toggle _autoRestartToggle;
        private Toggle _recordToggle;
        private Toggle _onnxToggle;

        public OfflinePveSettingsBuilder(OfflinePveConfig config, Func<OfflineAiDriver> driverGetter)
        {
            _config = config;
            _driverGetter = driverGetter;
        }

        public void Build(GameObject root)
        {
            if (root == null) return;

            XingShuCenterPluginHost.CreatePageScrollContainer(root, "OfflinePveScrollView", out GameObject content);

            // =================================================================
            // Card 1: Launch & Status Card
            // =================================================================
            GameObject headerCard = XingShuCenterPluginHost.CreateCard(content, "Card_OfflinePveHeader", 156f, accentHeader: true);

            Text title = XingShuCenterPluginHost.CreateLabel(
                headerCard, "Title",
                "星枢离线单机 PVE · 异变图书馆 (82016) 零联网完整修复版",
                18, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(title.rectTransform, new Vector2(20f, -12f), new Vector2(540f, 28f));

            Text desc = XingShuCenterPluginHost.CreateLabel(
                headerCard, "Desc",
                "免改游戏 __data 与 APK，已修复三选一筹码权重 Bug、疾行再动失效、原版教程骰子 6~10 偏置与退出 RPC 残留。",
                12, TextSecondary, TextAnchor.UpperLeft);
            PlaceStretchTop(desc.rectTransform, 44f, 32f, 40f);

            _statusText = XingShuCenterPluginHost.CreateLabel(
                headerCard, "StatusText", "状态：待机",
                12, PositiveAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_statusText.rectTransform, 78f, 22f, 40f);

            Button quickBtn = XingShuCenterPluginHost.CreateButton(
                headerCard, "QuickStartBtn", "快速开局 (4预设角色)",
                () =>
                {
                    _driverGetter?.Invoke()?.StartQuickSession();
                    Sync();
                }, 178f, 34f, 13);
            PlaceTopLeft(quickBtn.GetComponent<RectTransform>(), new Vector2(20f, -108f), new Vector2(178f, 34f));

            Button manualBtn = XingShuCenterPluginHost.CreateButton(
                headerCard, "ManualStartBtn", "手动4席选角开局",
                () =>
                {
                    _driverGetter?.Invoke()?.StartManualSession();
                    Sync();
                }, 152f, 34f, 13);
            PlaceTopLeft(manualBtn.GetComponent<RectTransform>(), new Vector2(208f, -108f), new Vector2(152f, 34f));

            Button abortBtn = XingShuCenterPluginHost.CreateButton(
                headerCard, "AbortBtn", "结束并返回大厅",
                () =>
                {
                    _driverGetter?.Invoke()?.AbortSession();
                    Sync();
                }, 136f, 34f, 13);
            PlaceTopLeft(abortBtn.GetComponent<RectTransform>(), new Vector2(370f, -108f), new Vector2(136f, 34f));

            // =================================================================
            // Card 2: Map 82016 Difficulty & Squad Configuration
            // =================================================================
            GameObject cfgCard = XingShuCenterPluginHost.CreateCard(content, "Card_OfflinePveCfg", 232f, accentHeader: false);

            Text cfgTitle = XingShuCenterPluginHost.CreateLabel(
                cfgCard, "CfgTitle", "对局难度与预设阵容（下局开局生效）",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(cfgTitle.rectTransform, new Vector2(20f, -12f), new Vector2(400f, 26f));

            _diffSummaryText = XingShuCenterPluginHost.CreateLabel(
                cfgCard, "DiffSummary", "当前难度：普通(D0)",
                12, PositiveAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_diffSummaryText.rectTransform, 44f, 22f, 40f);

            for (int i = 0; i < OfflinePveConfig.DifficultyNames.Length; i++)
            {
                int idx = i;
                Button db = XingShuCenterPluginHost.CreateButton(
                    cfgCard, "DiffBtn_" + i, OfflinePveConfig.DifficultyNames[i],
                    () =>
                    {
                        _config.DifficultyIndex = idx;
                        _config.Save();
                        Sync();
                    }, 116f, 30f, 12);
                PlaceTopLeft(db.GetComponent<RectTransform>(), new Vector2(20f + i * 124f, -70f), new Vector2(116f, 30f));
            }

            _squadSummaryText = XingShuCenterPluginHost.CreateLabel(
                cfgCard, "SquadSummary", "快速开局阵容：疯狂摩西队",
                12, NumericAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_squadSummaryText.rectTransform, 110f, 22f, 40f);

            string[] shortSquads = { "稳健破绽队", "商奶双核队", "产金过牌队", "易伤爆发队" };
            for (int i = 0; i < shortSquads.Length; i++)
            {
                int sIdx = i;
                Button sb = XingShuCenterPluginHost.CreateButton(
                    cfgCard, "SquadBtn_" + i, shortSquads[i],
                    () =>
                    {
                        _config.PresetSquadIndex = sIdx;
                        _config.Save();
                        Sync();
                    }, 116f, 30f, 12);
                PlaceTopLeft(sb.GetComponent<RectTransform>(), new Vector2(20f + i * 124f, -136f), new Vector2(116f, 30f));
            }

            _boostToggle = AddToggle(cfgCard, "BoostToggle",
                "测试强化模式（开启后 4 席初始 666 攻防 +26 移速；关闭为原汁原味真实数值与公平 1d6 骰子）",
                182f, _config.TutorialBoost,
                v => { _config.TutorialBoost = v; _config.Save(); });

            // =================================================================
            // Card 3: Local Offline AI Self-Play Trainer & Recorder
            // =================================================================
            GameObject aiCard = XingShuCenterPluginHost.CreateCard(content, "Card_OfflineAiTrainer", 316f, accentHeader: false);

            Text aiTitle = XingShuCenterPluginHost.CreateLabel(
                aiCard, "AiTitle", "本地离线 AI 自博弈训练与轨迹采集（严格仅限本地 82016 生效）",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(aiTitle.rectTransform, new Vector2(20f, -12f), new Vector2(540f, 26f));

            _aiModeSummaryText = XingShuCenterPluginHost.CreateLabel(
                aiCard, "AiModeSummary", "当前托管模式：全手动",
                12, PositiveAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_aiModeSummaryText.rectTransform, 44f, 22f, 40f);

            for (int i = 0; i < OfflinePveConfig.AiModeNames.Length; i++)
            {
                int mIdx = i;
                Button mb = XingShuCenterPluginHost.CreateButton(
                    aiCard, "AiModeBtn_" + i, OfflinePveConfig.AiModeNames[i],
                    () =>
                    {
                        _config.AiDriverMode = mIdx;
                        _config.Save();
                        Sync();
                    }, 162f, 30f, 12);
                PlaceTopLeft(mb.GetComponent<RectTransform>(), new Vector2(20f + i * 170f, -70f), new Vector2(162f, 30f));
            }

            _speedSummaryText = XingShuCenterPluginHost.CreateLabel(
                aiCard, "SpeedSummary", "离线 AI 推演倍速：3x（退出离线房自动恢复 1x）",
                12, TextSecondary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_speedSummaryText.rectTransform, 110f, 22f, 40f);

            float[] speeds = { 1f, 3f, 5f, 10f };
            for (int i = 0; i < speeds.Length; i++)
            {
                float sp = speeds[i];
                Button spb = XingShuCenterPluginHost.CreateButton(
                    aiCard, "SpeedBtn_" + i, $"{sp:0}x",
                    () =>
                    {
                        _config.AiTimeScale = sp;
                        _config.Save();
                        Sync();
                    }, 106f, 30f, 12);
                PlaceTopLeft(spb.GetComponent<RectTransform>(), new Vector2(20f + i * 116f, -136f), new Vector2(106f, 30f));
            }

            _autoRestartToggle = AddToggle(aiCard, "AutoRestartToggle",
                "4席AI自博弈打完一局后，返回大厅自动开始下一局（挂机采集实机离线 RL 样本）",
                178f, _config.AutoRestartEpisodes,
                v => { _config.AutoRestartEpisodes = v; _config.Save(); });

            _recordToggle = AddToggle(aiCard, "RecordEpisodesToggle",
                "自动写入零 PII 轨迹到 offline_episodes.jsonl（供 train_rl.py AWR 强化学习微调）",
                214f, _config.RecordEpisodes,
                v => { _config.RecordEpisodes = v; _config.Save(); });

            _onnxToggle = AddToggle(aiCard, "UseOnnxToggle",
                $"使用本地 Phase 2 ONNX v2 侧车决策（{_config.SidecarHost}:{_config.SidecarPort}，未启动时自动回退本地策略）",
                250f, _config.UseOnnxSidecar,
                v => { _config.UseOnnxSidecar = v; _config.Save(); });

            _trainerStatsText = XingShuCenterPluginHost.CreateLabel(
                aiCard, "TrainerStats", "采集统计：0 局 · 0 步",
                12, NumericAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_trainerStatsText.rectTransform, 286f, 22f, 40f);

            Sync();
        }

        public void Sync()
        {
            _suppress = true;
            try
            {
                SetToggle(_boostToggle, _config.TutorialBoost);
                SetToggle(_autoRestartToggle, _config.AutoRestartEpisodes);
                SetToggle(_recordToggle, _config.RecordEpisodes);
                SetToggle(_onnxToggle, _config.UseOnnxSidecar);

                if (_diffSummaryText != null)
                    _diffSummaryText.text = "当前难度：" + OfflinePveConfig.DifficultyNames[_config.DifficultyIndex];
                if (_squadSummaryText != null)
                    _squadSummaryText.text = "快速开局阵容：" + OfflinePveConfig.PresetSquadNames[_config.PresetSquadIndex];
                if (_aiModeSummaryText != null)
                    _aiModeSummaryText.text = "当前托管模式：" + OfflinePveConfig.AiModeNames[_config.AiDriverMode];
                if (_speedSummaryText != null)
                    _speedSummaryText.text = $"离线 AI 推演倍速：{_config.AiTimeScale:0.#}x（仅在离线 82016 内生效，退出即恢复 1x）";

                var drv = _driverGetter?.Invoke();
                if (_statusText != null)
                    _statusText.text = "状态：" + (drv != null ? drv.LiveStatus : "未初始化");
                if (_trainerStatsText != null && drv?.Recorder != null)
                {
                    var rec = drv.Recorder;
                    float wr = rec.CompletedEpisodes > 0 ? (100f * rec.WonEpisodes / rec.CompletedEpisodes) : 0f;
                    _trainerStatsText.text = $"采集统计：已完赛 {rec.CompletedEpisodes} 局 · 胜率 {wr:0.0}% · 已落盘 {rec.TotalRecordedSteps} 步 · 文件 {_config.EpisodesOutputPath}";
                }
            }
            finally
            {
                _suppress = false;
            }
        }

        private Toggle AddToggle(GameObject card, string name, string label, float topY, bool initial, Action<bool> onChanged)
        {
            Toggle toggle = XingShuCenterPluginHost.CreateToggle(card, name, label, initial, v =>
            {
                if (_suppress) return;
                onChanged?.Invoke(v);
                Sync();
            });
            RectTransform rt = toggle.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.offsetMin = new Vector2(20f, -(topY + 32f));
            rt.offsetMax = new Vector2(-20f, -topY);
            return toggle;
        }

        private static void SetToggle(Toggle t, bool value)
        {
            if (t != null && t.isOn != value) t.SetIsOnWithoutNotify(value);
        }

        private static void PlaceTopLeft(RectTransform rt, Vector2 pos, Vector2 size)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
        }

        private static void PlaceStretchTop(RectTransform rt, float topOffset, float height, float horizontalInset)
        {
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -topOffset);
            rt.sizeDelta = new Vector2(-horizontalInset, height);
        }
    }
}
