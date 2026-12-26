using System;
using System.Collections.Generic;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Interactive in-game Tactical Copilot UI ("星枢副驾驶") styled in XingShu r8.93's
    /// opaque comic-sticker chrome.
    /// Features:
    ///   - Persistent throughout matches (mounts onto battleInfo.UIObject on the board, and elevates
    ///     onto GRoot above modal decision windows during Relic / Shop / Fight / RemoteDice).
    ///   - 3 interactive tabs: [决策建议] [局势雷达] [快捷控制]
    ///   - Draggable with persisted normalized position, Lock/Unlock, Collapse-to-1-line-ticker,
    ///     Scale 70%-145%, and click-to-focus highlight synchronization with NativeHighlightOverlay.
    /// </summary>
    public sealed class AdvisorCopilotPanel
    {
        private const float PanelWidth = 316f;
        private const float HeaderHeight = 34f;
        private const float TabRowHeight = 26f;
        private const float ScreenMargin = 10f;

        private readonly AdvisorConfig _config;
        private readonly Action _onReconnectSidecar;
        private readonly Action _onSessionHide;
        private readonly Action<int, string> _onFocusRequested;

        private GComponent _hostContainer;
        private GComponent _root;
        private GComponent _contentLayer;
        private float _panelW = PanelWidth;
        private float _panelH = 220f;
        private bool _dragging;
        private string _lastRenderSig = "";
        private int _focusedPopupIndex = -1;
        private string _focusedTurnKey = "";

        public AdvisorCopilotPanel(
            AdvisorConfig config,
            Action onReconnectSidecar,
            Action onSessionHide,
            Action<int, string> onFocusRequested)
        {
            _config = config;
            _onReconnectSidecar = onReconnectSidecar;
            _onSessionHide = onSessionHide;
            _onFocusRequested = onFocusRequested;
        }

        public void Render(
            GComponent preferredContainer,
            bool elevateAbovePopups,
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

            EnsureAttached(targetHost, elevateAbovePopups ? 960 : 40);
            if (_root == null || _root.isDisposed) return;
            _root.visible = true;
            _root.draggable = !_config.CopilotLocked;

            int activeTab = _config.CopilotActiveTab;
            // When a critical modal popup opens while user was viewing radar, show Decision tab automatically
            // unless user explicitly opened Quick Controls (tab 2)
            int effectiveTab = (hasPopup && activeTab == 1) ? 0 : activeTab;

            string sig = BuildRenderSignature(
                elevateAbovePopups, effectiveTab, popupResult, turnPlan, sidecarStatus, recordedFrames);
            if (!string.Equals(sig, _lastRenderSig, StringComparison.Ordinal))
            {
                _lastRenderSig = sig;
                RebuildVisuals(effectiveTab, hasPopup ? popupResult : null, turnPlan, sidecarStatus, recordedFrames);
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
            int tab,
            AdvisorResult popup,
            BoardTurnPlan turn,
            string sidecarStatus,
            int recorded)
        {
            return string.Concat(
                elevated ? "E1|" : "E0|",
                tab.ToString(), "|",
                _config.CopilotCollapsed ? "C1|" : "C0|",
                _config.CopilotLocked ? "L1|" : "L0|",
                Mathf.RoundToInt(_config.CopilotScale * 100f).ToString(), "|",
                _focusedPopupIndex.ToString(), "|",
                _focusedTurnKey ?? "", "|",
                popup != null ? (popup.FrameSignature + ":" + popup.EngineSource + ":" + (popup.Top1?.ActionIndex ?? -1)) : "NP", "|",
                turn != null ? (turn.Signature + ":" + turn.Headline) : "NT", "|",
                sidecarStatus ?? "", "|",
                recorded.ToString(), "|",
                _config.ShowNativeBadges ? "1" : "0",
                _config.EnableBoardTurnAdvisor ? "1" : "0",
                _config.EnableChipAdvisor ? "1" : "0",
                _config.EnableShopAdvisor ? "1" : "0",
                _config.EnableCombatAdvisor ? "1" : "0",
                _config.EnableMoveAdvisor ? "1" : "0",
                _config.EnableOnnxSidecar ? "1" : "0",
                _config.RecordDecisionFrames ? "1" : "0");
        }

        private void RebuildVisuals(
            int tab,
            AdvisorResult popup,
            BoardTurnPlan turn,
            string sidecarStatus,
            int recordedFrames)
        {
            _contentLayer.RemoveChildren(0, -1, true);

            bool collapsed = _config.CopilotCollapsed;
            bool isOnnx = popup != null && popup.EngineSource != null &&
                popup.EngineSource.IndexOf("onnx", StringComparison.OrdinalIgnoreCase) >= 0;

            Color accentColor = ResolvePhaseAccent(popup, turn);
            string phaseBadge = ResolvePhaseLabel(popup, turn);

            if (collapsed)
            {
                string ticker = popup != null
                    ? (popup.Headline ?? phaseBadge)
                    : (turn?.CompactTicker ?? phaseBadge);
                if (ticker.Length > 26) ticker = ticker.Substring(0, 25) + "…";

                float w = 316f;
                float h = HeaderHeight + 4f;
                _panelW = w;
                _panelH = h;
                _root.SetSize(w, h);
                _contentLayer.SetSize(w, h);

                AdvisorComicChrome.AddComicPlate(_contentLayer, 0f, 0f, w, h, h, accentColor, dieCut: true, corner: 11f);
                AdvisorComicChrome.CreateLabel(_contentLayer, 14f, 5f, 18f, 26f, "◆", 14, AdvisorComicChrome.LitGold, bold: true);
                AdvisorComicChrome.CreateLabel(_contentLayer, 32f, 5f, w - 122f, 26f, ticker, 12, AdvisorComicChrome.TextPrimary, bold: true);
                AddHeaderButtons(w, 7f);
                return;
            }

            // Expanded panel layout
            float width = PanelWidth;
            float cursorY = HeaderHeight + 10f;

            // Measure & render body into a temporary child so we know exact total height cleanly
            var body = new GComponent { touchable = true };
            body.SetXY(0f, 0f);
            float bodyY = cursorY + TabRowHeight + 8f;

            if (tab == 0)
            {
                bodyY = popup != null
                    ? RenderPopupDecisionTab(body, width, bodyY, popup)
                    : RenderBoardTurnTab(body, width, bodyY, turn);
            }
            else if (tab == 1)
            {
                bodyY = RenderRadarTab(body, width, bodyY, turn);
            }
            else
            {
                bodyY = RenderControlsTab(body, width, bodyY, sidecarStatus, recordedFrames);
            }

            // Compact footer strip
            float footerY = bodyY + 2f;
            float totalH = footerY + 22f;

            _panelW = width;
            _panelH = totalH;
            _root.SetSize(width, totalH);
            _contentLayer.SetSize(width, totalH);

            // 1) Die-cut opaque comic plate background
            AdvisorComicChrome.AddComicPlate(_contentLayer, 0f, 0f, width, totalH, HeaderHeight, accentColor, dieCut: true, corner: 11f);

            // 2) Header title + phase pill + engine tag + micro buttons
            AdvisorComicChrome.CreateLabel(_contentLayer, 14f, 5f, 16f, 26f, "◆", 14, AdvisorComicChrome.LitGold, bold: true);
            AdvisorComicChrome.CreateLabel(_contentLayer, 30f, 5f, 82f, 26f, "星枢副驾驶", 13, AdvisorComicChrome.TextPrimary, bold: true);

            float pillW = Mathf.Clamp(phaseBadge.Length * 11f + 14f, 54f, 86f);
            AdvisorComicChrome.AddComicPill(_contentLayer, 110f, 8f, pillW, 20f, accentColor, AdvisorComicChrome.Ink);
            Color phaseTxtCol = (accentColor == AdvisorComicChrome.LitGold || accentColor == AdvisorComicChrome.Cyan)
                ? AdvisorComicChrome.TextDarkInk
                : AdvisorComicChrome.TextPrimary;
            AdvisorComicChrome.CreateLabel(_contentLayer, 112f, 8f, pillW - 4f, 20f, phaseBadge, 10, phaseTxtCol,
                bold: true, align: AlignType.Center, stroke: phaseTxtCol == AdvisorComicChrome.TextDarkInk ? 0f : 1.0f);

            if (isOnnx)
            {
                float ex = 110f + pillW + 4f;
                if (ex + 38f < width - 92f)
                {
                    AdvisorComicChrome.AddComicPill(_contentLayer, ex, 8f, 38f, 20f, AdvisorComicChrome.SkyDeep, AdvisorComicChrome.Sky);
                    AdvisorComicChrome.CreateLabel(_contentLayer, ex, 8f, 38f, 20f, "ONNX", 9, AdvisorComicChrome.SkySoft, bold: true, align: AlignType.Center);
                }
            }

            AddHeaderButtons(width, 7f);

            // 3) 3 Interactive Mode Tabs
            AddModeTabs(width, cursorY, tab);

            // 4) Attach rendered body content
            body.SetSize(width, totalH);
            _contentLayer.AddChild(body);

            // 5) Footer status bar
            string foot = $"引擎: {sidecarStatus} · 严格只读";
            if (foot.Length > 38) foot = foot.Substring(0, 37) + "…";
            AdvisorComicChrome.CreateLabel(_contentLayer, 14f, footerY, width - 28f, 16f, foot, 10, AdvisorComicChrome.TextMuted, stroke: 0.9f);
        }

        private void AddHeaderButtons(float width, float y)
        {
            float btnH = 21f;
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
                _config.CopilotCollapsed ? "+" : "−", 13,
                AdvisorComicChrome.ButtonIdle, AdvisorComicChrome.TextPrimary, AdvisorComicChrome.Ink,
                () =>
                {
                    _config.CopilotCollapsed = !_config.CopilotCollapsed;
                    _config.Save();
                    ForceRefresh();
                }, corner: 5f);

            AdvisorComicChrome.CreateComicButton(
                _contentLayer, closeX, y, closeW, btnH,
                "×", 13,
                AdvisorComicChrome.CrimsonDeep, AdvisorComicChrome.CrimsonSoft, AdvisorComicChrome.Ink,
                () => _onSessionHide?.Invoke(), corner: 5f);
        }

        private void AddModeTabs(float width, float y, int activeTab)
        {
            string[] labels = { "决策建议", "局势雷达", "快捷控制" };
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

        private float RenderPopupDecisionTab(GComponent body, float width, float y, AdvisorResult popup)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;

            // Hero Headline Callout
            AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 38f, AdvisorComicChrome.Face, AdvisorComicChrome.Ink, AdvisorComicChrome.LitGold, 7f);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 3f, cardW - 18f, 18f, popup.Headline ?? "实时决策建议", 12, AdvisorComicChrome.LitGold, bold: true);
            string sub = string.IsNullOrEmpty(popup.Summary) ? "点击下方选项可在原版界面聚焦定位" : popup.Summary;
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 20f, cardW - 18f, 16f, Truncate(sub, 34), 10, AdvisorComicChrome.TextSoft);
            y += 44f;

            // Top-3 interactive ranked recommendation cards with probability progress bar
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

                float cardH = 48f;
                var rowBtn = new GComponent { touchable = true, opaque = true };
                rowBtn.SetXY(padX, y);
                rowBtn.SetSize(cardW, cardH);

                AdvisorComicChrome.AddComicCard(rowBtn, 0f, 0f, cardW, cardH, face, isFocused ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Ink, accent, 7f);

                // Rank badge + Label + %
                string rankTag = isTop ? "★" : ("#" + (i + 1));
                AdvisorComicChrome.CreateLabel(rowBtn, 10f, 4f, 22f, 18f, rankTag, 12, accent, bold: true);
                string titleText = rec.Label + (string.IsNullOrEmpty(rec.Badge) ? "" : $" [{rec.Badge}]");
                AdvisorComicChrome.CreateLabel(rowBtn, 30f, 4f, cardW - 80f, 18f, Truncate(titleText, 22), 12, AdvisorComicChrome.TextPrimary, bold: isTop);
                AdvisorComicChrome.CreateLabel(rowBtn, cardW - 48f, 4f, 40f, 18f, $"{pct}%", 12, accent, bold: true, align: AlignType.Right);

                // Visual confidence bar
                float barX = 10f;
                float barY = 23f;
                float barW = cardW - 20f;
                AdvisorComicChrome.AddRoundRect(rowBtn, barX, barY, barW, 5f, AdvisorComicChrome.Header, 2.5f);
                float fillW = Mathf.Clamp((float)rec.Probability * barW, 4f, barW);
                AdvisorComicChrome.AddRoundRect(rowBtn, barX, barY, fillW, 5f, accent, 2.5f);

                // Reason line
                AdvisorComicChrome.CreateLabel(rowBtn, 10f, 30f, cardW - 18f, 15f, Truncate(rec.Reason ?? "", 34), 10, AdvisorComicChrome.TextSoft);

                rowBtn.onTouchBegin.Add((EventCallback1)(ctx => ctx?.StopPropagation()));
                rowBtn.onClick.Add((EventCallback1)(ctx =>
                {
                    ctx?.StopPropagation();
                    _focusedPopupIndex = (_focusedPopupIndex == capturedIdx) ? -1 : capturedIdx;
                    _onFocusRequested?.Invoke(_focusedPopupIndex, "");
                    ForceRefresh();
                }));

                body.AddChild(rowBtn);
                y += cardH + 5f;
            }

            return y;
        }

        private float RenderBoardTurnTab(GComponent body, float width, float y, BoardTurnPlan plan)
        {
            if (plan == null) return y;
            float padX = 12f;
            float cardW = width - padX * 2f;

            // 1) Action Queue cards (up to 3)
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var st = plan.Steps[i];
                string capturedKey = st.NativeTargetKey ?? "";
                bool isTop = i == 0;
                bool isFocused = !string.IsNullOrEmpty(capturedKey) && string.Equals(_focusedTurnKey, capturedKey, StringComparison.Ordinal);

                Color accent = st.IsAlert
                    ? AdvisorComicChrome.Crimson
                    : (isTop ? AdvisorComicChrome.LitGold : (i == 1 ? AdvisorComicChrome.Mint : AdvisorComicChrome.Sky));
                Color face = st.IsAlert
                    ? AdvisorComicChrome.CrimsonDeep
                    : (isFocused ? AdvisorComicChrome.CyanDeep : (isTop ? AdvisorComicChrome.Card : AdvisorComicChrome.Face));

                float cardH = 44f;
                var cardBtn = new GComponent { touchable = true, opaque = true };
                cardBtn.SetXY(padX, y);
                cardBtn.SetSize(cardW, cardH);

                AdvisorComicChrome.AddComicCard(cardBtn, 0f, 0f, cardW, cardH, face, isFocused ? AdvisorComicChrome.Cyan : AdvisorComicChrome.Ink, accent, 7f);

                float badgeW = Mathf.Clamp((st.Badge ?? "建议").Length * 11f + 10f, 48f, 66f);
                AdvisorComicChrome.AddComicPill(cardBtn, 10f, 5f, badgeW, 17f, accent, AdvisorComicChrome.Ink);
                Color bTxt = (accent == AdvisorComicChrome.LitGold || accent == AdvisorComicChrome.Mint)
                    ? AdvisorComicChrome.TextDarkInk
                    : AdvisorComicChrome.TextPrimary;
                AdvisorComicChrome.CreateLabel(cardBtn, 10f, 5f, badgeW, 17f, st.Badge ?? "建议", 10, bTxt,
                    bold: true, align: AlignType.Center, stroke: bTxt == AdvisorComicChrome.TextDarkInk ? 0f : 1.0f);

                AdvisorComicChrome.CreateLabel(cardBtn, 14f + badgeW, 4f, cardW - badgeW - 22f, 18f, Truncate(st.Title ?? "", 22), 11, AdvisorComicChrome.TextPrimary, bold: isTop);
                AdvisorComicChrome.CreateLabel(cardBtn, 10f, 24f, cardW - 18f, 16f, Truncate(st.Detail ?? "", 34), 10, AdvisorComicChrome.TextSoft);

                cardBtn.onTouchBegin.Add((EventCallback1)(ctx => ctx?.StopPropagation()));
                cardBtn.onClick.Add((EventCallback1)(ctx =>
                {
                    ctx?.StopPropagation();
                    if (!string.IsNullOrEmpty(capturedKey))
                    {
                        _focusedTurnKey = string.Equals(_focusedTurnKey, capturedKey, StringComparison.Ordinal) ? "" : capturedKey;
                        _onFocusRequested?.Invoke(-1, _focusedTurnKey);
                        ForceRefresh();
                    }
                }));

                body.AddChild(cardBtn);
                y += cardH + 5f;
            }

            // 2) 1..6 Dice Landing Expectimax Radar strip!
            if (plan.DiceRadar.Count > 0)
            {
                AdvisorComicChrome.CreateLabel(body, padX + 2f, y, cardW, 16f, "1–6 点落点速览（★最优 · 红高危）", 10, AdvisorComicChrome.SkySoft, bold: true);
                y += 17f;

                int cols = Math.Min(6, plan.DiceRadar.Count);
                float gap = 4f;
                float cellW = (cardW - gap * (cols - 1)) / cols;
                float cellH = 34f;

                for (int i = 0; i < cols; i++)
                {
                    var d = plan.DiceRadar[i];
                    float cx = padX + i * (cellW + gap);
                    Color cellFace = d.IsBest
                        ? AdvisorComicChrome.GoldDeep
                        : (d.IsDanger ? AdvisorComicChrome.CrimsonDeep : AdvisorComicChrome.Face);
                    Color cellBorder = d.IsBest
                        ? AdvisorComicChrome.LitGold
                        : (d.IsDanger ? AdvisorComicChrome.Crimson : AdvisorComicChrome.Ink);
                    Color tagCol = d.IsBest
                        ? AdvisorComicChrome.LitGold
                        : (d.IsDanger ? AdvisorComicChrome.CrimsonSoft : AdvisorComicChrome.TextPrimary);

                    AdvisorComicChrome.AddRoundRect(body, cx, y, cellW, cellH, cellBorder, 6f);
                    AdvisorComicChrome.AddRoundRect(body, cx + 1.5f, y + 1.5f, cellW - 3f, cellH - 3f, cellFace, 4.5f);
                    string topLine = d.IsBest ? $"{d.DiceFace}★" : $"{d.DiceFace}点";
                    AdvisorComicChrome.CreateLabel(body, cx, y + 2f, cellW, 14f, topLine, 10, tagCol, bold: true, align: AlignType.Center);
                    AdvisorComicChrome.CreateLabel(body, cx, y + 16f, cellW, 15f, d.ShortTag, 11, AdvisorComicChrome.TextPrimary, bold: d.IsBest || d.IsDanger, align: AlignType.Center);
                }
                y += cellH + 6f;
            }

            // 3) Compact hand & build strip
            AdvisorComicChrome.AddRoundRect(body, padX, y, cardW, 22f, AdvisorComicChrome.Header, 6f);
            AdvisorComicChrome.CreateLabel(body, padX + 8f, y + 2f, cardW - 16f, 18f, Truncate(plan.HandComposition ?? "", 36), 10, AdvisorComicChrome.MintSoft);
            y += 26f;

            return y;
        }

        private float RenderRadarTab(GComponent body, float width, float y, BoardTurnPlan plan)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;

            if (plan == null)
            {
                AdvisorComicChrome.CreateLabel(body, padX, y + 8f, cardW, 24f, "进入对局后自动激活局势与怪物威胁雷达", 11, AdvisorComicChrome.TextSoft, align: AlignType.Center);
                return y + 40f;
            }

            // Build & team summary card
            AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 40f, AdvisorComicChrome.Face, AdvisorComicChrome.Ink, AdvisorComicChrome.Cyan, 7f);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 3f, cardW - 18f, 17f, Truncate(plan.BuildSummary ?? "", 34), 11, AdvisorComicChrome.TextPrimary, bold: true);
            AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 21f, cardW - 18f, 16f, Truncate(plan.TeamSummary ?? "", 34), 10, AdvisorComicChrome.SkySoft);
            y += 46f;

            AdvisorComicChrome.CreateLabel(body, padX + 2f, y, cardW, 16f, "场上怪物威胁与 1d6 击飞率雷达", 10, AdvisorComicChrome.AmberSoft, bold: true);
            y += 18f;

            if (plan.MonsterRadar.Count == 0)
            {
                AdvisorComicChrome.AddRoundRect(body, padX, y, cardW, 30f, AdvisorComicChrome.Face, 6f);
                AdvisorComicChrome.CreateLabel(body, padX, y + 6f, cardW, 18f, "当前场上暂无存活怪物", 11, AdvisorComicChrome.MintSoft, align: AlignType.Center);
                return y + 36f;
            }

            int show = Math.Min(4, plan.MonsterRadar.Count);
            for (int i = 0; i < show; i++)
            {
                var m = plan.MonsterRadar[i];
                Color accent = m.Tag == "可斩杀"
                    ? AdvisorComicChrome.Mint
                    : (m.IsDanger ? AdvisorComicChrome.Crimson : AdvisorComicChrome.Sky);
                Color face = m.IsDanger ? AdvisorComicChrome.CrimsonDeep : AdvisorComicChrome.Face;

                AdvisorComicChrome.AddComicCard(body, padX, y, cardW, 36f, face, AdvisorComicChrome.Ink, accent, 6f);
                string distTxt = m.DistanceSteps < 90 ? $"{m.DistanceSteps}格" : "远";
                string top = $"{Truncate(m.Name, 9)} · {distTxt} · {m.Hp}/{m.MaxHp}血";
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 2f, cardW - 72f, 16f, top, 11, AdvisorComicChrome.TextPrimary, bold: true);

                AdvisorComicChrome.AddComicPill(body, padX + cardW - 56f, y + 4f, 48f, 16f, accent, AdvisorComicChrome.Ink);
                Color tcol = accent == AdvisorComicChrome.Mint ? AdvisorComicChrome.TextDarkInk : AdvisorComicChrome.TextPrimary;
                AdvisorComicChrome.CreateLabel(body, padX + cardW - 56f, y + 4f, 48f, 16f, m.Tag, 9, tcol, bold: true, align: AlignType.Center, stroke: tcol == AdvisorComicChrome.TextDarkInk ? 0f : 0.9f);

                string sub = $"攻{m.Atk} 防{m.Def} · 击飞 {m.KillProb * 100.0:0.#}% · 反击险 {m.CounterKoRisk * 100.0:0.#}%";
                AdvisorComicChrome.CreateLabel(body, padX + 10f, y + 19f, cardW - 18f, 15f, sub, 10, AdvisorComicChrome.TextSoft);
                y += 40f;
            }

            return y;
        }

        private float RenderControlsTab(GComponent body, float width, float y, string sidecarStatus, int recordedFrames)
        {
            float padX = 12f;
            float cardW = width - padX * 2f;
            float gap = 6f;
            float colW = (cardW - gap) * 0.5f;
            float btnH = 28f;

            var toggles = new (string label, bool val, Action toggle)[]
            {
                ("原生徽章", _config.ShowNativeBadges, () => { _config.ShowNativeBadges = !_config.ShowNativeBadges; _config.Save(); }),
                ("主回合建议", _config.EnableBoardTurnAdvisor, () => { _config.EnableBoardTurnAdvisor = !_config.EnableBoardTurnAdvisor; _config.Save(); }),
                ("筹码推荐", _config.EnableChipAdvisor, () => { _config.EnableChipAdvisor = !_config.EnableChipAdvisor; _config.Save(); }),
                ("商店推荐", _config.EnableShopAdvisor, () => { _config.EnableShopAdvisor = !_config.EnableShopAdvisor; _config.Save(); }),
                ("战斗推演", _config.EnableCombatAdvisor, () => { _config.EnableCombatAdvisor = !_config.EnableCombatAdvisor; _config.Save(); }),
                ("遥控选路", _config.EnableMoveAdvisor, () => { _config.EnableMoveAdvisor = !_config.EnableMoveAdvisor; _config.Save(); }),
                ("ONNX侧车", _config.EnableOnnxSidecar, () => { _config.EnableOnnxSidecar = !_config.EnableOnnxSidecar; _config.Save(); }),
                ("脱敏录制", _config.RecordDecisionFrames, () => { _config.RecordDecisionFrames = !_config.RecordDecisionFrames; _config.Save(); }),
            };

            for (int i = 0; i < toggles.Length; i++)
            {
                int row = i / 2;
                int col = i % 2;
                var item = toggles[i];
                float bx = padX + col * (colW + gap);
                float by = y + row * (btnH + 5f);

                Color face = item.val ? AdvisorComicChrome.MintDeep : AdvisorComicChrome.Face;
                Color border = item.val ? AdvisorComicChrome.Mint : AdvisorComicChrome.Ink;
                Color txt = item.val ? AdvisorComicChrome.MintSoft : AdvisorComicChrome.TextMuted;
                string cap = $"{item.label} · {(item.val ? "开" : "关")}";

                AdvisorComicChrome.CreateComicButton(body, bx, by, colW, btnH, cap, 11, face, txt, border, () =>
                {
                    item.toggle();
                    ForceRefresh();
                }, corner: 6f);
            }

            y += 4 * (btnH + 5f) + 4f;

            // Scale presets & utility actions
            AdvisorComicChrome.CreateComicButton(body, padX, y, colW, 27f, "重连 ONNX 侧车", 11,
                AdvisorComicChrome.SkyDeep, AdvisorComicChrome.SkySoft, AdvisorComicChrome.Sky,
                () => { _onReconnectSidecar?.Invoke(); ForceRefresh(); }, corner: 6f);

            AdvisorComicChrome.CreateComicButton(body, padX + colW + gap, y, colW, 27f, "重置浮窗位置", 11,
                AdvisorComicChrome.ButtonIdle, AdvisorComicChrome.TextPrimary, AdvisorComicChrome.Ink,
                () => { _config.ResetCopilotLayout(); ForceRefresh(); }, corner: 6f);
            y += 33f;

            string info = $"侧车: {sidecarStatus} · 已录 {recordedFrames} 帧";
            AdvisorComicChrome.AddRoundRect(body, padX, y, cardW, 22f, AdvisorComicChrome.Header, 6f);
            AdvisorComicChrome.CreateLabel(body, padX + 8f, y + 2f, cardW - 16f, 18f, Truncate(info, 36), 10, AdvisorComicChrome.TextSoft);
            y += 26f;

            return y;
        }

        private static Color ResolvePhaseAccent(AdvisorResult popup, BoardTurnPlan turn)
        {
            if (popup != null)
            {
                switch (popup.Kind)
                {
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
