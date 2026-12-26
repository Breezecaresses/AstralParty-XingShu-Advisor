using System;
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
        public int CopilotActiveTab { get; set; } = 0; // 0=决策建议, 1=局势雷达, 2=快捷控制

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
