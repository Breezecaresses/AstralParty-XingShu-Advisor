using UnityEngine;
using XingShu.Advisor.Scanners;
using XingShu.Advisor.UI;
using XingShuRuntime.Engine;

namespace XingShu.Advisor
{
    /// <summary>
    /// Standalone external plugin for XingShu Core Engine v2 (PC + Android HybridCLR compatible).
    /// Drop compiled XingShu.Advisor.dll into `xingshu/plugins/` to load automatically.
    /// Strictly read-only tactical advisor: zero automated multiplayer clicking or packet injection.
    /// </summary>
    [XingShuPlugin(
        id: "xingshu.advisor",
        name: "星枢战术顾问",
        version: "0.1.0",
        author: "XingShu Team",
        description: "只读 AI 战术顾问：筹码三选一实测先验、商店购牌、战斗防闪/出牌精确推演、遥控选路与 Phase 2 本地 ONNX 侧车接入。",
        category: "战术辅助")]
    public sealed class AdvisorPlugin : IXingShuPlugin
    {
        public string Id => "xingshu.advisor";
        public string Name => "星枢战术顾问";
        public string Version => "0.1.0";
        public string Author => "XingShu Team";
        public string Description => "只读 AI 战术顾问（筹码/商店/战斗/选路 Top-K 高亮 + Phase 2 本地 ONNX 推理侧车）";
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
                subtitle: "筹码 / 商店 / 战斗 / 选路只读 AI 战术建议与本地 ONNX 侧车配置",
                order: 85,
                buildContent: _settings.Build,
                onSync: _settings.Sync);

            context.RegisterQuickAction(new XingShuQuickActionSpec
            {
                Id = "xingshu.advisor.toggle",
                Title = "战术顾问",
                Description = "开关星枢只读 AI 战术推荐与原生 Top-K 高亮",
                Icon = "◆",
                Order = 120,
                OnClick = () =>
                {
                    _config.Enabled = !_config.Enabled;
                    _config.Save();
                },
                IsActive = () => _config != null && _config.Enabled,
            });

            context.LogInfo("[XingShu.Advisor] Initialized v0.1.0 (Engine " + context.EngineVersion + ", Mobile=" + context.IsMobile + ")");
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
