using System.Collections.Generic;
using UnityEngine;
using XingShu.Advisor.Scanners;
using XingShu.Advisor.UI;
using XingShuRuntime.Engine;

namespace XingShu.Advisor
{
    /// <summary>
    /// Standalone external plugin for XingShu Core Engine v2 (PC + Android HybridCLR compatible).
    /// Supports in-game hot-reload (<see cref="IXingShuHotReloadablePlugin"/>) and dual-skin
    /// Pure Glass / Native Game UI settings via <see cref="XingShuRuntime.UI.XingShuCenterPluginHost"/>.
    /// Strictly read-only tactical copilot: zero automated multiplayer clicking or packet injection.
    /// </summary>
    [XingShuPlugin(
        id: "xingshu.advisor",
        name: "星枢战术顾问",
        version: "0.2.0",
        author: "XingShu Team",
        description: "只读 AI 战术副驾驶：星枢双皮肤设置页 + 局内漫画风副驾驶操作界面（主回合建议/1–6落点雷达/怪物威胁/快捷控制）+ 筹码/商店/战斗/选路 Top-K 高亮 + Phase 2 本地 ONNX 侧车。",
        category: "战术辅助")]
    public sealed class AdvisorPlugin : IXingShuPlugin, IXingShuHotReloadablePlugin
    {
        public string Id => "xingshu.advisor";
        public string Name => "星枢战术顾问";
        public string Version => "0.2.0";
        public string Author => "XingShu Team";
        public string Description => "只读 AI 战术副驾驶（局内副驾驶界面 + 筹码/商店/战斗/选路 Top-K 高亮 + Phase 2 ONNX 侧车）";
        public string Category => "战术辅助";

        private AdvisorConfig _config;
        private AdvisorRuntimeLoop _loop;
        private AdvisorSettingsBuilder _settings;

        public void Initialize(IXingShuPluginContext context)
        {
            if (context == null) return;

            _config = new AdvisorConfig(context.Config);
            _loop = context.AddComponent<AdvisorRuntimeLoop>();
            _loop.Setup(_config, context.PluginsDirectory);

            _settings = new AdvisorSettingsBuilder(_config, () => _loop);
            context.RegisterSimplePage(
                id: "xingshu.advisor.settings",
                title: "战术顾问",
                category: "扩展插件",
                subtitle: "局内副驾驶操作界面 · 筹码/商店/战斗/选路只读 AI 战术推荐与 Phase 2 ONNX 侧车",
                order: 85,
                buildContent: _settings.Build,
                onSync: _settings.Sync);

            context.RegisterQuickAction(new XingShuQuickActionSpec
            {
                Id = "xingshu.advisor.copilot",
                Title = "战术副驾驶",
                Description = "快速显示或暂隐局内星枢副驾驶操作面板",
                Icon = "◆",
                Order = 120,
                OnClick = () =>
                {
                    _loop?.ToggleCopilotVisibility();
                    _settings?.Sync();
                },
                IsActive = () => _config != null && _config.Enabled && _config.ShowHud && (_loop == null || !_loop.IsSessionHidden),
            });

            context.LogInfo("[XingShu.Advisor] Initialized v0.2.0 (Engine " + context.EngineVersion + ", Mobile=" + context.IsMobile + ")");
        }

        public void CaptureHotReloadState(IDictionary<string, string> state)
        {
            if (state == null || _loop == null) return;
            state["session_hidden"] = _loop.IsSessionHidden ? "1" : "0";
        }

        public void RestoreHotReloadState(IDictionary<string, string> state)
        {
            if (state == null || _loop == null) return;
            if (state.TryGetValue("session_hidden", out string v) && v == "1")
            {
                _loop.SetSessionHidden(true);
            }
        }

        public void Shutdown()
        {
            if (_loop != null)
            {
                _loop.Teardown();
                Object.Destroy(_loop);
                _loop = null;
            }
        }
    }
}
