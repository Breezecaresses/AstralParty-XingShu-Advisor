using System;
using XingShuRuntime.Engine;

namespace XingShu.Advisor
{
    public sealed class AdvisorConfig
    {
        private readonly IXingShuConfigStore _store;

        public bool Enabled { get; set; } = true;
        public bool ShowHud { get; set; } = true;
        public bool ShowNativeBadges { get; set; } = true;
        public bool EnableChipAdvisor { get; set; } = true;
        public bool EnableShopAdvisor { get; set; } = true;
        public bool EnableCombatAdvisor { get; set; } = true;
        public bool EnableMoveAdvisor { get; set; } = true;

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
            EnableChipAdvisor = _store.GetBool("enable_chip", true);
            EnableShopAdvisor = _store.GetBool("enable_shop", true);
            EnableCombatAdvisor = _store.GetBool("enable_combat", true);
            EnableMoveAdvisor = _store.GetBool("enable_move", true);
            EnableOnnxSidecar = _store.GetBool("enable_onnx_sidecar", false);
            SidecarHost = _store.GetString("sidecar_host", "127.0.0.1");
            if (string.IsNullOrWhiteSpace(SidecarHost)) SidecarHost = "127.0.0.1";
            int port = _store.GetInt("sidecar_port", 47820);
            SidecarPort = (port >= 1024 && port <= 65535) ? port : 47820;
            RecordDecisionFrames = _store.GetBool("record_frames", false);
        }

        public void Save()
        {
            if (_store != null)
            {
                _store.SetBool("enabled", Enabled);
                _store.SetBool("show_hud", ShowHud);
                _store.SetBool("show_native_badges", ShowNativeBadges);
                _store.SetBool("enable_chip", EnableChipAdvisor);
                _store.SetBool("enable_shop", EnableShopAdvisor);
                _store.SetBool("enable_combat", EnableCombatAdvisor);
                _store.SetBool("enable_move", EnableMoveAdvisor);
                _store.SetBool("enable_onnx_sidecar", EnableOnnxSidecar);
                _store.SetString("sidecar_host", SidecarHost);
                _store.SetInt("sidecar_port", SidecarPort);
                _store.SetBool("record_frames", RecordDecisionFrames);
                _store.Save();
            }
            Changed?.Invoke();
        }
    }
}
