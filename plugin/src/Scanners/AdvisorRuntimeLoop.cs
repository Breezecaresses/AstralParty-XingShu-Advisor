using System;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.UI;

namespace XingShu.Advisor.Scanners
{
    /// <summary>
    /// Low-overhead (~6.5 Hz) read-only tactical loop attached to XingShu Core Engine's host GameObject.
    /// Drives BOTH:
    ///   1) Modal decision overlays &amp; Phase 2 ONNX inference (Relic / Shop / Fight / RemoteDice)
    ///   2) Live main-board Tactical Copilot UI (turn action queue, 1..6 landing radar, monster threats, quick controls)
    /// Zero blocking on main thread; automatically hides outside active matches.
    /// </summary>
    public sealed class AdvisorRuntimeLoop : MonoBehaviour
    {
        private const float ScanIntervalSeconds = 0.15f;

        private AdvisorConfig _config;
        private AdvisorTcpClient _tcpClient;
        private DecisionRecorder _recorder;
        private readonly NativeHighlightOverlay _overlay = new NativeHighlightOverlay();
        private AdvisorCopilotPanel _copilot;

        private float _nextScanTime;
        private string _lastSubmittedSig = "";
        private string _lastPopupSig = "";
        private DecisionKind _lastKind = DecisionKind.None;
        private string _lastBoardPhase = "";
        private string _lastHeroTag = "";
        private string _lastWinRateTag = "";
        private bool _sessionHidden;
        private long _lastSessionRoomId;

        private int _focusedPopupIndex = -1;
        private string _focusedTurnKey = "";
        private ScanContext _latestPopupScan;
        private BoardTurnScanContext _latestBoardScan;

        public bool IsSessionHidden => _sessionHidden;

        public string SidecarStatusDetail => _tcpClient != null ? _tcpClient.StatusText : "未启用（Phase 1 本地规则）";

        public string LiveStatusSummary
        {
            get
            {
                if (_config == null || !_config.Enabled) return "已关闭";
                string eng = _tcpClient != null ? _tcpClient.StatusText : "Phase 1 本地规则";
                string rec = (_recorder != null && _recorder.Enabled) ? $" · 已录 {_recorder.RecordedCount} 帧" : "";
                string scene = _lastKind != DecisionKind.None
                    ? ("决策: " + _lastKind)
                    : (!string.IsNullOrEmpty(_lastBoardPhase) ? ("对局: " + _lastBoardPhase) : "等待进入对局");
                string heroPart = !string.IsNullOrEmpty(_lastHeroTag) ? (" · " + _lastHeroTag) : "";
                string wrPart = !string.IsNullOrEmpty(_lastWinRateTag) ? (" · " + _lastWinRateTag) : "";
                string hid = _sessionHidden ? " · 浮窗已暂隐" : "";
                return $"{eng} · {scene}{heroPart}{wrPart}{rec}{hid}";
            }
        }

        public void Setup(AdvisorConfig config, string pluginsDirectory)
        {
            _config = config;
            _recorder = new DecisionRecorder(pluginsDirectory);
            _tcpClient = new AdvisorTcpClient();
            _copilot = new AdvisorCopilotPanel(
                _config,
                onReconnectSidecar: ForceReconnectSidecar,
                onSessionHide: () => SetSessionHidden(true),
                onActionRequested: HandleCopilotActionRequested);

            ApplyConfig();
            if (_config != null)
            {
                _config.Changed += ApplyConfig;
            }
        }

        public void SetSessionHidden(bool hidden)
        {
            _sessionHidden = hidden;
            _nextScanTime = 0f;
            if (hidden)
            {
                _copilot?.Hide();
            }
            else
            {
                _copilot?.ForceRefresh();
            }
        }

        public void ToggleCopilotVisibility()
        {
            if (_config == null) return;
            if (!_config.Enabled)
            {
                _config.Enabled = true;
                _config.ShowHud = true;
                _sessionHidden = false;
                _config.Save();
                return;
            }
            if (!_config.ShowHud)
            {
                _config.ShowHud = true;
                _sessionHidden = false;
                _config.Save();
                return;
            }
            SetSessionHidden(!_sessionHidden);
        }

        private void HandleCopilotActionRequested(int popupIdx, string turnKey, bool allowPveExecute)
        {
            _focusedPopupIndex = popupIdx;
            _focusedTurnKey = turnKey ?? "";
            _nextScanTime = 0f;

            if (_config == null || _config.CopilotClickMode <= 0) return;

            string feedback = "";
            if (popupIdx >= 0 && _latestPopupScan != null)
            {
                feedback = CopilotActionBridge.HandlePopupActionClick(
                    _latestPopupScan, popupIdx, _config.CopilotClickMode, allowPveExecute);
            }
            else if (!string.IsNullOrEmpty(turnKey) && _latestBoardScan != null)
            {
                feedback = CopilotActionBridge.HandleBoardTurnClick(
                    _latestBoardScan, turnKey, _config.CopilotClickMode, allowPveExecute);
            }

            if (!string.IsNullOrEmpty(feedback))
            {
                _copilot?.SetActionFeedback(feedback);
            }
        }

        public void ForceReconnectSidecar()
        {
            if (_config == null || _tcpClient == null) return;
            if (!_config.EnableOnnxSidecar)
            {
                _config.EnableOnnxSidecar = true;
                _config.Save();
                return;
            }
            _tcpClient.Configure(false, _config.SidecarHost, _config.SidecarPort, "0.5.0");
            _tcpClient.Configure(true, _config.SidecarHost, _config.SidecarPort, "0.5.0");
            _lastSubmittedSig = "";
            _nextScanTime = 0f;
        }

