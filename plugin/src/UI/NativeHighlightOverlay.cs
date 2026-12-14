using System;
using System.Collections.Generic;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.Scanners;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Mounts non-intrusive, non-blocking (touchable=false) FairyGUI Top-K tactical badges
    /// and subtle highlight frames directly onto active Astral Party decision controls
    /// (RelicWindow, LandShopWindow, FightWindow, CardWindow).
    /// </summary>
    public sealed class NativeHighlightOverlay
    {
        private GComponent _host;
        private GComponent _layer;
        private string _renderedKey = "";

        public void Render(ScanContext scan, AdvisorResult result, bool enabled)
        {
            if (!enabled || scan == null || result == null || scan.HostPane == null || scan.HostPane.isDisposed || result.Ranked.Count == 0)
            {
                Clear();
                return;
            }

            string key = (result.FrameSignature ?? "") + "|" + result.EngineSource + "|" + (result.Top1 != null ? result.Top1.ActionIndex : -1);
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

                // Only highlight Top-3 or explicit bad/blocked indicators to avoid clutter
                if (rank > 2 && string.IsNullOrEmpty(rec.Badge)) continue;

                bool isTop1 = rank == 0;
                bool isBlocked = rec.GuardLocked && rec.Score <= -4.0;
                Color border = isBlocked
                    ? new Color(0.55f, 0.58f, 0.64f, 0.75f)
                    : (isTop1
                        ? new Color(0.98f, 0.78f, 0.22f, 0.96f)   // Warm amber gold for Top-1
                        : (rank == 1
                            ? new Color(0.24f, 0.76f, 0.88f, 0.88f) // Teal cyan for Top-2
                            : new Color(0.62f, 0.68f, 0.78f, 0.72f)));

                Color bg = isTop1
                    ? new Color(0.11f, 0.13f, 0.18f, 0.94f)
                    : new Color(0.09f, 0.11f, 0.15f, 0.88f);

                // Transform target bounds into _host local coordinates
                Vector2 topLeft = target.LocalToGlobal(Vector2.zero);
                Vector2 botRight = target.LocalToGlobal(new Vector2(target.width, target.height));
                Vector2 localTL = _host.GlobalToLocal(topLeft);
                Vector2 localBR = _host.GlobalToLocal(botRight);
                float x = Math.Min(localTL.x, localBR.x);
                float y = Math.Min(localTL.y, localBR.y);
                float w = Math.Max(42f, Math.Abs(localBR.x - localTL.x));
                float h = Math.Max(28f, Math.Abs(localBR.y - localTL.y));

                // Subtle frame around Top-1 target
                if (isTop1 && !isBlocked)
                {
                    var frameGraph = new GGraph { touchable = false };
                    frameGraph.SetXY(x - 3f, y - 3f);
                    frameGraph.SetSize(w + 6f, h + 6f);
                    frameGraph.DrawRoundRect(w + 6f, h + 6f, new Color(0f, 0f, 0f, 0f), new[] { 10f, 10f, 10f, 10f });
                    // Draw crisp outline using DrawRect border
                    frameGraph.DrawRect(w + 6f, h + 6f, 3, border, new Color(0.98f, 0.78f, 0.22f, 0.08f));
                    _layer.AddChild(frameGraph);
                }

                // Top pill badge
                int pct = (int)Math.Round(rec.Probability * 100.0);
                string tag = string.IsNullOrEmpty(rec.Badge) ? ("#" + (rank + 1)) : rec.Badge;
                string pillText = isBlocked ? tag : $"{tag} {pct}%";

                float pillW = Mathf.Clamp(pillText.Length * 11.5f + 16f, 64f, Math.Max(118f, w));
                float pillH = isTop1 ? 24f : 20f;
                float pillX = x + (w - pillW) * 0.5f;
                float pillY = Math.Max(4f, y - pillH - 4f);

                var pillBg = new GGraph { touchable = false };
                pillBg.SetXY(pillX, pillY);
                pillBg.SetSize(pillW, pillH);
                pillBg.DrawRect(pillW, pillH, isTop1 ? 2 : 1, border, bg);
                _layer.AddChild(pillBg);

                var lbl = new GTextField { touchable = false };
                lbl.autoSize = AutoSizeType.None;
                lbl.align = AlignType.Center;
                lbl.verticalAlign = VertAlignType.Middle;
                lbl.SetXY(pillX, pillY);
                lbl.SetSize(pillW, pillH);
                var tf = lbl.textFormat;
                tf.size = isTop1 ? 13 : 11;
                tf.bold = isTop1;
                tf.color = isTop1 ? new Color(1f, 0.90f, 0.45f, 1f) : new Color(0.88f, 0.94f, 1f, 0.96f);
                lbl.textFormat = tf;
                lbl.text = pillText;
                _layer.AddChild(lbl);
            }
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
