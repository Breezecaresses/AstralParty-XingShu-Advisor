using System;
using UnityEngine;
using UnityEngine.UI;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Scanners;
using XingShuRuntime.UI;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Settings page built strictly with XingShu Core Engine v2's public
    /// <see cref="XingShuCenterPluginHost"/> UI primitives so it renders natively
    /// in BOTH Pure Glass (通透毛玻璃) and Native Game UI (原版 UI 皮肤) themes.
    /// </summary>
    public sealed class AdvisorSettingsBuilder
    {
        // Match XingShuUITheme semantic tokens so XingShuGlassSkin auto-maps colors identically
        // to built-in official views across both Light Native and Dark Glass themes.
        private static readonly Color TextPrimary = new Color(0.13f, 0.12f, 0.17f, 1f);
        private static readonly Color TextSecondary = new Color(0.35f, 0.32f, 0.40f, 1f);
        private static readonly Color NumericAccent = new Color(0.87f, 0.04f, 0.43f, 1f);
        private static readonly Color PositiveAccent = new Color(0.02f, 0.44f, 0.32f, 1f);

        private readonly AdvisorConfig _config;
        private readonly Func<AdvisorRuntimeLoop> _loopGetter;

        private bool _suppress;
        private Text _statusText;
        private Text _sidecarStatusText;
        private Toggle _enabledToggle;
        private Toggle _hudToggle;
        private Toggle _badgesToggle;
        private Toggle _lockToggle;
        private Toggle _collapseToggle;
        private Slider _scaleSlider;
        private Text _scaleValueText;

        private Toggle _boardTurnToggle;
        private Toggle _targetToggle;
        private Toggle _chipToggle;
        private Toggle _shopToggle;
        private Toggle _combatToggle;
        private Toggle _moveToggle;

        private Toggle _onnxToggle;
        private Toggle _recordToggle;

        // v0.5.0 Playstyle & Copilot Operation Bridge controls
        private Text _presetSummaryText;
        private Text _clickModeSummaryText;
        private Toggle _starUpToggle;
        private Toggle _skipMarkedToggle;
        private Toggle _teamCoopToggle;
        private Toggle _modalAutoCompactToggle;

        public AdvisorSettingsBuilder(AdvisorConfig config, Func<AdvisorRuntimeLoop> loopGetter)
        {
            _config = config;
            _loopGetter = loopGetter;
        }

        public void Build(GameObject root)
        {
            if (root == null) return;

            XingShuCenterPluginHost.CreatePageScrollContainer(root, "AdvisorScrollView", out GameObject content);

            // =================================================================
            // Card 1: Accent Feature Header Card (matches XingShuActionAssistView)
            // =================================================================
            GameObject headerCard = XingShuCenterPluginHost.CreateCard(content, "Card_AdvisorHeader", 118f, accentHeader: true);

            Text title = XingShuCenterPluginHost.CreateLabel(
                headerCard, "Title",
                "星枢战术顾问 v0.5 · 升星/团队协同 · 疯狂摩西精修与操作接入",
                18, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(title.rectTransform, new Vector2(20f, -12f), new Vector2(490f, 28f));

            _enabledToggle = XingShuCenterPluginHost.CreateToggle(
                headerCard, "AdvisorEnabledToggle", "启用战术顾问", _config.Enabled,
                v =>
                {
                    if (_suppress) return;
                    _config.Enabled = v;
                    if (v) _loopGetter?.Invoke()?.SetSessionHidden(false);
                    _config.Save();
                    Sync();
                });
            PlaceTopRight(_enabledToggle.GetComponent<RectTransform>(), new Vector2(-18f, -12f), new Vector2(168f, 34f));

            Text subtitle = XingShuCenterPluginHost.CreateLabel(
                headerCard, "Description",
                $"基于全服 {ChipPriorCatalog.PriorMatchSampleCount}+ 场及 9.6 万场疯狂合作实测精修：钱够优先升星、跳过已标记怪、团队协同、商店防遮挡与安全点选接入。",
                12, TextSecondary, TextAnchor.UpperLeft);
            PlaceStretchTop(subtitle.rectTransform, 44f, 34f, 40f);

            _statusText = XingShuCenterPluginHost.CreateLabel(
                headerCard, "StatusText", "运行状态：待机",
                12, PositiveAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_statusText.rectTransform, 82f, 24f, 40f);

            // =================================================================
            // Card 2 (NEW v0.5): Playstyle Presets & Copilot Operation Bridge
            // =================================================================
            GameObject policyCard = XingShuCenterPluginHost.CreateCard(content, "Card_AdvisorPlaystyle", 336f, accentHeader: false);

            Text policyTitle = XingShuCenterPluginHost.CreateLabel(
                policyCard, "PolicyTitle",
                "玩法设置与副驾驶操作接入（实时生效）",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(policyTitle.rectTransform, new Vector2(20f, -12f), new Vector2(360f, 26f));

            _presetSummaryText = XingShuCenterPluginHost.CreateLabel(
                policyCard, "PresetSummary", "当前流派：稳健升星",
                12, PositiveAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_presetSummaryText.rectTransform, 44f, 22f, 40f);

            string[] presetCaps = { "稳健升星(推荐)", "疯狂攻坚", "激进速推", "团队保排" };
            for (int i = 0; i < presetCaps.Length; i++)
            {
                int idx = i;
                Button pb = XingShuCenterPluginHost.CreateButton(
                    policyCard, "PresetBtn_" + i, presetCaps[i],
                    () =>
                    {
                        _config.PlaystylePreset = idx;
                        _config.Save();
                        Sync();
                    }, 118f, 30f, 12);
                PlaceTopLeft(pb.GetComponent<RectTransform>(), new Vector2(20f + i * 126f, -72f), new Vector2(118f, 30f));
            }

            _starUpToggle = AddToggle(policyCard, "PrioritizeStarUpToggle",
                "钱够时以升星为最优（保障点最高优、商店自动保升星金；免费卡/残血缺防/余币特例照买）",
                112f, _config.PrioritizeStarUp,
                v => { _config.PrioritizeStarUp = v; _config.Save(); });

            _skipMarkedToggle = AddToggle(policyCard, "SkipMarkedToggle",
                "自动跳过已持有我方标记的怪物（摩西弱点反击 / 蓝海晴 / 邦妮 / 希罗不重复浪费技能）",
                148f, _config.SkipAlreadyMarkedTargets,
                v => { _config.SkipAlreadyMarkedTargets = v; _config.Save(); });

            _teamCoopToggle = AddToggle(policyCard, "TeamCoopToggle",
                "团队合作优化（残血队友威胁优先标/打、满星或余币提醒星币转账助队友升星）",
                184f, _config.TeamCoopPriority,
                v => { _config.TeamCoopPriority = v; _config.Save(); });

            _modalAutoCompactToggle = AddToggle(policyCard, "ModalAutoCompactToggle",
                "商店 / 选筹码 / 选目标等宽弹窗打开时，副驾驶自动贴顶单行防遮挡[购买!]与[星币]",
                220f, _config.ModalAutoCompact,
                v => { _config.ModalAutoCompact = v; _config.Save(); });

            _clickModeSummaryText = XingShuCenterPluginHost.CreateLabel(
                policyCard, "ClickModeSummary", "操作接入：点选预选(推荐)",
                12, NumericAccent, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceStretchTop(_clickModeSummaryText.rectTransform, 260f, 22f, 40f);

            string[] modeCaps = { "0·纯高亮聚焦", "1·点选预选(推荐)", "2·含PVE手动点执" };
            for (int i = 0; i < modeCaps.Length; i++)
            {
                int mIdx = i;
                Button mb = XingShuCenterPluginHost.CreateButton(
                    policyCard, "ClickModeBtn_" + i, modeCaps[i],
                    () =>
                    {
                        _config.CopilotClickMode = mIdx;
                        _config.Save();
                        Sync();
                    }, 152f, 30f, 12);
                PlaceTopLeft(mb.GetComponent<RectTransform>(), new Vector2(20f + i * 162f, -290f), new Vector2(152f, 30f));
            }

            // =================================================================
            // Card 2: In-Game Copilot UI (副驾驶界面) & Layout Controls
            // =================================================================
            GameObject copilotCard = XingShuCenterPluginHost.CreateCard(content, "Card_AdvisorCopilot", 286f, accentHeader: false);

            Text copilotTitle = XingShuCenterPluginHost.CreateLabel(
                copilotCard, "CopilotTitle",
                "局内副驾驶界面（Copilot UI）",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(copilotTitle.rectTransform, new Vector2(20f, -12f), new Vector2(300f, 26f));

            Button resetLayoutBtn = XingShuCenterPluginHost.CreateButton(
                copilotCard, "ResetCopilotPosBtn", "重置位置",
                () =>
                {
                    _config.ResetCopilotLayout();
                    _loopGetter?.Invoke()?.SetSessionHidden(false);
                    Sync();
                }, 92f, 30f, 12);
            PlaceTopRight(resetLayoutBtn.GetComponent<RectTransform>(), new Vector2(-120f, -12f), new Vector2(92f, 30f));

            Button resetAllBtn = XingShuCenterPluginHost.CreateButton(
                copilotCard, "ResetAdvisorDefaultsBtn", "恢复默认",
                () =>
                {
                    _config.ResetDefaults();
                    _loopGetter?.Invoke()?.SetSessionHidden(false);
                    Sync();
                }, 94f, 30f, 12);
            PlaceTopRight(resetAllBtn.GetComponent<RectTransform>(), new Vector2(-18f, -12f), new Vector2(94f, 30f));

            _hudToggle = AddToggle(copilotCard, "CopilotVisibleToggle",
                "对局中持续显示战术副驾驶操作面板（决策建议 / 局势雷达 / 快捷控制）",
                50f, _config.ShowHud,
                v => { _config.ShowHud = v; if (v) _loopGetter?.Invoke()?.SetSessionHidden(false); _config.Save(); });

            _badgesToggle = AddToggle(copilotCard, "NativeBadgesToggle",
                "在手牌 / 选目标 / 筹码 / 商店 / 战斗 / 遥控骰上叠加框选高亮与概率贴纸",
                88f, _config.ShowNativeBadges,
                v => { _config.ShowNativeBadges = v; _config.Save(); });

            _lockToggle = AddToggle(copilotCard, "CopilotLockToggle",
                "锁定副驾驶浮窗位置（关闭时可直接在对局内按住标题栏拖动）",
                126f, _config.CopilotLocked,
                v => { _config.CopilotLocked = v; _config.Save(); });

            _collapseToggle = AddToggle(copilotCard, "CopilotCollapseToggle",
                "折叠为单行战术胶囊条（点击面板标题栏 −/+ 可随时展开）",
                164f, _config.CopilotCollapsed,
                v => { _config.CopilotCollapsed = v; _config.Save(); });

            AddSliderRow(
                copilotCard,
                "CopilotScale",
                "副驾驶浮窗整体缩放（70%–145%）",
                208f,
                AdvisorConfig.MinScale,
                AdvisorConfig.MaxScale,
                _config.CopilotScale,
                v =>
                {
                    float snapped = Mathf.Round(v * 20f) / 20f;
                    _config.CopilotScale = snapped;
                    _config.Save();
                    Sync();
                },
                out _scaleSlider,
                out _scaleValueText);

            // =================================================================
            // Card 3: Core Tactical Modules (Phase 1 Per-Hero Rules + Exact Math)
            // =================================================================
            GameObject scenesCard = XingShuCenterPluginHost.CreateCard(content, "Card_AdvisorScenes", 286f, accentHeader: false);

            Text scenesTitle = XingShuCenterPluginHost.CreateLabel(
                scenesCard, "ScenesTitle",
                "核心战术推演场景（全 38 角色专属系数与精确数学）",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(scenesTitle.rectTransform, new Vector2(20f, -12f), new Vector2(460f, 26f));

            _boardTurnToggle = AddToggle(scenesCard, "BoardTurnToggle",
                "主回合副驾驶（手牌框选+概率 / 主动技能连招 / 1–6 点真实地块雷达 / 怪物威胁）",
                50f, _config.EnableBoardTurnAdvisor,
                v => { _config.EnableBoardTurnAdvisor = v; _config.Save(); });

            _targetToggle = AddToggle(scenesCard, "TargetAdvisorToggle",
                "技能 / 卡牌目标指定推荐（选怪与选队友框选 + 概率，支持南希露远程免反击等专属逻辑）",
                88f, _config.EnableTargetAdvisor,
                v => { _config.EnableTargetAdvisor = v; _config.Save(); });

            _chipToggle = AddToggle(scenesCard, "ChipAdvisorToggle",
                "筹码三选一推荐 & 刷新期望建议（融合角色专属系数、亲和度与流派联动）",
                126f, _config.EnableChipAdvisor,
                v => { _config.EnableChipAdvisor = v; _config.Save(); });

            _shopToggle = AddToggle(scenesCard, "ShopAdvisorToggle",
                "商店购牌性价比、免费卡优先与角色经济曲线评估",
                164f, _config.EnableShopAdvisor,
                v => { _config.EnableShopAdvisor = v; _config.Save(); });

            _combatToggle = AddToggle(scenesCard, "CombatAdvisorToggle",
                "战斗防/闪存活率、挑战击飞/反击风险与战斗牌边际收益",
                202f, _config.EnableCombatAdvisor,
                v => { _config.EnableCombatAdvisor = v; _config.Save(); });

            _moveToggle = AddToggle(scenesCard, "MoveAdvisorToggle",
                "掷骰后落点与岔路 3D 推荐 / 遥控骰子多岔路 2 步前瞻落点评分",
                240f, _config.EnableMoveAdvisor,
                v => { _config.EnableMoveAdvisor = v; _config.Save(); });

            // =================================================================
            // Card 4: Phase 2 ONNX Sidecar & Zero-PII Dataset Recorder
            // =================================================================
            GameObject mlCard = XingShuCenterPluginHost.CreateCard(content, "Card_AdvisorOnnx", 196f, accentHeader: false);

            Text mlTitle = XingShuCenterPluginHost.CreateLabel(
                mlCard, "OnnxTitle",
                "Phase 2 本地 ONNX 神经网络侧车与脱敏样本采集",
                16, TextPrimary, TextAnchor.MiddleLeft, FontStyle.Bold);
            PlaceTopLeft(mlTitle.rectTransform, new Vector2(20f, -12f), new Vector2(460f, 26f));

            _onnxToggle = AddToggle(mlCard, "OnnxSidecarToggle",
                $"连接本地 Phase 2 ONNX 指针网络侧车（{_config.SidecarHost}:{_config.SidecarPort}，离线自动回退规则）",
                50f, _config.EnableOnnxSidecar,
                v => { _config.EnableOnnxSidecar = v; _config.Save(); });

            _recordToggle = AddToggle(mlCard, "RecordFramesToggle",
                "录制脱敏决策帧到本地 decision_frames.jsonl（零 UID / 昵称 / 房间号）",
                88f, _config.RecordDecisionFrames,
                v => { _config.RecordDecisionFrames = v; _config.Save(); });

            _sidecarStatusText = XingShuCenterPluginHost.CreateLabel(
                mlCard, "SidecarStatus", "侧车状态：待机",
                12, TextSecondary, TextAnchor.MiddleLeft);
            PlaceStretchTop(_sidecarStatusText.rectTransform, 126f, 22f, 40f);

            Button reconnectBtn = XingShuCenterPluginHost.CreateButton(
                mlCard, "ReconnectSidecarBtn", "立即重连侧车",
                () =>
                {
                    _loopGetter?.Invoke()?.ForceReconnectSidecar();
                    Sync();
                }, 126f, 30f, 12);
            PlaceTopLeft(reconnectBtn.GetComponent<RectTransform>(), new Vector2(20f, -154f), new Vector2(126f, 30f));

            Button togglePanelBtn = XingShuCenterPluginHost.CreateButton(
                mlCard, "ToggleCopilotNowBtn", "唤出/隐藏局内副驾驶",
                () =>
                {
                    _loopGetter?.Invoke()?.ToggleCopilotVisibility();
                    Sync();
                }, 160f, 30f, 12);
            PlaceTopLeft(togglePanelBtn.GetComponent<RectTransform>(), new Vector2(158f, -154f), new Vector2(160f, 30f));

            Sync();
        }

        public void Sync()
        {
            _suppress = true;
            try
            {
                SetToggle(_enabledToggle, _config.Enabled);
                SetToggle(_hudToggle, _config.ShowHud);
                SetToggle(_badgesToggle, _config.ShowNativeBadges);
                SetToggle(_lockToggle, _config.CopilotLocked);
                SetToggle(_collapseToggle, _config.CopilotCollapsed);
                SetToggle(_boardTurnToggle, _config.EnableBoardTurnAdvisor);
                SetToggle(_targetToggle, _config.EnableTargetAdvisor);
                SetToggle(_chipToggle, _config.EnableChipAdvisor);
                SetToggle(_shopToggle, _config.EnableShopAdvisor);
                SetToggle(_combatToggle, _config.EnableCombatAdvisor);
                SetToggle(_moveToggle, _config.EnableMoveAdvisor);
                SetToggle(_onnxToggle, _config.EnableOnnxSidecar);
                SetToggle(_recordToggle, _config.RecordDecisionFrames);
                SetToggle(_starUpToggle, _config.PrioritizeStarUp);
                SetToggle(_skipMarkedToggle, _config.SkipAlreadyMarkedTargets);
                SetToggle(_teamCoopToggle, _config.TeamCoopPriority);
                SetToggle(_modalAutoCompactToggle, _config.ModalAutoCompact);

                if (_presetSummaryText != null)
                {
                    _presetSummaryText.text = "当前流派预设：" + Protocol.TacticalPolicyOptions.GetPresetShortName((Protocol.PlaystylePreset)_config.PlaystylePreset);
                }
                if (_clickModeSummaryText != null)
                {
                    _clickModeSummaryText.text = "副驾驶操作接入（仅手动点击生效，PVP自动降级预选）：" + AdvisorConfig.GetClickModeShortName(_config.CopilotClickMode);
                }

                if (_scaleSlider != null)
                {
                    _scaleSlider.SetValueWithoutNotify(_config.CopilotScale);
                }
                if (_scaleValueText != null)
                {
                    _scaleValueText.text = $"{Mathf.RoundToInt(_config.CopilotScale * 100f)}%";
                }

                var loop = _loopGetter != null ? _loopGetter() : null;
                if (_statusText != null)
                {
                    _statusText.text = "运行状态：" + (loop != null ? loop.LiveStatusSummary : "待机");
                }
                if (_sidecarStatusText != null)
                {
                    _sidecarStatusText.text = "侧车链路：" + (loop != null ? loop.SidecarStatusDetail : "未启用");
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

        private void AddSliderRow(
            GameObject card,
            string id,
            string labelText,
            float topY,
            float min,
            float max,
            float initial,
            Action<float> onChanged,
            out Slider slider,
            out Text valueText)
        {
            Text lbl = XingShuCenterPluginHost.CreateLabel(card, id + "Label", labelText, 12, TextPrimary, TextAnchor.MiddleLeft);
            PlaceTopLeft(lbl.rectTransform, new Vector2(20f, -topY), new Vector2(360f, 22f));

            valueText = XingShuCenterPluginHost.CreateLabel(
                card, id + "Value", $"{Mathf.RoundToInt(initial * 100f)}%",
                12, NumericAccent, TextAnchor.MiddleRight, FontStyle.Bold);
            PlaceTopRight(valueText.rectTransform, new Vector2(-20f, -topY), new Vector2(72f, 22f));

            slider = XingShuCenterPluginHost.CreateSlider(card, id + "Slider", min, max, initial, v =>
            {
                if (_suppress) return;
                onChanged?.Invoke(v);
            });
            RectTransform sRt = slider.GetComponent<RectTransform>();
            sRt.anchorMin = new Vector2(0f, 1f);
            sRt.anchorMax = new Vector2(1f, 1f);
            sRt.pivot = new Vector2(0.5f, 1f);
            sRt.anchoredPosition = new Vector2(0f, -(topY + 26f));
            sRt.sizeDelta = new Vector2(-40f, 26f);
        }

        private static void SetToggle(Toggle t, bool value)
        {
            if (t != null && t.isOn != value)
            {
                t.SetIsOnWithoutNotify(value);
            }
        }

        private static void PlaceTopLeft(RectTransform rt, Vector2 pos, Vector2 size)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
        }

        private static void PlaceTopRight(RectTransform rt, Vector2 pos, Vector2 size)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(1f, 1f);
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