        private void ApplyConfig()
        {
            if (_config == null) return;
            if (_recorder != null) _recorder.Enabled = _config.RecordDecisionFrames;
            _tcpClient?.Configure(_config.Enabled && _config.EnableOnnxSidecar, _config.SidecarHost, _config.SidecarPort, "0.5.0");
            _copilot?.ForceRefresh();
            _nextScanTime = 0f;
            if (!_config.Enabled)
            {
                ClearVisuals();
            }
        }

        private void Update()
        {
            if (_config == null || !_config.Enabled) return;

            float now = Time.unscaledTime;
            if (now < _nextScanTime) return;
            _nextScanTime = now + ScanIntervalSeconds;

            try
            {
                bool inBattle = GameStateReader.TryGetBattleContext(out GComponent battleRoot, out long roomId);
                if (inBattle && roomId > 0L && roomId != _lastSessionRoomId)
                {
                    _lastSessionRoomId = roomId;
                    _sessionHidden = false;
                    _focusedPopupIndex = -1;
                    _focusedTurnKey = "";
                    _copilot?.ClearFocus();
                    MatchWinRateEstimator.ResetMatchTracking(roomId);
                }

                TacticalPolicyOptions policy = _config.ToPolicyOptions();

                // 1) Scan modal decision windows first (Fight / FillingStation / Target / Relic / Shop / RemoteDice / Fork)
                ScanContext popupScan = GameStateReader.ScanActiveDecision(_config);
                _latestPopupScan = popupScan;
                AdvisorResult popupResult = null;
                if (popupScan?.Frame != null && popupScan.Frame.Kind != DecisionKind.None)
                {
                    DecisionFrame frame = popupScan.Frame;
                    _lastKind = frame.Kind;

                    if (!string.Equals(frame.Signature, _lastPopupSig, StringComparison.Ordinal))
                    {
                        _lastPopupSig = frame.Signature ?? "";
                        _focusedPopupIndex = -1;
                        _copilot?.ClearFocus();
                    }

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

                    popupResult = TacticalEngine.Evaluate(frame, p2, policy);
                    _recorder?.RecordIfNew(frame, popupResult);
                }
                else
                {
                    _lastKind = DecisionKind.None;
                    _lastPopupSig = "";
                    _lastSubmittedSig = "";
                }

                // 2) Scan live main-board turn state whenever in an active battle
                BoardTurnScanContext boardScan = null;
                BoardTurnPlan boardPlan = null;
                if (inBattle && _config.EnableBoardTurnAdvisor)
                {
                    boardScan = GameStateReader.ScanBoardTurn(_config);
                    _latestBoardScan = boardScan;
                    if (boardScan?.Snapshot != null)
                    {
                        boardPlan = BoardTurnAdvisor.Evaluate(boardScan.Snapshot, policy);
                        _lastBoardPhase = boardPlan.PhaseLabel;
                        _lastHeroTag = boardPlan.HeroTag;
                        _lastWinRateTag = boardPlan.WinRate != null
                            ? $"{boardPlan.WinRate.ModeLabel}{boardPlan.WinRate.Percent}%"
                            : "";
                    }
                    else
                    {
                        _lastBoardPhase = "";
                        _lastHeroTag = "";
                        _lastWinRateTag = "";
                    }
                }
                else
                {
                    _latestBoardScan = null;
                    _lastBoardPhase = "";
                    _lastHeroTag = "";
                    _lastWinRateTag = "";
                }

                // 3) Render Native Highlight Overlay (popup takes precedence over main-turn hand badge)
                if (popupResult != null)
                {
                    _overlay.RenderPopup(popupScan, popupResult, _config.ShowNativeBadges, _focusedPopupIndex);
                }
                else if (boardPlan != null && boardScan != null)
                {
                    _overlay.RenderBoardTurn(boardScan, boardPlan, _config.ShowNativeBadges, _focusedTurnKey);
                }
                else
                {
                    _overlay.Clear();
                }

                // 4) Render In-Game Tactical Copilot UI panel
                bool hasAnyActiveState = popupResult != null || boardPlan != null;
                bool showCopilot = hasAnyActiveState && _config.ShowHud && !_sessionHidden;
                bool elevateModal = popupResult != null && popupScan != null && !popupScan.IsWorldOverlayOnly;
                bool isPveMode = popupScan != null ? popupScan.IsPveMode : (boardScan != null && boardScan.IsPveMode);
                _copilot?.Render(
                    preferredContainer: battleRoot,
                    elevateAbovePopups: elevateModal,
                    popupSortingOrder: popupScan != null ? popupScan.WindowSortingOrder : 0,
                    isPveMode: isPveMode,
                    popupResult: popupResult,
                    turnPlan: boardPlan,
                    sidecarStatus: SidecarStatusDetail,
                    recordedFrames: _recorder != null ? _recorder.RecordedCount : 0,
                    visible: showCopilot);
            }
            catch
            {
                // Fault isolation: never disrupt game main loop
            }
        }

        private void ClearVisuals()
        {
            _overlay.Clear();
            _copilot?.Hide();
        }

        public void Teardown()
        {
            if (_config != null) _config.Changed -= ApplyConfig;
            _overlay.Clear();
            _copilot?.Dispose();
            _copilot = null;
            _tcpClient?.Dispose();
            _tcpClient = null;
        }

        private void OnDestroy()
        {
            Teardown();
        }
    }
}
