using System.IO;
using JxpdPve;
using UnityEngine;
using XingShuRuntime.Engine;

namespace XingShu.OfflinePve.Plugin
{
    /// <summary>
    /// Standalone external plugin for XingShu Core Engine v2 (PC Steam CN r232).
    /// Runs local zero-C2S offline 82016 (异变图书馆) PVE with zero __data/IL patching,
    /// fixes critical offline bugs (chip weights / MoveAgain / fair 1d6 / full RPC cleanup),
    /// and embeds a strictly local-offline AI Self-Play Driver + zero-PII RL episode recorder.
    /// </summary>
    [XingShuPlugin(
        id: "xingshu.offline_pve",
        name: "星枢离线单机PVE",
        version: "0.1.1",
        author: "XingShu Team",
        description: "零联网本地离线 82016 异变图书馆单机引擎（修复三选一权重/疾行再动/公平骰/退出还原/S2C递归保护）+ 仅限本地离线房生效的 AI 自博弈训练与轨迹采集。",
        category: "扩展玩法")]
    public sealed class OfflinePvePlugin : IXingShuPlugin
    {
        public string Id => "xingshu.offline_pve";
        public string Name => "星枢离线单机PVE";
        public string Version => "0.1.1";
        public string Author => "XingShu Team";
        public string Description => "本地离线 82016 异变图书馆单机引擎与离线 AI 自博弈轨迹采集";
        public string Category => "扩展玩法";

        private OfflinePveConfig _config;
        private OfflineAiDriver _driver;
        private OfflinePveSettingsBuilder _settings;

        public void Initialize(IXingShuPluginContext context)
        {
            if (context == null) return;

            if (!string.IsNullOrEmpty(context.PluginsDirectory))
            {
                PveLog.SetBaseDir(Path.Combine(context.PluginsDirectory, "XingShu.OfflinePve"));
            }

            _config = new OfflinePveConfig(context.Config, context.PluginsDirectory);
            _driver = context.AddComponent<OfflineAiDriver>();
            _driver.Setup(_config);

            _settings = new OfflinePveSettingsBuilder(_config, () => _driver);
            context.RegisterSimplePage(
                id: "xingshu.offline_pve.settings",
                title: "离线单机PVE",
                category: "扩展插件",
                subtitle: "零联网 82016 异变图书馆 · 快速开局 / 4席手动 / 本地离线 AI 自博弈训练与轨迹采集",
                order: 86,
                buildContent: _settings.Build,
                onSync: _settings.Sync);

            context.RegisterQuickAction(new XingShuQuickActionSpec
            {
                Id = "xingshu.offline_pve.quickstart",
                Title = "离线82016",
                Description = "在游戏大厅一键快速开启本地离线 82016（若已在离线房内则结束返回大厅）",
                Icon = "⚔",
                Order = 121,
                OnClick = () =>
                {
                    if (OfflineAiDriver.IsSafeLocalOfflineRoom())
                        _driver?.AbortSession();
                    else
                        _driver?.StartQuickSession();
                    _settings?.Sync();
                },
                IsActive = () => OfflineAiDriver.IsSafeLocalOfflineRoom(),
            });

            context.LogInfo("[XingShu.OfflinePve] Initialized v0.1.1 (Engine " + context.EngineVersion + ", log=" + PveLog.Path + ")");
        }

        public void Shutdown()
        {
            if (_driver != null)
            {
                _driver.Teardown();
                Object.Destroy(_driver);
                _driver = null;
            }
            PveManager.UninstallAllOfflineHooks();
            Time.timeScale = 1f;
        }
    }
}
