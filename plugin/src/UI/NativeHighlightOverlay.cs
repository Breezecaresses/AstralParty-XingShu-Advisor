using System;
using System.Collections.Generic;
using System.Text;
using FairyGUI;
using UI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.Scanners;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Mounts strictly non-blocking (touchable=false) tactical box-frames and probability stickers
    /// directly onto live Astral Party controls:
    ///   - Hand cards (UIHandCard_Button_Card): mounts directly inside com_Card so the box-frame
    ///     and probability badge rotate, fan, hover-zoom (0.44x -> 0.72x), and drag with pixel-exact
    ///     alignment and ZERO drift onto neighboring cards!
    ///   - Skill/Card target selectors (BattleSelectMonsterWindow &amp; player target avatars):
    ///     draws full-perimeter tactical box frames with corner brackets + probability pills on Top-K targets.
    ///   - Relic / Shop / Fight / RemoteDice windows &amp; main-turn Skill/Move buttons.
    /// </summary>
    public sealed class NativeHighlightOverlay
    {
        private GComponent _host;
        private GComponent _layer;
        private readonly List<GComponent> _attachedCardFrames = new List<GComponent>(8);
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

            ClearCardFrames();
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
                bool isTop1 = rank == 0;
                bool isTop2 = rank == 1 && rec.Probability >= 0.16;
                bool isBlocked = rec.GuardLocked && rec.Score <= -4.0;
                if (rank > 2 && !isFocused && string.IsNullOrEmpty(rec.Badge)) continue;

                int pct = (int)Math.Round(rec.Probability * 100.0);
                string tag = string.IsNullOrEmpty(rec.Badge) ? ("#" + (rank + 1)) : rec.Badge;
                string pillText = isBlocked ? tag : (isTop1 ? $"★ {tag} {pct}%" : $"{tag} {pct}%");

                // Battle cards in FightWindow are UIHandCard_Button_Card -> mount directly onto com_Card!
                if (target is UIHandCard_Button_Card handCardBtn && !handCardBtn.IsRelease)
                {
                    if ((isTop1 || isTop2 || isFocused) && !isBlocked)
                    {
                        Color accent = isFocused ? AdvisorComicChrome.Cyan : (isTop1 ? AdvisorComicChrome.LitGold : AdvisorComicChrome.Sky);
                        AttachCardBoxFrame(handCardBtn, accent, pillText, isPrimary: isTop1 || isFocused);
                    }
                    continue;
                }

                GetTargetBoundsInHost(target, out float x, out float y, out float w, out float h);

                // Full tactical lock-on box-frame on Top-1, Focused, and strong Top-2 targets!
                if (!isBlocked && (isTop1 || isFocused || isTop2))
                {
                    Color frameColor = isFocused
                        ? AdvisorComicChrome.Cyan
                        : (isTop1 ? AdvisorComicChrome.LitGold : AdvisorComicChrome.Sky);
                    float pad = isTop1 || isFocused ? 4f : 2f;
                    AdvisorComicChrome.AddTacticalBoxFrame(
                        _layer,
                        x - pad, y - pad, w + pad * 2f, h + pad * 2f,
                        frameColor,
                        thickness: (isTop1 || isFocused) ? 3.5f : 2.5f,
                        cornerLen: (isTop1 || isFocused) ? 16f : 10f,
                        fillAlpha: (isTop1 || isFocused) ? 0.10f : 0.05f);
                }

                float pillW = Mathf.Clamp(pillText.Length * 11.4f + 20f, 74f, Math.Max(150f, w + 24f));
                float pillH = isTop1 || isFocused ? 26f : 22f;
                float pillX = Mathf.Clamp(x + (w - pillW) * 0.5f, 4f, Math.Max(4f, _host.width - pillW - 4f));
                float pillY = Math.Max(4f, y - pillH - 6f);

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
        /// Renders pixel-accurate rotated card box-frames + probability stickers directly inside
        /// recommended hand cards' com_Card, PLUS tactical frames on active Skill / Move buttons.
        /// </summary>
        public void RenderBoardTurn(BoardTurnScanContext scan, BoardTurnPlan plan, bool enabled, string focusedKey = null)
        {
            if (!enabled || scan == null || plan == null || scan.HandContainer == null || scan.HandContainer.isDisposed)
            {
                Clear();
                return;
            }

            // Build cache key incorporating hand card advices + focused target
            var kb = new StringBuilder("TURN|");
            kb.Append(plan.Signature).Append('|').Append(focusedKey ?? "");
            for (int i = 0; i < Math.Min(2, plan.PlayableCardAdvices.Count); i++)
            {
                var c = plan.PlayableCardAdvices[i];
                kb.Append('|').Append(c.CardGuid).Append(':').Append(Mathf.RoundToInt((float)(c.Probability * 100.0)));
            }
            string key = kb.ToString();

            if (_host == scan.HandContainer && _layer != null && !_layer.isDisposed && string.Equals(key, _renderedKey, StringComparison.Ordinal))
            {
                // Verify attached card frames weren't disposed by card pool release
                bool allAlive = true;
                for (int i = 0; i < _attachedCardFrames.Count; i++)
                {
                    var f = _attachedCardFrames[i];
                    if (f == null || f.isDisposed || f.parent == null || !f.parent.visible)
                    {
                        allAlive = false;
                        break;
                    }
                }
                if (allAlive) return;
            }

            ClearCardFrames();
            EnsureLayer(scan.HandContainer);
            if (_layer == null) return;
            _layer.RemoveChildren(0, -1, true);
            _renderedKey = key;

            // 1) Attach rotated tactical box-frames + probability directly onto Top-K playable hand cards!
            int framedCards = 0;
            for (int i = 0; i < plan.PlayableCardAdvices.Count; i++)
            {
                var adv = plan.PlayableCardAdvices[i];
                string guidKey = adv.CardGuid > 0 ? ("guid:" + adv.CardGuid) : "";
                string slotKey = "card:" + adv.SlotIndex;
                bool isFocused = !string.IsNullOrEmpty(focusedKey) &&
                    (string.Equals(focusedKey, guidKey, StringComparison.Ordinal) || string.Equals(focusedKey, slotKey, StringComparison.Ordinal));

                bool shouldFrame = isFocused || (adv.IsRecommended && framedCards < 2 && (framedCards == 0 || adv.Probability >= 0.18));
                if (!shouldFrame) continue;

                GObject targetObj = null;
                if (!string.IsNullOrEmpty(guidKey)) scan.NativeTargets.TryGetValue(guidKey, out targetObj);
                if (targetObj == null) scan.NativeTargets.TryGetValue(slotKey, out targetObj);

                if (targetObj is UIHandCard_Button_Card cardBtn && !cardBtn.isDisposed && cardBtn.visible && !cardBtn.IsRelease)
                {
                    bool isPrimary = isFocused || framedCards == 0;
                    int pct = (int)Math.Round(adv.Probability * 100.0);
                    string label = isPrimary ? $"★ {adv.Badge} {pct}%" : $"{adv.Badge} {pct}%";
                    Color accent = isFocused ? AdvisorComicChrome.Cyan : (isPrimary ? AdvisorComicChrome.LitGold : AdvisorComicChrome.Sky);
                    AttachCardBoxFrame(cardBtn, accent, label, isPrimary);
                    framedCards++;
                }
            }

            // 2) Draw tactical box-frame + probability pill on Skill or Move button when recommended or focused
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var step = plan.Steps[i];
                if (step == null || string.IsNullOrEmpty(step.NativeTargetKey)) continue;
                bool isSkill = string.Equals(step.NativeTargetKey, "skill", StringComparison.Ordinal);
                bool isMove = string.Equals(step.NativeTargetKey, "move", StringComparison.Ordinal);
                if (!isSkill && !isMove) continue;

                bool isFocused = string.Equals(focusedKey, step.NativeTargetKey, StringComparison.Ordinal);
                bool isTop = i == 0;
                // Show Skill frame if Top-1, Focused, or ready with >=30% prob; show Move frame if Top-1 or Focused
                bool showBtn = isFocused || isTop || (isSkill && step.Probability >= 0.30);
                if (!showBtn) continue;

                if (!scan.NativeTargets.TryGetValue(step.NativeTargetKey, out GObject btnObj) || btnObj == null || btnObj.isDisposed || !btnObj.visible)
                {
                    continue;
                }

                GetTargetBoundsInHost(btnObj, out float x, out float y, out float w, out float h);
                int pct = (int)Math.Round(step.Probability * 100.0);
                Color accent = isFocused
                    ? AdvisorComicChrome.Cyan
                    : (isTop ? AdvisorComicChrome.LitGold : (isSkill ? AdvisorComicChrome.Mint : AdvisorComicChrome.Sky));

                AdvisorComicChrome.AddTacticalBoxFrame(
                    _layer, x - 3f, y - 3f, w + 6f, h + 6f,
                    accent, thickness: isTop || isFocused ? 3.2f : 2.2f, cornerLen: 11f, fillAlpha: 0.08f);

                string tag = string.IsNullOrEmpty(step.Badge) ? (isSkill ? "技能" : "移动") : step.Badge;
                string pillText = (isTop || isFocused) ? $"★ {tag} {pct}%" : $"{tag} {pct}%";
                float pillW = Mathf.Clamp(pillText.Length * 10.8f + 16f, 78f, 148f);
                float pillH = isTop || isFocused ? 24f : 21f;
                float pillX = Mathf.Clamp(x + (w - pillW) * 0.5f, 4f, Math.Max(4f, _host.width - pillW - 4f));
                float pillY = Math.Max(4f, y - pillH - 6f);

                Color txtCol = (accent == AdvisorComicChrome.LitGold || accent == AdvisorComicChrome.Cyan || accent == AdvisorComicChrome.Mint)
                    ? AdvisorComicChrome.TextDarkInk
                    : AdvisorComicChrome.TextPrimary;
                AdvisorComicChrome.AddComicPill(_layer, pillX, pillY, pillW, pillH, accent, AdvisorComicChrome.Ink, dieCut: isTop || isFocused);
                AdvisorComicChrome.CreateLabel(
                    _layer, pillX + 2f, pillY, pillW - 4f, pillH,
                    pillText, isTop || isFocused ? 11 : 10, txtCol,
                    bold: true, align: AlignType.Center, valign: VertAlignType.Middle,
                    stroke: txtCol == AdvisorComicChrome.TextDarkInk ? 0f : 1.0f);
            }
        }

        /// <summary>
        /// Mounts a child overlay directly inside UIHandCard_Button_Card.com_Card so the box-frame and
        /// probability badge inherit the card's exact fan rotation, 0.44x/0.72x scale, hover lift, and drag!
        /// </summary>
        private void AttachCardBoxFrame(UIHandCard_Button_Card cardBtn, Color accentColor, string pillText, bool isPrimary)
        {
            if (cardBtn == null || cardBtn.isDisposed) return;

            GComponent hostFace = (cardBtn.com_Card != null && !cardBtn.com_Card.isDisposed && cardBtn.com_Card.width > 40f)
                ? (GComponent)cardBtn.com_Card
                : cardBtn;

            var stale = hostFace.GetChild("XINGSHU_AdvisorCardFrame");
            if (stale != null && !stale.isDisposed)
            {
                stale.RemoveFromParent();
                stale.Dispose();
            }

            float w = hostFace.width;
            float h = hostFace.height;
            if (w < 40f || h < 50f) return;

            // com_Card is rendered at zoomOutScale = 0.44x in hand (typical unscaled width ~350..420px).
            // Scale stroke & badge proportionally so it looks razor-sharp at both 0.44x resting and 0.72x hover!
            float k = Mathf.Clamp(w / 170f, 1.0f, 2.7f);

            var overlay = new GComponent
            {
                name = "XINGSHU_AdvisorCardFrame",
                touchable = false,
                opaque = false,
            };
            overlay.SetXY(0f, 0f);
            overlay.SetSize(w, h);

            float inset = 2f * k;
            AdvisorComicChrome.AddTacticalBoxFrame(
                overlay,
                inset, inset, w - inset * 2f, h - inset * 2f,
                accentColor,
                thickness: (isPrimary ? 4.4f : 3.2f) * k,
                cornerLen: (isPrimary ? 22f : 15f) * k,
                fillAlpha: isPrimary ? 0.11f : 0.06f);

            // Die-cut comic probability banner pinned near the top center of the card face
            int fontSize = Mathf.RoundToInt((isPrimary ? 13.5f : 12f) * k);
            float pillH = (isPrimary ? 28f : 24f) * k;
            float pillW = Mathf.Clamp((pillText.Length * 11.2f + 22f) * k, 88f * k, w - 12f * k);
            float pillX = (w - pillW) * 0.5f;
            float pillY = 10f * k;

            Color pillFill = isPrimary ? accentColor : AdvisorComicChrome.SkyDeep;
            Color txtCol = (pillFill == AdvisorComicChrome.LitGold || pillFill == AdvisorComicChrome.Cyan)
                ? AdvisorComicChrome.TextDarkInk
                : AdvisorComicChrome.SkySoft;

            AdvisorComicChrome.AddComicPill(overlay, pillX, pillY, pillW, pillH, pillFill, AdvisorComicChrome.Ink, dieCut: isPrimary);
            AdvisorComicChrome.CreateLabel(
                overlay, pillX + 3f * k, pillY, pillW - 6f * k, pillH,
                pillText, fontSize, txtCol,
                bold: true, align: AlignType.Center, valign: VertAlignType.Middle,
                stroke: txtCol == AdvisorComicChrome.TextDarkInk ? 0f : 1.2f * k);

            hostFace.AddChild(overlay);
            _attachedCardFrames.Add(overlay);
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
            ClearLayerOnly();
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

        private void ClearCardFrames()
        {
            for (int i = 0; i < _attachedCardFrames.Count; i++)
            {
                var f = _attachedCardFrames[i];
                if (f == null) continue;
                try
                {
                    if (!f.isDisposed)
                    {
                        f.RemoveFromParent();
                        f.Dispose();
                    }
                }
                catch { }
            }
            _attachedCardFrames.Clear();
        }

        private void ClearLayerOnly()
        {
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

        public void Clear()
        {
            _renderedKey = "";
            ClearCardFrames();
            ClearLayerOnly();
        }
    }
}
