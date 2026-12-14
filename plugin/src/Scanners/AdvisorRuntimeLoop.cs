using System;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.UI;

namespace XingShu.Advisor.Scanners
{
    /// <summary>
    /// Low-overhead (~6.5 Hz) read-only tactical loop attached to XingShu Core Engine's host GameObject.
    /// Zero blocking on main thread: computes instant Phase 1 advice immediately and upgrades seamlessly
    /// when an async Phase 2 ONNX sidecar reply arrives for the current DecisionFrame.
    /// </summary>
    public sealed class AdvisorRuntimeLoop : MonoBehaviour
    {
        private const float ScanIntervalSeconds = 0.15f;

        private AdvisorConfig _config;
        private AdvisorTcpClient _tcpClient;
        private DecisionRecorder _recorder;
        private readonly NativeHighlightOverlay _overlay = new NativeHighlightOverlay();
        private readonly AdvisorHudPanel _hud = new AdvisorHudPanel();

        private float _nextScanTime;
        private string _lastSubmittedSig = "";
        private DecisionKind _lastKind = DecisionKind.None;
        private AdvisorResult _lastResult;

        public string LiveStatusSummary
        {
            get
            {
                if (_config == null || !_config.Enabled) return "已关闭";
                string eng = _tcpClient != null ? _tcpClient.StatusText : "Phase 1 本地规则";
                string rec = (_recorder != null && _recorder.Enabled) ? $" · 已记录 {_recorder.RecordedCount} 帧" : "";
                string scene = _lastKind == DecisionKind.None ? "等待决策界面" : ("当前: " + _lastKind);
                return $"{eng} · {scene}{rec}";
            }
        }

        public void Setup(AdvisorConfig config, string pluginsDirectory)
        {
            _config = config;
            _recorder = new DecisionRecorder(pluginsDirectory);
            _tcpClient = new AdvisorTcpClient();
            ApplyConfig();
            if (_config != null)
            {
                _config.Changed += ApplyConfig;
            }
        }

        private void ApplyConfig()
        {
            if (_config == null) return;
            if (_recorder != null) _recorder.Enabled = _config.RecordDecisionFrames;
            _tcpClient?.Configure(_config.Enabled && _config.EnableOnnxSidecar, _config.SidecarHost, _config.SidecarPort, "0.1.0");
            if (!_config.Enabled)
            {
                ClearVisuals();
            }
        }

        private void Update()
        {
            if (_config == null || !_config.Enabled)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextScanTime) return;
            _nextScanTime = now + ScanIntervalSeconds;

            try
            {
                ScanContext scan = GameStateReader.ScanActiveDecision(_config);
                if (scan == null || scan.Frame == null || scan.Frame.Kind == DecisionKind.None)
                {
                    if (_lastKind != DecisionKind.None)
                    {
                        _lastKind = DecisionKind.None;
                        _lastResult = null;
                        _lastSubmittedSig = "";
                        ClearVisuals();
                    }
                    return;
                }

                DecisionFrame frame = scan.Frame;
                _lastKind = frame.Kind;

                if (_config.EnableOnnxSidecar && _tcpClient != null &&
                    !string.Equals(frame.Signature, _lastSubmittedSig, StringComparison.Ordinal))
                {
                    _lastSubmittedSig = frame.Signature ?? "";
                    _tcpClient.SubmitFrame(frame);
                }

                AdvisorResult p2 = null;
                if (_config.EnableOnnxSidecar && _tcpClient != null)
                {
                    _tcpClient.TryGetLatestResult(frame.Signature, out p2);
                }

                AdvisorResult result = TacticalEngine.Evaluate(frame, p2);
                _lastResult = result;

                _overlay.Render(scan, result, _config.ShowNativeBadges);
                _hud.Render(result, _tcpClient != null ? _tcpClient.StatusText : "Phase 1 本地规则", _config.ShowHud);
                _recorder?.RecordIfNew(frame, result);
            }
            catch
            {
                // Fault isolation: never disrupt game main loop
            }
        }

        private void ClearVisuals()
        {
            _overlay.Clear();
            _hud.Hide();
        }

        public void Teardown()
        {
            if (_config != null) _config.Changed -= ApplyConfig;
            _overlay.Clear();
            _hud.Dispose();
            _tcpClient?.Dispose();
            _tcpClient = null;
        }

        private void OnDestroy()
        {
            Teardown();
        }
    }
}
