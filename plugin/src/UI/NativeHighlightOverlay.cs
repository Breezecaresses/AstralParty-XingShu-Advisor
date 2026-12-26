using System;
using System.Collections.Generic;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.Scanners;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Mounts non-blocking (touchable=false) XingShu comic-sticker Top-K recommendation badges
    /// directly onto active Astral Party controls:
    ///   - Modal popups (RelicWindow, LandShopWindow, FightWindow, CardWindow remote dice)
    ///   - Main board turn targets (recommended hand effect card, skill button, or move button)
    /// Supports pulse-highlighting a specific action when clicked inside the Copilot panel.
    /// </summary>
    public sealed class NativeHighlightOverlay
    {
        private GComponent _host;
        private GComponent _layer;
        private string _renderedKey = "";

        public void RenderPopup(ScanContext scan, AdvisorResult result, bool enabled, int focusedActionIndex = -1)
        {
            if (!enabled || scan == null || result == null || scan.HostPane == null || scan.HostPane.isDisposed || result.Ranked.Count == 0)
            {
                Clear();
                return;
            }

            string key = "POP|" + (result.FrameSignature ?? "") + "|" + result.EngineSource + "|"
                + (result.Top1 != null ? result.Top1.ActionIndex : -1) + "|" + focusedActionIndex;
            if (_host == scan.HostPane && _layer != null && !_layer.isDisposed && string.Equals(key, _renderedKey, StringComparison.Ordinal))
            {
                return;
            }

            EnsureLayer(scan.HostPane);
            if (_layer == null) return;
            _layer.RemoveChildren(0, -1, true);
            _renderedKey = key;

            for (int rank = 0; rank < result.Ranked.Count; rank++)
            {
                ActionRecommendation rec = result.Ranked[rank];
                if (rec == null) continue;
                if (!scan.ActionTargets.TryGetValue(rec.ActionIndex, out GObject target) || target == null || target.isDisposed || !target.visible)
                {
                    continue;
                }

                bool isFocused = focusedActionIndex >= 0 && rec.ActionIndex == focusedActionIndex;
                if (rank > 2 && !isFocused && string.IsNullOrEmpty(rec.Badge)) continue;

                bool isTop1 = rank == 0;
                bool isBlocked = rec.GuardLocked && rec.Score <= -4.0;

                GetTargetBoundsInHost(target, out float x, out float y, out float w, out float h);

                // Crisp highlight frame on Top-1 or user-focused target
                if ((isTop1 || isFocused) && !isBlocked)
                {
                    Color frameColor = isFocused ? AdvisorComicChrome.Cyan : AdvisorComicChrome.LitGold;
                    var frameGraph = new GGraph { touchable = false };
                    frameGraph.SetXY(x - 3f, y - 3f);
                    frameGraph.SetSize(w + 6f, h + 6f);
                    frameGraph.DrawRect(w + 6f, h + 6f, isFocused ? 4 : 3, frameColor, new Color(frameColor.r, frameColor.g, frameColor.b, 0.08f));
                    _layer.AddChild(frameGraph);
                }

                int pct = (int)Math.Round(rec.Probability * 100.0);
                string tag = string.IsNullOrEmpty(rec.Badge) ? ("#" + (rank + 1)) : rec.Badge;
                string pillText = isBlocked ? tag : (isTop1 ? $"★ {tag} {pct}%" : $"{tag} {pct}%");

                float pillW = Mathf.Clamp(pillText.Length * 11.2f + 18f, 70f, Math.Max(136f, w + 16f));
                float pillH = isTop1 || isFocused ? 25f : 21f;
                float pillX = Mathf.Clamp(x + (w - pillW) * 0.5f, 4f, Math.Max(4f, _host.width - pillW - 4f));
                float pillY = Math.Max(4f, y - pillH - 4f);

                Color fill;
                Color textCol;
                float stroke;
                if (isBlocked)
                {
                    fill = AdvisorComicChrome.Header;
                    textCol = AdvisorComicChrome.TextMuted;
                    stroke = 1.0f;
                }
                else if (isFocused)
                {
                    fill = AdvisorComicChrome.Cyan;
                    textCol = AdvisorComicChrome.TextDarkInk;
                    stroke = 0f;
                }
                else if (isTop1)
                {
                    fill = AdvisorComicChrome.LitGold;
                    textCol = AdvisorComicChrome.TextDarkInk;
                    stroke = 0f;
                }
                else if (rank == 1)
                {
                    fill = AdvisorComicChrome.SkyDeep;
                    textCol = AdvisorComicChrome.SkySoft;
                    stroke = 1.1f;
                }
                else
                {
                    fill = AdvisorComicChrome.Face;
                    textCol = AdvisorComicChrome.TextSoft;
                    stroke = 1.0f;
                }

                AdvisorComicChrome.AddComicPill(_layer, pillX, pillY, pillW, pillH, fill, AdvisorComicChrome.Ink, dieCut: isTop1 || isFocused);
                AdvisorComicChrome.CreateLabel(
                    _layer, pillX + 2f, pillY, pillW - 4f, pillH,
                    pillText, isTop1 || isFocused ? 12 : 11, textCol,
                    bold: true, align: AlignType.Center, valign: VertAlignType.Middle, stroke: stroke);
            }
        }

        /// <summary>
        /// Renders a clean single Top-1 comic sticker badge on the recommended main-turn control
        /// (playable effect card in hand, active skill button, or move button).
        /// </summary>
        public void RenderBoardTurn(BoardTurnScanContext scan, BoardTurnPlan plan, bool enabled, string focusedKey = null)
        {
            if (!enabled || scan == null || plan == null || scan.HandContainer == null || scan.HandContainer.isDisposed || plan.Steps.Count == 0)
            {
                Clear();
                return;
            }

            CopilotStepAdvice targetStep = null;
            if (!string.IsNullOrEmpty(focusedKey))
            {
                for (int i = 0; i < plan.Steps.Count; i++)
                {
                    if (string.Equals(plan.Steps[i].NativeTargetKey, focusedKey, StringComparison.Ordinal))
                    {
                        targetStep = plan.Steps[i];
                        break;
                    }
                }
            }
            if (targetStep == null)
            {
                for (int i = 0; i < plan.Steps.Count; i++)
                {
                    if (!string.IsNullOrEmpty(plan.Steps[i].NativeTargetKey) && scan.NativeTargets.ContainsKey(plan.Steps[i].NativeTargetKey))
                    {
                        targetStep = plan.Steps[i];
                        break;
                    }
                }
            }

            if (targetStep == null || !scan.NativeTargets.TryGetValue(targetStep.NativeTargetKey, out GObject target)
                || target == null || target.isDisposed || !target.visible)
            {
                Clear();
                return;
            }

            string key = "TURN|" + plan.Signature + "|" + targetStep.NativeTargetKey + "|" + (focusedKey ?? "");
            if (_host == scan.HandContainer && _layer != null && !_layer.isDisposed && string.Equals(key, _renderedKey, StringComparison.Ordinal))
            {
                return;
            }

            EnsureLayer(scan.HandContainer);
            if (_layer == null) return;
            _layer.RemoveChildren(0, -1, true);
            _renderedKey = key;

            GetTargetBoundsInHost(target, out float x, out float y, out float w, out float h);
            string badgeText = "★ " + (string.IsNullOrEmpty(targetStep.Badge) ? "推荐" : targetStep.Badge);
            float pillW = Mathf.Clamp(badgeText.Length * 11.5f + 16f, 76f, 132f);
            float pillH = 24f;
            float pillX = Mathf.Clamp(x + (w - pillW) * 0.5f, 4f, Math.Max(4f, _host.width - pillW - 4f));
            float pillY = Math.Max(4f, y - pillH - 6f);

            Color fill = targetStep.IsAlert ? AdvisorComicChrome.Crimson : AdvisorComicChrome.LitGold;
            Color txt = targetStep.IsAlert ? AdvisorComicChrome.TextPrimary : AdvisorComicChrome.TextDarkInk;
            AdvisorComicChrome.AddComicPill(_layer, pillX, pillY, pillW, pillH, fill, AdvisorComicChrome.Ink, dieCut: true);
            AdvisorComicChrome.CreateLabel(
                _layer, pillX + 2f, pillY, pillW - 4f, pillH,
                badgeText, 12, txt, bold: true, align: AlignType.Center, valign: VertAlignType.Middle,
                stroke: targetStep.IsAlert ? 1.1f : 0f);
        }

        private void GetTargetBoundsInHost(GObject target, out float x, out float y, out float w, out float h)
        {
            Vector2 topLeft = target.LocalToGlobal(Vector2.zero);
            Vector2 botRight = target.LocalToGlobal(new Vector2(target.width, target.height));
            Vector2 localTL = _host.GlobalToLocal(topLeft);
            Vector2 localBR = _host.GlobalToLocal(botRight);
            x = Math.Min(localTL.x, localBR.x);
            y = Math.Min(localTL.y, localBR.y);
            w = Math.Max(42f, Math.Abs(localBR.x - localTL.x));
            h = Math.Max(28f, Math.Abs(localBR.y - localTL.y));
        }

        private void EnsureLayer(GComponent host)
        {
            if (_host == host && _layer != null && !_layer.isDisposed) return;
            Clear();
            _host = host;
            _layer = new GComponent
            {
                name = "XINGSHU_AdvisorNativeBadges",
                touchable = false,
                opaque = false,
            };
            _layer.SetSize(host.width, host.height);
            host.AddChild(_layer);
        }

        public void Clear()
        {
            _renderedKey = "";
            if (_layer != null)
            {
                try
                {
                    if (!_layer.isDisposed)
                    {
                        _layer.RemoveFromParent();
                        _layer.Dispose();
                    }
                }
                catch { }
                _layer = null;
            }
            _host = null;
        }
    }
}
