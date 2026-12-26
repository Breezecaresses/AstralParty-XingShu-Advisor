using System;
using System.Collections.Generic;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// v0.5.0 In-game Tactical Copilot UI ("星枢副驾驶") in XingShu r8.93 comic-sticker style.
    /// Upgrades:
    ///   - Zero-obstruction modal auto-compact bar docked cleanly at top-right (y=6px) whenever wide
    ///     modals (ShopBuy / ChipSelect / TargetSelect / Fight / FillingStation) are open, so [购买! -0],
    ///     [你的星币], and [星币转账] are NEVER covered! Clicking '+' expands on demand at top-right.
    ///   - Safe user-initiated Copilot Operation Bridge: clicking a suggestion card focuses highlight AND
    ///     stages native selection / previews 3D fork arrow (or optional PVE-only manual click-to-execute).
    ///   - Upgraded 3rd tab [玩法设置] with 1-click Playstyle Presets (稳健升星 / 疯狂攻坚 / 激进速推 /
    ///     团队保排), Star-Up / Skip-Marked / Team-Coop / Anti-Obstruction toggles, and Click-Mode switch.
    /// </summary>
    public sealed class AdvisorCopilotPanel
    {
        private const float PanelWidth = 340f;
        private const float HeaderHeight = 50f;
        private const float TabRowHeight = 25f;
        private const float ScreenMargin = 8f;

        private readonly AdvisorConfig _config;
        private readonly Action _onReconnectSidecar;
        private readonly Action _onSessionHide;
        private readonly Action<int, string, bool> _onActionRequested;

        private GComponent _hostContainer;
        private GComponent _root;
        private GComponent _contentLayer;
        private float _panelW = PanelWidth;
        private float _panelH = 240f;
        private bool _dragging;
        private bool _dockTopRightSafe;
        private bool _modalExpandedOverride;
        private string _lastModalSig = "";
        private string _lastRenderSig = "";
        private int _focusedPopupIndex = -1;
        private string _focusedTurnKey = "";
        private string _actionFeedback = "";
        private float _actionFeedbackUntil;

        public AdvisorCopilotPanel(
            AdvisorConfig config,
            Action onReconnectSidecar,
            Action onSessionHide,
            Action<int, string, bool> onActionRequested)
        {
            _config = config;
            _onReconnectSidecar = onReconnectSidecar;
            _onSessionHide = onSessionHide;
            _onActionRequested = onActionRequested;
        }

        public void SetActionFeedback(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            _actionFeedback = message;
            _actionFeedbackUntil = Time.unscaledTime + 3.2f;
            _lastRenderSig = "";
        }

        public void Render(
            GComponent preferredContainer,
            bool elevateAbovePopups,
            int popupSortingOrder,
            bool isPveMode,
            AdvisorResult popupResult,
            BoardTurnPlan turnPlan,
            string sidecarStatus,
            int recordedFrames,
            bool visible)
        {
            if (!visible || _config == null || !_config.Enabled || !_config.ShowHud)
            {
                Hide();
                return;
            }

            GComponent targetHost = elevateAbovePopups ? GRoot.inst : (preferredContainer ?? GRoot.inst);
            if (targetHost == null || targetHost.isDisposed || targetHost.width < 320f || targetHost.height < 240f)
            {
                Hide();
                return;
            }

            bool hasPopup = popupResult != null && popupResult.Kind != DecisionKind.None && popupResult.Ranked.Count > 0;
            bool hasTurn = turnPlan != null && !string.IsNullOrEmpty(turnPlan.Signature);
            if (!hasPopup && !hasTurn)
            {
                Hide();
                return;
            }

            // Reset temporary modal expand override whenever a new modal window opens or closes
            string modalKey = hasPopup ? (popupResult.Kind.ToString() + ":" + (popupResult.FrameSignature ?? "")) : "";
            if (!string.Equals(modalKey, _lastModalSig, StringComparison.Ordinal))
            {
                bool kindChanged = !hasPopup || !_lastModalSig.StartsWith(popupResult.Kind.ToString() + ":", StringComparison.Ordinal);
                _lastModalSig = modalKey;
                if (kindChanged)
                {
                    _modalExpandedOverride = false;
                }
            }

            bool isWideModal = hasPopup
                && popupResult.Kind != DecisionKind.ForkRoute
                && (popupResult.Kind == DecisionKind.ShopBuy
                    || popupResult.Kind == DecisionKind.ChipSelect
                    || popupResult.Kind == DecisionKind.TargetSelect
                    || popupResult.Kind == DecisionKind.FightChallenge
                    || popupResult.Kind == DecisionKind.FightCard
                    || popupResult.Kind == DecisionKind.FightDefendDodge
                    || popupResult.Kind == DecisionKind.FillingStation);

            bool autoCompactModal = isWideModal && _config.ModalAutoCompact && !_modalExpandedOverride;
            bool effectiveCollapsed = _config.CopilotCollapsed || autoCompactModal;
            _dockTopRightSafe = isWideModal && _config.ModalAutoCompact;

            int desiredOrder = elevateAbovePopups ? Math.Max(2200, popupSortingOrder + 50) : 45;
            EnsureAttached(targetHost, desiredOrder);
            if (_root == null || _root.isDisposed) return;
            _root.visible = true;
            _root.draggable = !_config.CopilotLocked && !_dockTopRightSafe;

            int activeTab = _config.CopilotActiveTab;
            int effectiveTab = (hasPopup && activeTab == 1) ? 0 : activeTab;

            if (!string.IsNullOrEmpty(_actionFeedback) && Time.unscaledTime > _actionFeedbackUntil)
            {
                _actionFeedback = "";
            }

            string sig = BuildRenderSignature(
                elevateAbovePopups, desiredOrder, effectiveTab, effectiveCollapsed, autoCompactModal, isPveMode,
                popupResult, turnPlan, sidecarStatus, recordedFrames);
            if (!string.Equals(sig, _lastRenderSig, StringComparison.Ordinal))
            {
                _lastRenderSig = sig;
                RebuildVisuals(
                    effectiveTab, effectiveCollapsed, autoCompactModal, isPveMode,
                    hasPopup ? popupResult : null, turnPlan, sidecarStatus, recordedFrames);
            }

            ApplyTransformAndBounds();
        }

        public void ForceRefresh()
        {
            _lastRenderSig = "";
        }

        public void ClearFocus()
        {
            _focusedPopupIndex = -1;
            _focusedTurnKey = "";
        }

        private string BuildRenderSignature(
            bool elevated,
            int order,
            int tab,
            bool effectiveCollapsed,
            bool autoCompactModal,
            bool isPveMode,
            AdvisorResult popup,
            BoardTurnPlan turn,
            string sidecarStatus,
            int recorded)
        {
            int wrPct = turn?.WinRate != null ? turn.WinRate.Percent : -1;
            int wrTrend = turn?.WinRate != null ? turn.WinRate.TrendDelta : 0;
            return string.Concat(
                elevated ? "E1|" : "E0|",
                order.ToString(), "|",
                tab.ToString(), "|",
                effectiveCollapsed ? "C1|" : "C0|",
                autoCompactModal ? "AM1|" : "AM0|",
                isPveMode ? "PVE1|" : "PVE0|",
                _config.CopilotLocked ? "L1|" : "L0|",
                _config.PlaystylePreset.ToString(), ":",
                _config.CopilotClickMode.ToString(), ":",
                _config.PrioritizeStarUp ? "1" : "0",
                _config.SkipAlreadyMarkedTargets ? "1" : "0",
                _config.TeamCoopPriority ? "1" : "0",
                _config.ModalAutoCompact ? "1" : "0", "|",
                Mathf.RoundToInt(_config.CopilotScale * 100f).ToString(), "|",
                _focusedPopupIndex.ToString(), "|",
                _focusedTurnKey ?? "", "|",
                _actionFeedback ?? "", "|",
                wrPct.ToString(), ":", wrTrend.ToString(), "|",
                popup != null ? (popup.FrameSignature + ":" + popup.EngineSource + ":" + (popup.Top1?.ActionIndex ?? -1) + ":" + popup.Headline) : "NP", "|",
                turn != null ? (turn.Signature + ":" + turn.Headline + ":" + turn.HeroTag) : "NT", "|",
                sidecarStatus ?? "", "|",
                recorded.ToString(), "|",
                _config.ShowNativeBadges ? "1" : "0",
                _config.EnableBoardTurnAdvisor ? "1" : "0",
                _config.EnableTargetAdvisor ? "1" : "0",
                _config.EnableChipAdvisor ? "1" : "0",
                _config.EnableShopAdvisor ? "1" : "0",
                _config.EnableCombatAdvisor ? "1" : "0",
                _config.EnableMoveAdvisor ? "1" : "0",
                _config.EnableOnnxSidecar ? "1" : "0");
        }

        private void RebuildVisuals(
            int tab,
            bool collapsed,
            bool autoCompactModal,
            bool isPveMode,
            AdvisorResult popup,
            BoardTurnPlan turn,
            string sidecarStatus,
            int recordedFrames)
        {
            _contentLayer.RemoveChildren(0, -1, true);

            bool isOnnx = popup != null && popup.EngineSource != null &&
                popup.EngineSource.IndexOf("onnx", StringComparison.OrdinalIgnoreCase) >= 0;

            Color accentColor = ResolvePhaseAccent(popup, turn);
            string phaseBadge = ResolvePhaseLabel(popup, turn);
            string presetTag = TacticalPolicyOptions.GetPresetShortName((PlaystylePreset)_config.PlaystylePreset);
            string heroProfileTag = !string.IsNullOrEmpty(turn?.HeroTag) ? turn.HeroTag : "全角色专属系数";
            MatchWinRateReport wr = turn?.WinRate;

            if (collapsed)
            {
                string wrShort = wr != null ? $"[{wr.ModeLabel}{wr.Percent}%] " : "";
                string ticker = wrShort + (popup != null
                    ? (popup.Headline ?? phaseBadge)
                    : (turn?.CompactTicker ?? phaseBadge));
                if (ticker.Length > 30) ticker = ticker.Substring(0, 29) + "…";

                float w = autoCompactModal ? 378f : PanelWidth;
                float h = 34f;
                _panelW = w;
                _panelH = h;
                _root.SetSize(w, h);
                _contentLayer.SetSize(w, h);

                AdvisorComicChrome.AddComicPlate(_contentLayer, 0f, 0f, w, h, h, accentColor, dieCut: true, corner: 10f);
                AdvisorComicChrome.CreateLabel(_contentLayer, 12f, 4f, 16f, 26f, "◆", 13, AdvisorComicChrome.LitGold, bold: true);
                AdvisorComicChrome.CreateLabel(_contentLayer, 28f, 4f, w - 118f, 26f, ticker, 11, AdvisorComicChrome.TextPrimary, bold: true);
                AddHeaderButtons(w, 6f, autoCompactModal, collapsed);
                return;
            }

            float width = PanelWidth;
            float tabY = HeaderHeight + 9f;

            var body = new GComponent { touchable = true };
            body.SetXY(0f, 0f);
            float bodyY = tabY + TabRowHeight + 8f;

            if (tab == 0)
            {
                bodyY = popup != null
                    ? RenderPopupDecisionTab(body, width, bodyY, popup, isPveMode)
                    : RenderBoardTurnTab(body, width, bodyY, turn, isPveMode);
            }
            else if (tab == 1)
            {
                bodyY = RenderRadarTab(body, width, bodyY, turn);
            }
            else
            {
                bodyY = RenderPlaystyleAndControlsTab(body, width, bodyY, sidecarStatus, recordedFrames);
            }

            float footerY = bodyY + 2f;
            float totalH = footerY + 22f;

            _panelW = width;
            _panelH = totalH;
            _root.SetSize(width, totalH);
            _contentLayer.SetSize(width, totalH);

            // 1) Die-cut opaque comic plate background
            AdvisorComicChrome.AddComicPlate(_contentLayer, 0f, 0f, width, totalH, HeaderHeight, accentColor, dieCut: true, corner: 11f);

            // 2) Two-row Header: Title + Phase Pill + Micro Controls, and Hero+Preset + Win-Rate Strip
            AdvisorComicChrome.CreateLabel(_contentLayer, 14f, 5f, 16f, 24f, "◆", 14, AdvisorComicChrome.LitGold, bold: true);
            AdvisorComicChrome.CreateLabel(_contentLayer, 30f, 5f, 80f, 24f, "星枢副驾驶", 13, AdvisorComicChrome.TextPrimary, bold: true);

            float pillW = Mathf.Clamp(phaseBadge.Length * 11f + 14f, 54f, 90f);
            AdvisorComicChrome.AddComicPill(_contentLayer, 110f, 7f, pillW, 19f, accentColor, AdvisorComicChrome.Ink);
            Color phaseTxtCol = (accentColor == AdvisorComicChrome.LitGold || accentColor == AdvisorComicChrome.Cyan || accentColor == AdvisorComicChrome.Mint)
                ? AdvisorComicChrome.TextDarkInk
                : AdvisorComicChrome.TextPrimary;
            AdvisorComicChrome.CreateLabel(_contentLayer, 112f, 7f, pillW - 4f, 19f, phaseBadge, 10, phaseTxtCol,
                bold: true, align: AlignType.Center, stroke: phaseTxtCol == AdvisorComicChrome.TextDarkInk ? 0f : 1.0f);

            if (isOnnx)
            {
                float ex = 110f + pillW + 4f;
                if (ex + 38f < width - 92f)
                {
                    AdvisorComicChrome.AddComicPill(_contentLayer, ex, 7f, 38f, 19f, AdvisorComicChrome.SkyDeep, AdvisorComicChrome.Sky);
                    AdvisorComicChrome.CreateLabel(_contentLayer, ex, 7f, 38f, 19f, "ONNX", 9, AdvisorComicChrome.SkySoft, bold: true, align: AlignType.Center);
                }
            }

            AddHeaderButtons(width, 6f, autoCompactModal, collapsed);

            // Sub-strip: Hero + Playstyle tag (left) + Live Match Win/Clear Rate Pill (right!)
            AdvisorComicChrome.AddRoundRect(_contentLayer, 14f, 29f, width - 24f, 20f, AdvisorComicChrome.HeaderSub, 5f);
            float wrPillW = wr != null ? 94f : 0f;
            string leftStrategy = $"{Truncate(heroProfileTag, 11)}·{presetTag}";
            AdvisorComicChrome.CreateLabel(
                _contentLayer, 19f, 29f, width - 36f - wrPillW, 20f,
                leftStrategy,
                10, AdvisorComicChrome.CyanSoft, bold: true, stroke: 0.9f);

            if (wr != null)
            {
                Color wrCol = ResolveWinRateColor(wr);
                Color wrDeep = ResolveWinRateDeep(wr);
                string arrow = wr.TrendDelta > 0 ? "▲" : (wr.TrendDelta < 0 ? "▼" : "");
                string wrTxt = $"{wr.ModeLabel} {wr.Percent}%{arrow}";
                float wx = width - 12f - wrPillW;
                AdvisorComicChrome.AddComicPill(_contentLayer, wx, 30f, wrPillW, 18f, wrDeep, wrCol);
                AdvisorComicChrome.CreateLabel(_contentLayer, wx + 2f, 30f, wrPillW - 4f, 18f, wrTxt, 10, wrCol,
                    bold: true, align: AlignType.Center, stroke: 0.9f);
            }

            // 3) Interactive Mode Tabs
            AddModeTabs(width, tabY, tab);

            // 4) Body content
            body.SetSize(width, totalH);
            _contentLayer.AddChild(body);

            // 5) Footer status bar (shows live bridge feedback when clicked!)
            string modeLabel = AdvisorConfig.GetClickModeShortName(_config.CopilotClickMode);
            string foot = !string.IsNullOrEmpty(_actionFeedback)
                ? $"▶ {_actionFeedback}"
                : $"v0.5 · {modeLabel} · {sidecarStatus}";
            if (foot.Length > 42) foot = foot.Substring(0, 41) + "…";
            Color footCol = !string.IsNullOrEmpty(_actionFeedback) ? AdvisorComicChrome.MintSoft : AdvisorComicChrome.TextMuted;
            AdvisorComicChrome.CreateLabel(_contentLayer, 14f, footerY, width - 28f, 16f, foot, 10, footCol, stroke: 0.9f);
        }

        private void AddHeaderButtons(float width, float y, bool autoCompactModal, bool collapsed)
        {
            float btnH = 20f;
            float closeW = 24f;
            float colW = 24f;
            float lockW = 28f;

            float closeX = width - 10f - closeW;
            float colX = closeX - 4f - colW;
            float lockX = colX - 4f - lockW;

            AdvisorComicChrome.CreateComicButton(
                _contentLayer, lockX, y, lockW, btnH,
                _config.CopilotLocked ? "锁" : "拖", 10,
                _config.CopilotLocked ? AdvisorComicChrome.AmberDeep : AdvisorComicChrome.ButtonIdle,
                _config.CopilotLocked ? AdvisorComicChrome.AmberSoft : AdvisorComicChrome.TextSoft,
                AdvisorComicChrome.Ink,
                () =>
                {
                    _config.CopilotLocked = !_config.CopilotLocked;
                    _config.Save();
                    ForceRefresh();
                }, corner: 5f);

            AdvisorComicChrome.CreateComicButton(
                _contentLayer, colX, y, colW, btnH,
                collapsed ? "+" : "−", 13,
                AdvisorComicChrome.ButtonIdle, AdvisorComicChrome.TextPrimary, AdvisorComicChrome.Ink,
                () =>
                {
                    if (_dockTopRightSafe)
                    {
                        // Temporarily toggle expand/compact on the current modal without overwriting main-turn layout
                        _modalExpandedOverride = collapsed;
                        ForceRefresh();
                    }
                    else
                    {
                        _config.CopilotCollapsed = !_config.CopilotCollapsed;
                        _config.Save();
                        ForceRefresh();
                    }
                }, corner: 5f);

            AdvisorComicChrome.CreateComicButton(
                _contentLayer, closeX, y, closeW, btnH,
                "×", 13,
                AdvisorComicChrome.CrimsonDeep, AdvisorComicChrome.CrimsonSoft, AdvisorComicChrome.Ink,
                () => _onSessionHide?.Invoke(), corner: 5f);
        }

        private void AddModeTabs(float width, float y, int activeTab)
        {
            string[] labels = { "决策建议", "局势雷达", "玩法设置" };
            float padX = 12f;
            float gap = 6f;
            float tabW = (width - padX * 2f - gap * 2f) / 3f;

            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                bool selected = i == activeTab;
                float x = padX + i * (tabW + gap);
                AdvisorComicChrome.CreateComicButton(
                    _contentLayer, x, y, tabW, TabRowHeight,
                    labels[i], 11,
                    selected ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Face,
                    selected ? AdvisorComicChrome.TextDarkInk : AdvisorComicChrome.TextSoft,
                    selected ? AdvisorComicChrome.Edge : AdvisorComicChrome.Ink,
                    () =>
                    {
                        _config.CopilotActiveTab = idx;
                        _config.Save();
                        ForceRefresh();
                    },
                    corner: 6f,
                    bold: selected,
                    stroke: selected ? 0f : 1.0f);
            }
        }

        private float RenderPopupDecisionTab(GComponent body, float width, float y, AdvisorResult popup, bool isPveMode)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;

            Color calloutAccent = ResolvePhaseAccent(popup, null);
            AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 40f, AdvisorComicChrome.Face, AdvisorComicChrome.Ink, calloutAccent, 7f);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 3f, cardW - 18f, 18f, Truncate(popup.Headline ?? "实时决策建议", 28), 12, AdvisorComicChrome.LitGold, bold: true);
            string sub = string.IsNullOrEmpty(popup.Summary) ? "点击下方建议卡可同步定位/预选" : popup.Summary;
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 21f, cardW - 18f, 16f, Truncate(sub, 38), 10, AdvisorComicChrome.TextSoft);
            y += 45f;

            bool showPveExecBtn = _config.CopilotClickMode >= 2 && isPveMode
                && (popup.Kind == DecisionKind.ForkRoute
                    || popup.Kind == DecisionKind.FillingStation
                    || popup.Kind == DecisionKind.FightChallenge
                    || popup.Kind == DecisionKind.FightDefendDodge);

            int count = Math.Min(3, popup.Ranked.Count);
            for (int i = 0; i < count; i++)
            {
                var rec = popup.Ranked[i];
                int capturedIdx = rec.ActionIndex;
                bool isTop = i == 0;
                bool isFocused = _focusedPopupIndex == capturedIdx;
                int pct = (int)Math.Round(rec.Probability * 100.0);

                Color accent = isFocused
                    ? AdvisorComicChrome.Cyan
                    : (isTop ? AdvisorComicChrome.LitGold : (i == 1 ? AdvisorComicChrome.Sky : AdvisorComicChrome.TextMuted));
                Color face = isFocused ? AdvisorComicChrome.CyanDeep : (isTop ? AdvisorComicChrome.Card : AdvisorComicChrome.Face);

                float cardH = isTop ? 52f : 46f;
                var rowBtn = new GComponent { touchable = true, opaque = true };
                rowBtn.SetXY(padX, y);
                rowBtn.SetSize(cardW, cardH);

                AdvisorComicChrome.AddComicCard(rowBtn, 0f, 0f, cardW, cardH, face, isFocused ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Ink, accent, 7f);

                string rankTag = isTop ? "★" : ("#" + (i + 1));
                AdvisorComicChrome.CreateLabel(rowBtn, 10f, 4f, 20f, 18f, rankTag, 12, accent, bold: true);

                float rightReserve = showPveExecBtn ? 86f : 52f;
                string titleText = rec.Label + (string.IsNullOrEmpty(rec.Badge) ? "" : $" [{rec.Badge}]");
                AdvisorComicChrome.CreateLabel(rowBtn, 28f, 4f, cardW - 30f - rightReserve, 18f, Truncate(titleText, showPveExecBtn ? 18 : 22), 12, AdvisorComicChrome.TextPrimary, bold: isTop);

                float pctX = cardW - (showPveExecBtn ? 84f : 50f);
                AdvisorComicChrome.AddComicPill(rowBtn, pctX, 4f, 42f, 18f, isTop ? AdvisorComicChrome.GoldDeep : AdvisorComicChrome.Header, accent);
                AdvisorComicChrome.CreateLabel(rowBtn, pctX, 4f, 42f, 18f, $"{pct}%", 11, accent, bold: true, align: AlignType.Center, stroke: 0.9f);

                if (showPveExecBtn && (!rec.GuardLocked || rec.Score > -4.0))
                {
                    string execCap = popup.Kind == DecisionKind.ForkRoute ? "走" : "执";
                    AdvisorComicChrome.CreateComicButton(
                        rowBtn, cardW - 38f, 4f, 30f, 18f, execCap, 10,
                        AdvisorComicChrome.Mint, AdvisorComicChrome.TextDarkInk, AdvisorComicChrome.Ink,
                        () =>
                        {
                            _focusedPopupIndex = capturedIdx;
                            _onActionRequested?.Invoke(capturedIdx, "", true);
                            ForceRefresh();
                        }, corner: 5f, bold: true, stroke: 0f);
                }

                AdvisorComicChrome.AddProgressBar(rowBtn, 10f, isTop ? 25f : 24f, cardW - 20f, isTop ? 5f : 4f, rec.Probability, accent, AdvisorComicChrome.Header);
                AdvisorComicChrome.CreateLabel(rowBtn, 10f, isTop ? 33f : 30f, cardW - 18f, 16f, Truncate(rec.Reason ?? "", 38), 10, AdvisorComicChrome.TextSoft);

                rowBtn.onTouchBegin.Add((EventCallback1)(ctx => ctx?.StopPropagation()));
                rowBtn.onClick.Add((EventCallback1)(ctx =>
                {
                    ctx?.StopPropagation();
                    _focusedPopupIndex = capturedIdx;
                    _onActionRequested?.Invoke(capturedIdx, "", false);
                    ForceRefresh();
                }));

                body.AddChild(rowBtn);
                y += cardH + 5f;
            }

            return y;
        }

        private float RenderBoardTurnTab(GComponent body, float width, float y, BoardTurnPlan plan, bool isPveMode)
        {
            if (plan == null) return y;
            float padX = 12f;
            float cardW = width - padX * 2f;

            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var st = plan.Steps[i];
                string capturedKey = st.NativeTargetKey ?? "";
                bool isTop = i == 0;
                bool isFocused = !string.IsNullOrEmpty(capturedKey) && string.Equals(_focusedTurnKey, capturedKey, StringComparison.Ordinal);
                int pct = (int)Math.Round(st.Probability * 100.0);
                bool canQuickAct = _config.CopilotClickMode >= 2 && isPveMode
                    && (string.Equals(capturedKey, "skill", StringComparison.Ordinal) || string.Equals(capturedKey, "move", StringComparison.Ordinal));

                Color accent = st.IsAlert
                    ? AdvisorComicChrome.Crimson
                    : (isFocused ? AdvisorComicChrome.Cyan : (isTop ? AdvisorComicChrome.LitGold : (i == 1 ? AdvisorComicChrome.Mint : AdvisorComicChrome.Sky)));
                Color face = st.IsAlert
                    ? AdvisorComicChrome.CrimsonDeep
                    : (isFocused ? AdvisorComicChrome.CyanDeep : (isTop ? AdvisorComicChrome.Card : AdvisorComicChrome.Face));

                float cardH = isTop ? 54f : 46f;
                var cardBtn = new GComponent { touchable = true, opaque = true };
                cardBtn.SetXY(padX, y);
                cardBtn.SetSize(cardW, cardH);

                AdvisorComicChrome.AddComicCard(cardBtn, 0f, 0f, cardW, cardH, face, isFocused ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Ink, accent, 7f);

                float badgeW = Mathf.Clamp((st.Badge ?? "建议").Length * 11f + 10f, 50f, 68f);
                AdvisorComicChrome.AddComicPill(cardBtn, 10f, 5f, badgeW, 18f, accent, AdvisorComicChrome.Ink);
                Color bTxt = (accent == AdvisorComicChrome.LitGold || accent == AdvisorComicChrome.Mint || accent == AdvisorComicChrome.Cyan)
                    ? AdvisorComicChrome.TextDarkInk
                    : AdvisorComicChrome.TextPrimary;
                AdvisorComicChrome.CreateLabel(cardBtn, 10f, 5f, badgeW, 18f, st.Badge ?? "建议", 10, bTxt,
                    bold: true, align: AlignType.Center, stroke: bTxt == AdvisorComicChrome.TextDarkInk ? 0f : 1.0f);

                float rightPad = canQuickAct ? 82f : 50f;
                AdvisorComicChrome.CreateLabel(cardBtn, 14f + badgeW, 5f, cardW - badgeW - 18f - rightPad, 18f, Truncate(st.Title ?? "", canQuickAct ? 14 : 18), 11, AdvisorComicChrome.TextPrimary, bold: isTop);

                float pctX = cardW - (canQuickAct ? 80f : 48f);
                AdvisorComicChrome.AddComicPill(cardBtn, pctX, 5f, 40f, 18f, isTop ? AdvisorComicChrome.GoldDeep : AdvisorComicChrome.Header, accent);
                AdvisorComicChrome.CreateLabel(cardBtn, pctX, 5f, 40f, 18f, $"{pct}%", 10, accent, bold: true, align: AlignType.Center, stroke: 0.9f);

                if (canQuickAct)
                {
                    string cap = capturedKey == "move" ? "掷" : "放";
                    AdvisorComicChrome.CreateComicButton(
                        cardBtn, cardW - 36f, 5f, 28f, 18f, cap, 10,
                        AdvisorComicChrome.Mint, AdvisorComicChrome.TextDarkInk, AdvisorComicChrome.Ink,
                        () =>
                        {
                            _focusedTurnKey = capturedKey;
                            _onActionRequested?.Invoke(-1, capturedKey, true);
                            ForceRefresh();
                        }, corner: 5f, bold: true, stroke: 0f);
                }

                AdvisorComicChrome.AddProgressBar(cardBtn, 10f, isTop ? 27f : 25f, cardW - 20f, isTop ? 4.5f : 3.5f, st.Probability, accent, AdvisorComicChrome.Header);
                AdvisorComicChrome.CreateLabel(cardBtn, 10f, isTop ? 34f : 30f, cardW - 18f, 16f, Truncate(st.Detail ?? "", 38), 10, AdvisorComicChrome.TextSoft);

                cardBtn.onTouchBegin.Add((EventCallback1)(ctx => ctx?.StopPropagation()));
                cardBtn.onClick.Add((EventCallback1)(ctx =>
                {
                    ctx?.StopPropagation();
                    if (!string.IsNullOrEmpty(capturedKey))
                    {
                        _focusedTurnKey = string.Equals(_focusedTurnKey, capturedKey, StringComparison.Ordinal) ? "" : capturedKey;
                        _onActionRequested?.Invoke(-1, _focusedTurnKey, false);
                        ForceRefresh();
                    }
                }));

                body.AddChild(cardBtn);
                y += cardH + 5f;
            }

            if (plan.DiceRadar.Count > 0)
            {
                bool hasSpeedMod = false;
                for (int i = 0; i < plan.DiceRadar.Count; i++)
                {
                    if (plan.DiceRadar[i].EffectiveSteps != plan.DiceRadar[i].DiceFace) { hasSpeedMod = true; break; }
                }
                string radarHdr = hasSpeedMod ? "1–6 点落点速览（含移速/升星 · ★最优）" : "1–6 点落点速览（星=升星 · ★最优 · 红高危）";
                AdvisorComicChrome.CreateLabel(body, padX + 2f, y, cardW, 16f, radarHdr, 10, AdvisorComicChrome.SkySoft, bold: true);
                y += 17f;

                int cols = Math.Min(6, plan.DiceRadar.Count);
                float gap = 4f;
                float cellW = (cardW - gap * (cols - 1)) / cols;
                float cellH = 36f;

                for (int i = 0; i < cols; i++)
                {
                    var d = plan.DiceRadar[i];
                    float cx = padX + i * (cellW + gap);
                    ResolveDiceCellColors(d, out Color cellFace, out Color cellBorder, out Color topCol, out Color tagCol);

                    AdvisorComicChrome.AddRoundRect(body, cx, y, cellW, cellH, cellBorder, 6f);
                    AdvisorComicChrome.AddRoundRect(body, cx + 1.5f, y + 1.5f, cellW - 3f, cellH - 3f, cellFace, 4.5f);

                    string topLine = d.IsBest
                        ? (d.EffectiveSteps != d.DiceFace ? $"{d.DiceFace}★({d.EffectiveSteps})" : $"{d.DiceFace}★")
                        : (d.EffectiveSteps != d.DiceFace ? $"{d.DiceFace}→{d.EffectiveSteps}" : $"{d.DiceFace}点");
                    AdvisorComicChrome.CreateLabel(body, cx, y + 2f, cellW, 14f, topLine, d.EffectiveSteps != d.DiceFace ? 9 : 10, topCol, bold: true, align: AlignType.Center);
                    AdvisorComicChrome.CreateLabel(body, cx, y + 17f, cellW, 16f, d.ShortTag, 11, tagCol, bold: d.IsBest || d.IsDanger || d.ShortTag != "普", align: AlignType.Center);
                }
                y += cellH + 6f;
            }

            AdvisorComicChrome.AddRoundRect(body, padX, y, cardW, 22f, AdvisorComicChrome.Header, 6f);
            AdvisorComicChrome.CreateLabel(body, padX + 8f, y + 2f, cardW - 16f, 18f, Truncate(plan.HandComposition ?? "", 40), 10, AdvisorComicChrome.MintSoft);
            y += 26f;

            return y;
        }

        private float RenderRadarTab(GComponent body, float width, float y, BoardTurnPlan plan)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;

            if (plan == null)
            {
                AdvisorComicChrome.CreateLabel(body, padX, y + 8f, cardW, 24f, "进入对局后自动激活胜率评估与怪物威胁雷达", 11, AdvisorComicChrome.TextSoft, align: AlignType.Center);
                return y + 40f;
            }

            if (plan.WinRate != null)
            {
                var wr = plan.WinRate;
                Color wrCol = ResolveWinRateColor(wr);
                Color wrDeep = ResolveWinRateDeep(wr);
                string arrow = wr.TrendDelta > 0 ? " ▲" : (wr.TrendDelta < 0 ? " ▼" : "");

                AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 56f, wrDeep, wrCol, wrCol, 7f);
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 4f, cardW - 110f, 18f,
                    $"对局实时{wr.ModeLabel} · [{wr.GradeTag}]", 11, AdvisorComicChrome.TextPrimary, bold: true);
                AdvisorComicChrome.CreateLabel(body, padX + cardW - 92f, y + 2f, 84f, 22f,
                    $"{wr.Percent}%{arrow}", 15, wrCol, bold: true, align: AlignType.Right);

                AdvisorComicChrome.AddProgressBar(body, padX + 10f, y + 26f, cardW - 20f, 6f, wr.Probability, wrCol, AdvisorComicChrome.Header);
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 36f, cardW - 20f, 16f,
                    Truncate(wr.SummaryLine, 38), 10, AdvisorComicChrome.TextSoft);
                y += 62f;
            }

            AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 40f, AdvisorComicChrome.Face, AdvisorComicChrome.Ink, AdvisorComicChrome.Cyan, 7f);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 3f, cardW - 18f, 17f, Truncate(plan.BuildSummary ?? "", 36), 11, AdvisorComicChrome.TextPrimary, bold: true);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 21f, cardW - 18f, 16f, Truncate(plan.TeamSummary ?? "", 36), 10, AdvisorComicChrome.SkySoft);
            y += 45f;

            AdvisorComicChrome.CreateLabel(body, padX + 2f, y, cardW, 16f, "场上怪物威胁与 1d6 击飞率雷达", 10, AdvisorComicChrome.AmberSoft, bold: true);
            y += 17f;

            if (plan.MonsterRadar.Count == 0)
            {
                AdvisorComicChrome.AddRoundRect(body, padX, y, cardW, 28f, AdvisorComicChrome.Face, 6f);
                AdvisorComicChrome.CreateLabel(body, padX, y + 5f, cardW, 18f, "当前场上暂无存活怪物", 11, AdvisorComicChrome.MintSoft, align: AlignType.Center);
                return y + 34f;
            }

            int show = Math.Min(3, plan.MonsterRadar.Count);
            for (int i = 0; i < show; i++)
            {
                var m = plan.MonsterRadar[i];
                Color accent = m.Tag == "已破绽"
                    ? AdvisorComicChrome.Cyan
                    : (m.Tag == "可斩杀" ? AdvisorComicChrome.Mint : (m.IsDanger ? AdvisorComicChrome.Crimson : AdvisorComicChrome.Sky));
                Color face = m.IsDanger ? AdvisorComicChrome.CrimsonDeep : AdvisorComicChrome.Face;

                AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 38f, face, AdvisorComicChrome.Ink, accent, 6f);
                string distTxt = m.DistanceSteps < 90 ? $"{m.DistanceSteps}格" : "远";
                string top = $"{Truncate(m.Name, 9)} · {distTxt} · {m.Hp}/{m.MaxHp}血";
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 3f, cardW - 72f, 16f, top, 11, AdvisorComicChrome.TextPrimary, bold: true);

                AdvisorComicChrome.AddComicPill(body, padX + cardW - 56f, y + 4f, 48f, 16f, accent, AdvisorComicChrome.Ink);
                Color tcol = (accent == AdvisorComicChrome.Mint || accent == AdvisorComicChrome.Cyan) ? AdvisorComicChrome.TextDarkInk : AdvisorComicChrome.TextPrimary;
                AdvisorComicChrome.CreateLabel(body, padX + cardW - 56f, y + 4f, 48f, 16f, m.Tag, 9, tcol, bold: true, align: AlignType.Center, stroke: tcol == AdvisorComicChrome.TextDarkInk ? 0f : 0.9f);

                string cntTag = m.CanCounter ? "会反击" : "免反";
                string sub = $"攻{m.Atk} 防{m.Def}({cntTag}) · 击飞 {m.KillProb * 100.0:0.#}% · 险 {m.CounterKoRisk * 100.0:0.#}%";
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 20f, cardW - 18f, 15f, sub, 10, AdvisorComicChrome.TextSoft);
                y += 42f;
            }

            return y;
        }

        private float RenderPlaystyleAndControlsTab(GComponent body, float width, float y, string sidecarStatus, int recordedFrames)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;
            float gap = 5f;

            // 1) Playstyle Preset 4-way selector
            AdvisorComicChrome.CreateLabel(body, padX + 2f, y, cardW, 15f, "玩法流派预设（实时生效）", 10, AdvisorComicChrome.LitGold, bold: true);
            y += 16f;

            string[] presetNames = { "稳健升星", "疯狂攻坚", "激进速推", "团队保排" };
            float pW = (cardW - gap * 3f) / 4f;
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                bool active = _config.PlaystylePreset == i;
                float px = padX + i * (pW + gap);
                AdvisorComicChrome.CreateComicButton(
                    body, px, y, pW, 24f, presetNames[i], 10,
                    active ? AdvisorComicChrome.LitGold : AdvisorComicChrome.Face,
                    active ? AdvisorComicChrome.TextDarkInk : AdvisorComicChrome.TextSoft,
                    active ? AdvisorComicChrome.Edge : AdvisorComicChrome.Ink,
                    () =>
                    {
                        _config.PlaystylePreset = idx;
                        _config.Save();
                        SetActionFeedback("已切换策略: " + presetNames[idx]);
                        ForceRefresh();
                    }, corner: 6f, bold: active, stroke: active ? 0f : 1.0f);
            }
            y += 29f;

            // 2) Core strategy rules (2x2 grid)
            float colW = (cardW - gap) * 0.5f;
            float btnH = 24f;
            var stratToggles = new (string label, bool val, Action toggle)[]
            {
                ("钱够优先升星", _config.PrioritizeStarUp, () => { _config.PrioritizeStarUp = !_config.PrioritizeStarUp; _config.Save(); }),
                ("跳过已标记怪", _config.SkipAlreadyMarkedTargets, () => { _config.SkipAlreadyMarkedTargets = !_config.SkipAlreadyMarkedTargets; _config.Save(); }),
                ("团队协同优化", _config.TeamCoopPriority, () => { _config.TeamCoopPriority = !_config.TeamCoopPriority; _config.Save(); }),
                ("大弹窗防遮挡", _config.ModalAutoCompact, () => { _config.ModalAutoCompact = !_config.ModalAutoCompact; _config.Save(); }),
            };
            for (int i = 0; i < stratToggles.Length; i++)
            {
                int r = i / 2;
                int c = i % 2;
                var item = stratToggles[i];
                float bx = padX + c * (colW + gap);
                float by = y + r * (btnH + 4f);
                AdvisorComicChrome.CreateComicButton(
                    body, bx, by, colW, btnH, $"{item.label}·{(item.val ? "开" : "关")}", 10,
                    item.val ? AdvisorComicChrome.CyanDeep : AdvisorComicChrome.Face,
                    item.val ? AdvisorComicChrome.CyanSoft : AdvisorComicChrome.TextMuted,
                    item.val ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Ink,
                    () => { item.toggle(); ForceRefresh(); }, corner: 6f);
            }
            y += 2 * (btnH + 4f) + 3f;

            // 3) Copilot Operation Bridge mode selector (full width cycle button)
            string modeTxt = $"副驾操作接入：{AdvisorConfig.GetClickModeShortName(_config.CopilotClickMode)}  (点击切换)";
            Color modeFace = _config.CopilotClickMode == 0 ? AdvisorComicChrome.Face
                : (_config.CopilotClickMode == 1 ? AdvisorComicChrome.MintDeep : AdvisorComicChrome.AmberDeep);
            Color modeTxtCol = _config.CopilotClickMode == 0 ? AdvisorComicChrome.TextSoft
                : (_config.CopilotClickMode == 1 ? AdvisorComicChrome.MintSoft : AdvisorComicChrome.AmberSoft);
            Color modeBorder = _config.CopilotClickMode == 0 ? AdvisorComicChrome.Ink
                : (_config.CopilotClickMode == 1 ? AdvisorComicChrome.Mint : AdvisorComicChrome.Amber);
            AdvisorComicChrome.CreateComicButton(body, padX, y, cardW, 25f, modeTxt, 10, modeFace, modeTxtCol, modeBorder, () =>
            {
                _config.CopilotClickMode = (_config.CopilotClickMode + 1) % 3;
                _config.Save();
                SetActionFeedback("接入模式: " + AdvisorConfig.GetClickModeShortName(_config.CopilotClickMode));
                ForceRefresh();
            }, corner: 6f);
            y += 29f;

            // 4) Module switches (compact 2x4 grid)
            var modToggles = new (string label, bool val, Action toggle)[]
            {
                ("框选概率", _config.ShowNativeBadges, () => { _config.ShowNativeBadges = !_config.ShowNativeBadges; _config.Save(); }),
                ("主回合", _config.EnableBoardTurnAdvisor, () => { _config.EnableBoardTurnAdvisor = !_config.EnableBoardTurnAdvisor; _config.Save(); }),
                ("目标推荐", _config.EnableTargetAdvisor, () => { _config.EnableTargetAdvisor = !_config.EnableTargetAdvisor; _config.Save(); }),
                ("筹码推荐", _config.EnableChipAdvisor, () => { _config.EnableChipAdvisor = !_config.EnableChipAdvisor; _config.Save(); }),
                ("商店推荐", _config.EnableShopAdvisor, () => { _config.EnableShopAdvisor = !_config.EnableShopAdvisor; _config.Save(); }),
                ("战斗推演", _config.EnableCombatAdvisor, () => { _config.EnableCombatAdvisor = !_config.EnableCombatAdvisor; _config.Save(); }),
                ("选路/落点", _config.EnableMoveAdvisor, () => { _config.EnableMoveAdvisor = !_config.EnableMoveAdvisor; _config.Save(); }),
                ("ONNX侧车", _config.EnableOnnxSidecar, () => { _config.EnableOnnxSidecar = !_config.EnableOnnxSidecar; _config.Save(); }),
            };
            float mH = 22f;
            for (int i = 0; i < modToggles.Length; i++)
            {
                int r = i / 2;
                int c = i % 2;
                var item = modToggles[i];
                float bx = padX + c * (colW + gap);
                float by = y + r * (mH + 4f);
                AdvisorComicChrome.CreateComicButton(
                    body, bx, by, colW, mH, $"{item.label}·{(item.val ? "开" : "关")}", 10,
                    item.val ? AdvisorComicChrome.MintDeep : AdvisorComicChrome.Face,
                    item.val ? AdvisorComicChrome.MintSoft : AdvisorComicChrome.TextMuted,
                    item.val ? AdvisorComicChrome.Mint : AdvisorComicChrome.Ink,
                    () => { item.toggle(); ForceRefresh(); }, corner: 5f);
            }
            y += 4 * (mH + 4f) + 3f;

            AdvisorComicChrome.CreateComicButton(body, padX, y, colW, 24f, "重连 ONNX 侧车", 10,
                AdvisorComicChrome.SkyDeep, AdvisorComicChrome.SkySoft, AdvisorComicChrome.Sky,
                () => { _onReconnectSidecar?.Invoke(); ForceRefresh(); }, corner: 6f);

            AdvisorComicChrome.CreateComicButton(body, padX + colW + gap, y, colW, 24f, "重置浮窗位置", 10,
                AdvisorComicChrome.ButtonIdle, AdvisorComicChrome.TextPrimary, AdvisorComicChrome.Ink,
                () => { _config.ResetCopilotLayout(); ForceRefresh(); }, corner: 6f);
            y += 28f;

            return y;
        }

        private static Color ResolveWinRateColor(MatchWinRateReport wr)
        {
            if (wr == null) return AdvisorComicChrome.SkySoft;
            if (wr.IsPve)
            {
                if (wr.Percent >= 70) return AdvisorComicChrome.MintSoft;
                if (wr.Percent >= 50) return AdvisorComicChrome.LitGold;
                if (wr.Percent >= 35) return AdvisorComicChrome.AmberSoft;
                return AdvisorComicChrome.CrimsonSoft;
            }
            if (wr.Percent >= 36) return AdvisorComicChrome.MintSoft;
            if (wr.Percent >= 24) return AdvisorComicChrome.LitGold;
            if (wr.Percent >= 16) return AdvisorComicChrome.AmberSoft;
            return AdvisorComicChrome.CrimsonSoft;
        }

        private static Color ResolveWinRateDeep(MatchWinRateReport wr)
        {
            if (wr == null) return AdvisorComicChrome.SkyDeep;
            if (wr.IsPve)
            {
                if (wr.Percent >= 70) return AdvisorComicChrome.MintDeep;
                if (wr.Percent >= 50) return AdvisorComicChrome.GoldDeep;
                if (wr.Percent >= 35) return AdvisorComicChrome.AmberDeep;
                return AdvisorComicChrome.CrimsonDeep;
            }
            if (wr.Percent >= 36) return AdvisorComicChrome.MintDeep;
            if (wr.Percent >= 24) return AdvisorComicChrome.GoldDeep;
            if (wr.Percent >= 16) return AdvisorComicChrome.AmberDeep;
            return AdvisorComicChrome.CrimsonDeep;
        }

        private static void ResolveDiceCellColors(
            DiceCellSummary d,
            out Color face,
            out Color border,
            out Color topCol,
            out Color tagCol)
        {
            if (d.ShortTag == "星" || d.IsBest)
            {
                face = AdvisorComicChrome.GoldDeep;
                border = AdvisorComicChrome.LitGold;
                topCol = AdvisorComicChrome.LitGold;
                tagCol = AdvisorComicChrome.LitGold;
                return;
            }
            if (d.IsDanger)
            {
                face = AdvisorComicChrome.CrimsonDeep;
                border = AdvisorComicChrome.Crimson;
                topCol = AdvisorComicChrome.CrimsonSoft;
                tagCol = AdvisorComicChrome.CrimsonSoft;
                return;
            }
            switch (d.ShortTag)
            {
                case "筹":
                case "动":
                    face = AdvisorComicChrome.AmberDeep;
                    border = AdvisorComicChrome.Amber;
                    topCol = AdvisorComicChrome.AmberSoft;
                    tagCol = AdvisorComicChrome.LitGold;
                    return;
                case "商":
                case "抽":
                case "币":
                case "礼":
                case "保":
                    face = AdvisorComicChrome.CyanDeep;
                    border = AdvisorComicChrome.Cyan;
                    topCol = AdvisorComicChrome.CyanSoft;
                    tagCol = AdvisorComicChrome.TextPrimary;
                    return;
                case "医":
                    face = AdvisorComicChrome.MintDeep;
                    border = AdvisorComicChrome.Mint;
                    topCol = AdvisorComicChrome.MintSoft;
                    tagCol = AdvisorComicChrome.MintSoft;
                    return;
                case "事":
                case "传":
                    face = AdvisorComicChrome.SkyDeep;
                    border = AdvisorComicChrome.Sky;
                    topCol = AdvisorComicChrome.SkySoft;
                    tagCol = AdvisorComicChrome.SkySoft;
                    return;
                default:
                    face = AdvisorComicChrome.Face;
                    border = AdvisorComicChrome.Ink;
                    topCol = AdvisorComicChrome.TextSoft;
                    tagCol = AdvisorComicChrome.TextMuted;
                    return;
            }
        }

        private static Color ResolvePhaseAccent(AdvisorResult popup, BoardTurnPlan turn)
        {
            if (popup != null)
            {
                switch (popup.Kind)
                {
                    case DecisionKind.FillingStation: return AdvisorComicChrome.LitGold;
                    case DecisionKind.ForkRoute: return AdvisorComicChrome.Mint;
                    case DecisionKind.TargetSelect: return AdvisorComicChrome.Amber;
                    case DecisionKind.ChipSelect: return AdvisorComicChrome.LitGold;
                    case DecisionKind.ShopBuy: return AdvisorComicChrome.Cyan;
                    case DecisionKind.FightDefendDodge:
                    case DecisionKind.FightChallenge:
                    case DecisionKind.FightCard: return AdvisorComicChrome.Crimson;
                    case DecisionKind.MoveDice: return AdvisorComicChrome.Mint;
                }
            }
            if (turn != null && turn.PhaseLabel == "我的回合") return AdvisorComicChrome.Mint;
            return AdvisorComicChrome.Sky;
        }

        private static string ResolvePhaseLabel(AdvisorResult popup, BoardTurnPlan turn)
        {
            if (popup != null)
            {
                switch (popup.Kind)
                {
                    case DecisionKind.FillingStation: return "保障点";
                    case DecisionKind.ForkRoute: return "掷骰选路";
                    case DecisionKind.TargetSelect: return "目标选择";
                    case DecisionKind.ChipSelect: return "筹码三选一";
                    case DecisionKind.ShopBuy: return "商店购牌";
                    case DecisionKind.FightDefendDodge: return "防闪推演";
                    case DecisionKind.FightChallenge: return "挑战评估";
                    case DecisionKind.FightCard: return "战斗选牌";
                    case DecisionKind.MoveDice: return "遥控选路";
                }
            }
            return turn != null && !string.IsNullOrEmpty(turn.PhaseLabel) ? turn.PhaseLabel : "局势观察";
        }

        private void EnsureAttached(GComponent targetHost, int sortingOrder)
        {
            if (_root != null && !_root.isDisposed && _hostContainer == targetHost && _root.parent == targetHost)
            {
                if (_root.sortingOrder != sortingOrder) _root.sortingOrder = sortingOrder;
                return;
            }

            Dispose();
            _hostContainer = targetHost;
            _root = new GComponent
            {
                name = "XINGSHU_AdvisorCopilotPanel",
                touchable = true,
                opaque = true,
                draggable = !_config.CopilotLocked,
                sortingOrder = sortingOrder,
            };
            _root.SetPivot(0f, 0f, false);
            _root.onDragStart.Set((EventCallback0)(() => { _dragging = true; }));
            _root.onDragMove.Set((EventCallback0)ClampCurrentPosition);
            _root.onDragEnd.Set((EventCallback0)CommitDraggedPosition);

            _contentLayer = new GComponent { touchable = true };
            _root.AddChild(_contentLayer);
            targetHost.AddChild(_root);
            _lastRenderSig = "";
        }

        private void ApplyTransformAndBounds()
        {
            if (_root == null || _root.isDisposed || _hostContainer == null || _hostContainer.isDisposed) return;
            float sc = Mathf.Clamp(_config.CopilotScale, AdvisorConfig.MinScale, AdvisorConfig.MaxScale);
            _root.SetScale(sc, sc);
            if (_dragging) return;

            float effW = _panelW * sc;
            float effH = _panelH * sc;

            if (_dockTopRightSafe)
            {
                // Dock cleanly at TOP-RIGHT above shop/relic/monster modals, NEVER covering [购买! -0] / [你的星币] / [星币转账]!
                float rightSafeMargin = Math.Min(92f, _hostContainer.width * 0.08f);
                float safeX = Mathf.Clamp(_hostContainer.width - effW - rightSafeMargin, ScreenMargin, Math.Max(ScreenMargin, _hostContainer.width - effW - ScreenMargin));
                float safeY = 6f;
                _root.SetXY(safeX, safeY);
                return;
            }

            float availW = Math.Max(0f, _hostContainer.width - effW - ScreenMargin * 2f);
            float availH = Math.Max(0f, _hostContainer.height - effH - ScreenMargin * 2f);
            float x = ScreenMargin + Mathf.Clamp01(_config.CopilotPosX) * availW;
            float y = ScreenMargin + Mathf.Clamp01(_config.CopilotPosY) * availH;
            _root.SetXY(x, y);
        }

        private void ClampCurrentPosition()
        {
            if (_root == null || _root.isDisposed || _hostContainer == null || _hostContainer.isDisposed) return;
            float sc = Mathf.Clamp(_config.CopilotScale, AdvisorConfig.MinScale, AdvisorConfig.MaxScale);
            float maxX = Math.Max(ScreenMargin, _hostContainer.width - _panelW * sc - ScreenMargin);
            float maxY = Math.Max(ScreenMargin, _hostContainer.height - _panelH * sc - ScreenMargin);
            _root.SetXY(Mathf.Clamp(_root.x, ScreenMargin, maxX), Mathf.Clamp(_root.y, ScreenMargin, maxY));
        }

        private void CommitDraggedPosition()
        {
            _dragging = false;
            if (_dockTopRightSafe) return;
            if (_root == null || _root.isDisposed || _hostContainer == null || _hostContainer.isDisposed) return;
            ClampCurrentPosition();
            float sc = Mathf.Clamp(_config.CopilotScale, AdvisorConfig.MinScale, AdvisorConfig.MaxScale);
            float availW = Math.Max(1f, _hostContainer.width - _panelW * sc - ScreenMargin * 2f);
            float availH = Math.Max(1f, _hostContainer.height - _panelH * sc - ScreenMargin * 2f);
            _config.CopilotPosX = Mathf.Clamp01((_root.x - ScreenMargin) / availW);
            _config.CopilotPosY = Mathf.Clamp01((_root.y - ScreenMargin) / availH);
            _config.Save();
        }

        private static string Truncate(string s, int maxChars)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxChars) return s ?? "";
            return s.Substring(0, Math.Max(1, maxChars - 1)) + "…";
        }

        public void Hide()
        {
            if (_root != null && !_root.isDisposed) _root.visible = false;
        }

        public void Dispose()
        {
            _dragging = false;
            _lastRenderSig = "";
            if (_root != null)
            {
                try
                {
                    if (!_root.isDisposed)
                    {
                        _root.RemoveFromParent();
                        _root.Dispose();
                    }
                }
                catch { }
                _root = null;
            }
            _contentLayer = null;
            _hostContainer = null;
        }
    }
}
