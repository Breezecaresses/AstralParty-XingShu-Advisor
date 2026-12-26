using System;
using XingShu.Advisor.Protocol;
using XingShuRuntime.Engine;

namespace XingShu.Advisor
{
    public sealed class AdvisorConfig
    {
        public const float DefaultPosX = 0.78f;
        public const float DefaultPosY = 0.27f;
        public const float DefaultScale = 1.0f;
        public const float MinScale = 0.70f;
        public const float MaxScale = 1.45f;

        private readonly IXingShuConfigStore _store;

        public bool Enabled { get; set; } = true;
        public bool ShowHud { get; set; } = true;
        public bool ShowNativeBadges { get; set; } = true;
        public bool EnableBoardTurnAdvisor { get; set; } = true;
        public bool EnableTargetAdvisor { get; set; } = true;
        public bool EnableChipAdvisor { get; set; } = true;
        public bool EnableShopAdvisor { get; set; } = true;
        public bool EnableCombatAdvisor { get; set; } = true;
        public bool EnableMoveAdvisor { get; set; } = true;

        // In-game Copilot UI layout preferences
        public float CopilotPosX { get; set; } = DefaultPosX;
        public float CopilotPosY { get; set; } = DefaultPosY;
        public float CopilotScale { get; set; } = DefaultScale;
        public bool CopilotLocked { get; set; } = false;
        public bool CopilotCollapsed { get; set; } = false;
        public int CopilotActiveTab { get; set; } = 0; // 0=决策建议, 1=局势雷达, 2=玩法设置

        // Gameplay strategy & safe user-initiated operation bridge preferences (v0.5.0)
        public int PlaystylePreset { get; set; } = 0; // 0=稳健升星, 1=疯狂攻坚, 2=激进速推, 3=团队保排
        public bool PrioritizeStarUp { get; set; } = true;
        public bool SkipAlreadyMarkedTargets { get; set; } = true;
        public bool TeamCoopPriority { get; set; } = true;
        public bool ModalAutoCompact { get; set; } = true;
        public int CopilotClickMode { get; set; } = 1; // 0=纯高亮聚焦, 1=点选同步预选/预览(手动确认), 2=含PVE手动点执行

        public TacticalPolicyOptions ToPolicyOptions()
        {
            var preset = (PlaystylePreset >= 0 && PlaystylePreset <= 3)
                ? (Protocol.PlaystylePreset)PlaystylePreset
                : Protocol.PlaystylePreset.BalancedStarFirst;
            return new TacticalPolicyOptions
            {
                Preset = preset,
                PrioritizeStarUp = PrioritizeStarUp,
                SkipAlreadyMarkedTargets = SkipAlreadyMarkedTargets,
                TeamCoopPriority = TeamCoopPriority,
            };
        }

        public static string GetClickModeShortName(int mode)
        {
            switch (mode)
            {
                case 0: return "纯高亮聚焦";
                case 2: return "预选+PVE点执";
                default: return "点选预选(推荐)";
            }
        }

        // Phase 2 ONNX local sidecar (optional; falls back cleanly to Phase 1 when offline)
        public bool EnableOnnxSidecar { get; set; } = false;
        public string SidecarHost { get; set; } = "127.0.0.1";
        public int SidecarPort { get; set; } = 47820;

        // Optional local privacy-safe decision_frames.jsonl recorder (default OFF)
        public bool RecordDecisionFrames { get; set; } = false;

        public event Action Changed;

        public AdvisorConfig(IXingShuConfigStore store)
        {
            _store = store;
            Load();
        }

        public void Load()
        {
            if (_store == null) return;
            Enabled = _store.GetBool("enabled", true);
            ShowHud = _store.GetBool("show_hud", true);
            ShowNativeBadges = _store.GetBool("show_native_badges", true);
            EnableBoardTurnAdvisor = _store.GetBool("enable_board_turn", true);
            EnableTargetAdvisor = _store.GetBool("enable_target", true);
            EnableChipAdvisor = _store.GetBool("enable_chip", true);
            EnableShopAdvisor = _store.GetBool("enable_shop", true);
            EnableCombatAdvisor = _store.GetBool("enable_combat", true);
            EnableMoveAdvisor = _store.GetBool("enable_move", true);

            CopilotPosX = Clamp01(_store.GetFloat("copilot_pos_x", DefaultPosX), DefaultPosX);
            CopilotPosY = Clamp01(_store.GetFloat("copilot_pos_y", DefaultPosY), DefaultPosY);
            CopilotScale = ClampRange(_store.GetFloat("copilot_scale", DefaultScale), MinScale, MaxScale, DefaultScale);
            CopilotLocked = _store.GetBool("copilot_locked", false);
            CopilotCollapsed = _store.GetBool("copilot_collapsed", false);
            int tab = _store.GetInt("copilot_tab", 0);
            CopilotActiveTab = (tab >= 0 && tab <= 2) ? tab : 0;

            int preset = _store.GetInt("playstyle_preset", 0);
            PlaystylePreset = (preset >= 0 && preset <= 3) ? preset : 0;
            PrioritizeStarUp = _store.GetBool("prioritize_star_up", true);
            SkipAlreadyMarkedTargets = _store.GetBool("skip_already_marked", true);
            TeamCoopPriority = _store.GetBool("team_coop_priority", true);
            ModalAutoCompact = _store.GetBool("modal_auto_compact", true);
            int clickMode = _store.GetInt("copilot_click_mode", 1);
            CopilotClickMode = (clickMode >= 0 && clickMode <= 2) ? clickMode : 1;

            EnableOnnxSidecar = _store.GetBool("enable_onnx_sidecar", false);
            SidecarHost = _store.GetString("sidecar_host", "127.0.0.1");
            if (string.IsNullOrWhiteSpace(SidecarHost)) SidecarHost = "127.0.0.1";
            int port = _store.GetInt("sidecar_port", 47820);
            SidecarPort = (port >= 1024 && port <= 65535) ? port : 47820;
            RecordDecisionFrames = _store.GetBool("record_frames", false);
        }

