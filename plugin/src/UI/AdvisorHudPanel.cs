using System;
using System.Text;
using FairyGUI;
using UnityEngine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Compact draggable FairyGUI top-right tactical HUD displaying Top-3 ranked recommendations,
    /// confidence percentages, concise tactical reasoning, and live Phase 1 / Phase 2 ONNX engine badge.
    /// </summary>
    public sealed class AdvisorHudPanel
    {
        private GComponent _root;
        private GGraph _bg;
        private GTextField _titleLabel;
        private GTextField _bodyLabel;
        private GTextField _footerLabel;
        private bool _collapsed;
        private string _lastRenderSig = "";

        public void Render(AdvisorResult result, string sidecarStatus, bool visible)
        {
            if (!visible || result == null || result.Kind == DecisionKind.None || result.Ranked.Count == 0)
            {
                Hide();
                return;
            }

            EnsureCreated();
            if (_root == null || _root.isDisposed) return;
            _root.visible = true;

            string sig = (result.FrameSignature ?? "") + "|" + result.EngineSource + "|" + (_collapsed ? "1" : "0") + "|" + sidecarStatus;
            if (string.Equals(sig, _lastRenderSig, StringComparison.Ordinal)) return;
            _lastRenderSig = sig;

            bool isOnnx = result.EngineSource != null && result.EngineSource.IndexOf("onnx", StringComparison.OrdinalIgnoreCase) >= 0;
            string modeTag = isOnnx
                ? (result.EngineSource.IndexOf("uxguard", StringComparison.OrdinalIgnoreCase) >= 0 ? "ONNX+Guard" : "ONNX 模型")
                : "规则推演";

            _titleLabel.text = _collapsed
                ? $"[战术顾问 · {modeTag}] {result.Headline}  (点击展开)"
                : $"星枢战术顾问 · {modeTag}  [点击折叠]";

            if (_collapsed)
            {
                _bodyLabel.visible = false;
                _footerLabel.visible = false;
                Resize(330f, 34f);
                return;
            }

            _bodyLabel.visible = true;
            _footerLabel.visible = true;

            var sb = new StringBuilder(256);
            sb.Append(result.Headline).Append('\n');
            int maxRows = Math.Min(3, result.Ranked.Count);
            for (int i = 0; i < maxRows; i++)
            {
                var r = result.Ranked[i];
                int pct = (int)Math.Round(r.Probability * 100.0);
                string prefix = i == 0 ? "★ " : $"#{i + 1} ";
                sb.Append(prefix)
                  .Append(r.Label)
                  .Append("  ")
                  .Append(pct).Append("%");
                if (!string.IsNullOrEmpty(r.Badge)) sb.Append(" [").Append(r.Badge).Append(']');
                sb.Append('\n');
                if (!string.IsNullOrEmpty(r.Reason))
                {
                    sb.Append("   ").Append(r.Reason).Append('\n');
                }
            }

            _bodyLabel.text = sb.ToString().TrimEnd();
            _footerLabel.text = $"状态: {sidecarStatus} · 只读顾问(无自动点击)";

            float bodyH = Math.Max(78f, _bodyLabel.textHeight + 12f);
            float totalH = 34f + bodyH + 22f;
            _bodyLabel.SetXY(12f, 32f);
            _bodyLabel.SetSize(336f, bodyH);
            _footerLabel.SetXY(12f, 32f + bodyH + 2f);
            _footerLabel.SetSize(336f, 18f);
            Resize(360f, totalH);
        }

        private void EnsureCreated()
        {
            if (_root != null && !_root.isDisposed) return;
            var gRoot = GRoot.inst;
            if (gRoot == null) return;

            _root = new GComponent
            {
                name = "XINGSHU_AdvisorHud",
                draggable = true,
                opaque = true,
                sortingOrder = 960,
            };
            float x = Math.Max(20f, gRoot.width - 390f);
            _root.SetXY(x, 86f);

            _bg = new GGraph();
            _root.AddChild(_bg);

            _titleLabel = new GTextField { autoSize = AutoSizeType.None, touchable = true };
            var tfTitle = _titleLabel.textFormat;
            tfTitle.size = 13;
            tfTitle.bold = true;
            tfTitle.color = new Color(0.98f, 0.84f, 0.42f, 1f);
            _titleLabel.textFormat = tfTitle;
            _titleLabel.SetXY(12f, 6f);
            _titleLabel.SetSize(336f, 22f);
            _titleLabel.onClick.Add(() =>
            {
                _collapsed = !_collapsed;
                _lastRenderSig = "";
            });
            _root.AddChild(_titleLabel);

            _bodyLabel = new GTextField { autoSize = AutoSizeType.Height, touchable = false };
            var tfBody = _bodyLabel.textFormat;
            tfBody.size = 12;
            tfBody.lineSpacing = 4;
            tfBody.color = new Color(0.91f, 0.94f, 0.98f, 1f);
            _bodyLabel.textFormat = tfBody;
            _root.AddChild(_bodyLabel);

            _footerLabel = new GTextField { autoSize = AutoSizeType.None, touchable = false };
            var tfFoot = _footerLabel.textFormat;
            tfFoot.size = 10;
            tfFoot.color = new Color(0.58f, 0.66f, 0.76f, 0.92f);
            _footerLabel.textFormat = tfFoot;
            _root.AddChild(_footerLabel);

            Resize(360f, 140f);
            gRoot.AddChild(_root);
        }

        private void Resize(float w, float h)
        {
            if (_root == null || _bg == null) return;
            _root.SetSize(w, h);
            _bg.SetSize(w, h);
            _bg.DrawRect(w, h, 2, new Color(0.95f, 0.76f, 0.24f, 0.78f), new Color(0.08f, 0.10f, 0.14f, 0.92f));
        }

        public void Hide()
        {
            if (_root != null && !_root.isDisposed) _root.visible = false;
        }

        public void Dispose()
        {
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
        }
    }
}