        public void Save()
        {
            CopilotPosX = Clamp01(CopilotPosX, DefaultPosX);
            CopilotPosY = Clamp01(CopilotPosY, DefaultPosY);
            CopilotScale = ClampRange(CopilotScale, MinScale, MaxScale, DefaultScale);
            if (CopilotActiveTab < 0 || CopilotActiveTab > 2) CopilotActiveTab = 0;
            if (PlaystylePreset < 0 || PlaystylePreset > 3) PlaystylePreset = 0;
            if (CopilotClickMode < 0 || CopilotClickMode > 2) CopilotClickMode = 1;

            if (_store != null)
            {
                _store.SetBool("enabled", Enabled);
                _store.SetBool("show_hud", ShowHud);
                _store.SetBool("show_native_badges", ShowNativeBadges);
                _store.SetBool("enable_board_turn", EnableBoardTurnAdvisor);
                _store.SetBool("enable_target", EnableTargetAdvisor);
                _store.SetBool("enable_chip", EnableChipAdvisor);
                _store.SetBool("enable_shop", EnableShopAdvisor);
                _store.SetBool("enable_combat", EnableCombatAdvisor);
                _store.SetBool("enable_move", EnableMoveAdvisor);

                _store.SetFloat("copilot_pos_x", CopilotPosX);
                _store.SetFloat("copilot_pos_y", CopilotPosY);
                _store.SetFloat("copilot_scale", CopilotScale);
                _store.SetBool("copilot_locked", CopilotLocked);
                _store.SetBool("copilot_collapsed", CopilotCollapsed);
                _store.SetInt("copilot_tab", CopilotActiveTab);

                _store.SetInt("playstyle_preset", PlaystylePreset);
                _store.SetBool("prioritize_star_up", PrioritizeStarUp);
                _store.SetBool("skip_already_marked", SkipAlreadyMarkedTargets);
                _store.SetBool("team_coop_priority", TeamCoopPriority);
                _store.SetBool("modal_auto_compact", ModalAutoCompact);
                _store.SetInt("copilot_click_mode", CopilotClickMode);

                _store.SetBool("enable_onnx_sidecar", EnableOnnxSidecar);
                _store.SetString("sidecar_host", SidecarHost);
                _store.SetInt("sidecar_port", SidecarPort);
                _store.SetBool("record_frames", RecordDecisionFrames);
                _store.Save();
            }
            Changed?.Invoke();
        }

        public void ResetCopilotLayout()
        {
            CopilotPosX = DefaultPosX;
            CopilotPosY = DefaultPosY;
            CopilotScale = DefaultScale;
            CopilotLocked = false;
            CopilotCollapsed = false;
            Save();
        }

        public void ResetDefaults()
        {
            Enabled = true;
            ShowHud = true;
            ShowNativeBadges = true;
            EnableBoardTurnAdvisor = true;
            EnableTargetAdvisor = true;
            EnableChipAdvisor = true;
            EnableShopAdvisor = true;
            EnableCombatAdvisor = true;
            EnableMoveAdvisor = true;
            CopilotPosX = DefaultPosX;
            CopilotPosY = DefaultPosY;
            CopilotScale = DefaultScale;
            CopilotLocked = false;
            CopilotCollapsed = false;
            CopilotActiveTab = 0;
            PlaystylePreset = 0;
            PrioritizeStarUp = true;
            SkipAlreadyMarkedTargets = true;
            TeamCoopPriority = true;
            ModalAutoCompact = true;
            CopilotClickMode = 1;
            Save();
        }

        private static float Clamp01(float v, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        private static float ClampRange(float v, float min, float max, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < min ? min : (v > max ? max : v);
        }
    }
}
