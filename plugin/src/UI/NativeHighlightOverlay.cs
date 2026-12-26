using System;
using System.Collections.Generic;
using System.Text;
using Core.Scene;
using FairyGUI;
using UI;
using UnityEngine;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;
using XingShu.Advisor.Scanners;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Mounts strictly non-blocking (touchable=false) tactical box-frames, probability stickers,
    /// and 3D board landing beacons directly onto live Astral Party controls:
    ///   - Hand cards (UIHandCard_Button_Card) &amp; Shop cards (UILandShop_Button_Card): mounts directly
    ///     inside com_Card so box-frames and probability stickers stay pixel-locked through async GList
    ///     layout, cut_in tweens, fan rotation, hover zoom (0.44x -> 0.72x), and drag — ZERO drift!
    ///   - Relic cards (UIRelic_Button_Item) &amp; Monster target cards (UIButton_MonsterItem): mounts
    ///     directly inside each card button so scrolling / layout shifts NEVER offset the highlight box!
    ///   - Non-card buttons (Fight / RemoteDice / Skill / Move): tracks live screen geometry hash so
    ///     any delayed layout re-aligns automatically on the very next scan tick.
    ///   - Post-dice ForkRoute: projects 3D UnitLand &amp; MoveArrow world coordinates onto FairyGUI
    ///     screen space to display glowing landing recommendation beacons &amp; probabilities!
    /// </summary>
    public sealed class NativeHighlightOverlay
    {
        private const string ChildFrameName = "XINGSHU_AdvisorCardFrame";

        private GComponent _host;
        private GComponent _layer;
        private readonly List<GComponent> _attachedCardFrames = new List<GComponent>(12);
        private string _renderedKey = "";

        public void RenderPopup(ScanContext scan, AdvisorResult result, bool enabled, int focusedActionIndex = -1)
        {
            if (!enabled || scan == null || result == null || scan.HostPane == null || scan.HostPane.isDisposed || result.Ranked.Count == 0)
            {
                Clear();
                return;
            }

            if (scan.IsWorldOverlayOnly && result.Kind == DecisionKind.ForkRoute)
            {
                RenderForkRouteWorld(scan, result, focusedActionIndex);
                return;
            }

            // Build cache key WITH live rounded bounds of every non-child-mounted target!
            // Fixes async GList layout / tween drift (e.g., LandShopWindow opening at x=0 before layout pass).
            var kb = new StringBuilder("POP|");
            kb.Append(result.FrameSignature ?? "").Append('|').Append(result.EngineSource).Append('|')
              .Append(result.Top1 != null ? result.Top1.ActionIndex : -1).Append('|').Append(focusedActionIndex);

            EnsureLayer(scan.HostPane);
            if (_layer == null) return;

            for (int r = 0; r < result.Ranked.Count; r++)
            {
                var rec = result.Ranked[r];
                if (rec == null || !scan.ActionTargets.TryGetValue(rec.ActionIndex, out GObject t) || t == null || t.isDisposed) continue;
                if (IsDirectChildMountedTarget(t))
                {
                    kb.Append("|C").Append(rec.ActionIndex).Append(':').Append(t.visible ? '1' : '0');
                }
                else
                {
                    GetTargetBoundsInHost(t, out float tx, out float ty, out float tw, out float th);
                    kb.Append('|').Append(rec.ActionIndex).Append(':')
                      .Append(Mathf.RoundToInt(tx)).Append(',').Append(Mathf.RoundToInt(ty)).Append(',')
                      .Append(Mathf.RoundToInt(tw)).Append('x').Append(Mathf.RoundToInt(th));
                }
            }
            string key = kb.ToString();

            if (_host == scan.HostPane && string.Equals(key, _renderedKey, StringComparison.Ordinal) && AreAttachedFramesAlive())
            {
                return;
            }

            ClearCardFrames();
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
                bool isAlreadyMarked = string.Equals(rec.Badge, "已标记", StringComparison.Ordinal);
                bool isBlocked = (rec.GuardLocked && rec.Score <= -4.0) || isAlreadyMarked;
                bool isSkipBtn = string.Equals(rec.ActionType, "skip_shop", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rec.ActionType, "finish_cards", StringComparison.OrdinalIgnoreCase);

                // Keep leave/skip buttons uncluttered unless they are actually Top-1 or user-focused!
                if (isSkipBtn && !isTop1 && !isFocused) continue;
                if (rank > 2 && !isFocused && !isAlreadyMarked && string.IsNullOrEmpty(rec.Badge)) continue;

                int pct = (int)Math.Round(rec.Probability * 100.0);
                string tag = string.IsNullOrEmpty(rec.Badge) ? ("#" + (rank + 1)) : rec.Badge;
                string pillText = isBlocked ? tag : (isTop1 ? $"★ {tag} {pct}%" : $"{tag} {pct}%");

                // 1) Direct child mounting onto card faces (100% immune to GList layout/tween/scroll/rotation offsets!)
                if (target is UIHandCard_Button_Card handCardBtn && !handCardBtn.IsRelease)
                {
                    if ((isTop1 || isTop2 || isFocused) && !isBlocked)
                    {
                        Color accent = isFocused ? AdvisorComicChrome.Cyan : (isTop1 ? AdvisorComicChrome.LitGold : AdvisorComicChrome.Sky);
                        AttachDirectBoxFrame(ResolveCardFace(handCardBtn.com_Card, handCardBtn), accent, pillText, isPrimary: isTop1 || isFocused, showFrame: true);
                    }
                    continue;
                }

                if (target is UILandShop_Button_Card shopBtn)
                {
                    // Mount directly inside shopBtn.com_Card so it locks tightly to each visible shop card!
                    Color accent = isBlocked
                        ? AdvisorComicChrome.TextMuted
                        : (isFocused ? AdvisorComicChrome.Cyan : (isTop1 ? AdvisorComicChrome.LitGold : (rank == 1 ? AdvisorComicChrome.Sky : AdvisorComicChrome.TextSoft)));
                    bool drawBox = !isBlocked && (isTop1 || isTop2 || isFocused);
                    AttachDirectBoxFrame(ResolveCardFace(shopBtn.com_Card, shopBtn), accent, pillText, isPrimary: isTop1 || isFocused, showFrame: drawBox, isBlocked: isBlocked);
                    continue;
                }

                if (target is UIRelic_Button_Item relicBtn)
                {
                    Color accent = isFocused ? AdvisorComicChrome.Cyan : (isTop1 ? AdvisorComicChrome.LitGold : (rank == 1 ? AdvisorComicChrome.Sky : AdvisorComicChrome.TextSoft));
                    bool drawBox = !isBlocked && (isTop1 || isTop2 || isFocused);
                    AttachDirectBoxFrame(relicBtn, accent, pillText, isPrimary: isTop1 || isFocused, showFrame: drawBox, isBlocked: isBlocked, topInsetPx: 6f);
                    continue;
                }

                if (target is UIButton_MonsterItem monsterBtn)
                {
                    Color accent = isBlocked
                        ? AdvisorComicChrome.TextMuted
                        : (isFocused ? AdvisorComicChrome.Cyan : (isTop1 ? AdvisorComicChrome.LitGold : (rank == 1 ? AdvisorComicChrome.Sky : AdvisorComicChrome.TextSoft)));
                    bool drawBox = !isBlocked && (isTop1 || isTop2 || isFocused);
                    AttachDirectBoxFrame(monsterBtn, accent, pillText, isPrimary: isTop1 || isFocused, showFrame: drawBox, isBlocked: isBlocked, topInsetPx: 4f);
                    continue;
                }

                // 2) Host-layer overlay for standard buttons (Fight Defend/Dodge/PK, RemoteDice, PlayerInfo, Leave/Reset)
                GetTargetBoundsInHost(target, out float x, out float y, out float w, out float h);
                if (w < 8f || h < 8f) continue;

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
                        cornerLen: (isTop1 || isFocused) ? 14f : 9f,
                        fillAlpha: (isTop1 || isFocused) ? 0.10f : 0.05f);
                }

                float pillW = Mathf.Clamp(pillText.Length * 11.4f + 20f, 74f, Math.Max(150f, w + 24f));
                float pillH = isTop1 || isFocused ? 25f : 21f;
                float pillX = Mathf.Clamp(x + (w - pillW) * 0.5f, 4f, Math.Max(4f, _host.width - pillW - 4f));
                // Place skip/leave badge cleanly BELOW the button so it NEVER obscures button text ("返回" / "完成")!
                float pillY = isSkipBtn
                    ? Math.Min(_host.height - pillH - 4f, y + h + 5f)
                    : Math.Max(4f, y - pillH - 6f);

                DrawOverlayPill(_layer, pillX, pillY, pillW, pillH, pillText, isTop1, isFocused, isBlocked, rank);
            }
        }

        /// <summary>
        /// Projects post-dice-roll candidate landing tiles &amp; fork arrows from 3D world space onto
        /// FairyGUI screen coordinates, showing glowing tactical landing beacons with probabilities!
        /// </summary>
        private void RenderForkRouteWorld(ScanContext scan, AdvisorResult result, int focusedActionIndex)
        {
            var cam = BattleSceneController.inst != null ? BattleSceneController.inst.mainCamera : Camera.main;
            if (cam == null || scan.HostPane == null || scan.HostPane.isDisposed)
            {
                Clear();
                return;
            }

            EnsureLayer(scan.HostPane);
            if (_layer == null) return;

            var projectedTiles = new List<(ActionRecommendation rec, int rank, Vector2 pos)>(result.Ranked.Count);
            var kb = new StringBuilder("FORK_3D|");
            kb.Append(result.FrameSignature ?? "").Append('|').Append(focusedActionIndex);

            for (int r = 0; r < result.Ranked.Count; r++)
            {
                var rec = result.Ranked[r];
                if (rec == null || !scan.WorldTargets.TryGetValue(rec.ActionIndex, out Vector3 worldPos)) continue;
                bool isFocused = focusedActionIndex >= 0 && rec.ActionIndex == focusedActionIndex;
                if (r > 3 && !isFocused && rec.Score > -0.5) continue;

                if (TryProjectWorldToHost(cam, worldPos + Vector3.up * 1.4f, out Vector2 localPos))
                {
                    projectedTiles.Add((rec, r, localPos));
                    kb.Append('|').Append(rec.ActionIndex).Append(':')
                      .Append(Mathf.RoundToInt(localPos.x * 0.5f)).Append(',')
                      .Append(Mathf.RoundToInt(localPos.y * 0.5f));
                }
            }

            Vector2 arrowPos = Vector2.zero;
            bool hasTopArrow = false;
            int arrowActionIdx = focusedActionIndex >= 0 ? focusedActionIndex : (result.Top1 != null ? result.Top1.ActionIndex : -1);
            if (arrowActionIdx >= 0 && scan.ForkArrowTargets.TryGetValue(arrowActionIdx, out Vector3 arrowWorld))
            {
                if (TryProjectWorldToHost(cam, arrowWorld + Vector3.up * 1.8f, out arrowPos))
                {
                    hasTopArrow = true;
                    kb.Append("|AR:").Append(Mathf.RoundToInt(arrowPos.x * 0.5f)).Append(',').Append(Mathf.RoundToInt(arrowPos.y * 0.5f));
                }
            }

            string key = kb.ToString();
            if (string.Equals(key, _renderedKey, StringComparison.Ordinal)) return;

            ClearCardFrames();
            _layer.RemoveChildren(0, -1, true);
            _renderedKey = key;

            // Draw landing beacons back-to-front so Top-1 / Focused renders cleanly on top!
            for (int i = projectedTiles.Count - 1; i >= 0; i--)
            {
                var item = projectedTiles[i];
                var rec = item.rec;
                int rank = item.rank;
                bool isFocused = focusedActionIndex >= 0 && rec.ActionIndex == focusedActionIndex;
                bool isTop1 = rank == 0;
                bool isDanger = rec.Score <= -0.60;
                int pct = (int)Math.Round(rec.Probability * 100.0);

                Color accent = isFocused
                    ? AdvisorComicChrome.Cyan
                    : (isTop1 ? AdvisorComicChrome.LitGold : (isDanger ? AdvisorComicChrome.Crimson : AdvisorComicChrome.Sky));

                // Glowing ground beacon frame at the projected tile center
                float ringW = isTop1 || isFocused ? 54f : 40f;
                float ringH = isTop1 || isFocused ? 34f : 26f;
                AdvisorComicChrome.AddTacticalBoxFrame(
                    _layer,
                    item.pos.x - ringW * 0.5f, item.pos.y - ringH * 0.5f, ringW, ringH,
                    accent,
                    thickness: isTop1 || isFocused ? 3.2f : 2.2f,
                    cornerLen: isTop1 || isFocused ? 11f : 7f,
                    fillAlpha: isTop1 || isFocused ? 0.16f : 0.08f);

                string shortLbl = rec.Label ?? "落点";
                if (shortLbl.Length > 8) shortLbl = shortLbl.Substring(0, 8);
                string pillText = isTop1
                    ? $"★ {shortLbl} {pct}%"
                    : (isDanger ? $"避 {shortLbl} {pct}%" : $"{shortLbl} {pct}%");

                float pillW = Mathf.Clamp(pillText.Length * 11.2f + 18f, 82f, 168f);
                float pillH = isTop1 || isFocused ? 25f : 21f;
                float pillX = Mathf.Clamp(item.pos.x - pillW * 0.5f, 6f, Math.Max(6f, _host.width - pillW - 6f));
                float pillY = Mathf.Clamp(item.pos.y - ringH * 0.5f - pillH - 6f, 6f, Math.Max(6f, _host.height - pillH - 6f));

                DrawOverlayPill(_layer, pillX, pillY, pillW, pillH, pillText, isTop1, isFocused, isDanger && !isTop1, rank);
            }

            // Mark recommended fork direction arrow if separate from landing tile
            if (hasTopArrow && result.Top1 != null)
            {
                int topPct = (int)Math.Round(result.Top1.Probability * 100.0);
                string arTxt = $"★ 走此路 {topPct}%";
                float aw = 104f;
                float ah = 22f;
                float ax = Mathf.Clamp(arrowPos.x - aw * 0.5f, 6f, Math.Max(6f, _host.width - aw - 6f));
                float ay = Mathf.Clamp(arrowPos.y - ah - 10f, 6f, Math.Max(6f, _host.height - ah - 6f));
                AdvisorComicChrome.AddComicPill(_layer, ax, ay, aw, ah, AdvisorComicChrome.Mint, AdvisorComicChrome.Ink, dieCut: true);
                AdvisorComicChrome.CreateLabel(_layer, ax + 2f, ay, aw - 4f, ah, arTxt, 11, AdvisorComicChrome.TextDarkInk,
                    bold: true, align: AlignType.Center, valign: VertAlignType.Middle, stroke: 0f);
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

            EnsureLayer(scan.HandContainer);
            if (_layer == null) return;

            var kb = new StringBuilder("TURN|");
            kb.Append(plan.Signature).Append('|').Append(focusedKey ?? "");
            for (int i = 0; i < Math.Min(2, plan.PlayableCardAdvices.Count); i++)
            {
                var c = plan.PlayableCardAdvices[i];
                kb.Append('|').Append(c.CardGuid).Append(':').Append(Mathf.RoundToInt((float)(c.Probability * 100.0)));
            }
            if (scan.NativeTargets.TryGetValue("skill", out GObject sk) && sk != null && !sk.isDisposed)
            {
                GetTargetBoundsInHost(sk, out float x, out float y, out float w, out float h);
                kb.Append("|SK:").Append(Mathf.RoundToInt(x)).Append(',').Append(Mathf.RoundToInt(y));
            }
            if (scan.NativeTargets.TryGetValue("move", out GObject mv) && mv != null && !mv.isDisposed)
            {
                GetTargetBoundsInHost(mv, out float x, out float y, out float w, out float h);
                kb.Append("|MV:").Append(Mathf.RoundToInt(x)).Append(',').Append(Mathf.RoundToInt(y));
            }
            string key = kb.ToString();

            if (_host == scan.HandContainer && string.Equals(key, _renderedKey, StringComparison.Ordinal) && AreAttachedFramesAlive())
            {
                return;
            }

            ClearCardFrames();
            _layer.RemoveChildren(0, -1, true);
            _renderedKey = key;

            // 1) Attach rotated tactical box-frames + probability directly onto Top-K genuinely usable hand cards!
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
                    AttachDirectBoxFrame(ResolveCardFace(cardBtn.com_Card, cardBtn), accent, label, isPrimary, showFrame: true);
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
                bool showBtn = isFocused || isTop || (isSkill && step.Probability >= 0.32);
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
                float pillW = Mathf.Clamp(pillText.Length * 10.8f + 16f, 78f, 152f);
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

        private static bool IsDirectChildMountedTarget(GObject target)
        {
            return target is UIHandCard_Button_Card
                || target is UILandShop_Button_Card
                || target is UIRelic_Button_Item
                || target is UIButton_MonsterItem;
        }

        private static GComponent ResolveCardFace(GButton comCard, GComponent fallback)
        {
            return (comCard != null && !comCard.isDisposed && comCard.width > 40f && comCard.height > 50f)
                ? (GComponent)comCard
                : fallback;
        }

        /// <summary>
        /// Mounts a strictly touchable=false tactical box-frame + top probability banner directly
        /// inside the target GComponent (hand card com_Card, shop card com_Card, relic item, monster item)
        /// so it inherits exact rotation, scaling, scroll position, and tween animation with ZERO drift.
        /// </summary>
        private void AttachDirectBoxFrame(
            GComponent hostFace,
            Color accentColor,
            string pillText,
            bool isPrimary,
            bool showFrame,
            bool isBlocked = false,
            float topInsetPx = 10f)
        {
            if (hostFace == null || hostFace.isDisposed) return;

            var stale = hostFace.GetChild(ChildFrameName);
            if (stale != null && !stale.isDisposed)
            {
                stale.RemoveFromParent();
                stale.Dispose();
            }

            float w = hostFace.width;
            float h = hostFace.height;
            if (w < 40f || h < 50f) return;

            // Proportionally scale stroke & badge font based on unscaled local width (handles 0.44x hand cards & 1.0x popups cleanly)
            float k = Mathf.Clamp(w / 175f, 0.92f, 2.6f);

            var overlay = new GComponent
            {
                name = ChildFrameName,
                touchable = false,
                opaque = false,
            };
            overlay.SetXY(0f, 0f);
            overlay.SetSize(w, h);

            if (showFrame)
            {
                float inset = 2f * k;
                AdvisorComicChrome.AddTacticalBoxFrame(
                    overlay,
                    inset, inset, w - inset * 2f, h - inset * 2f,
                    accentColor,
                    thickness: (isPrimary ? 4.2f : 3.0f) * k,
                    cornerLen: (isPrimary ? 20f : 14f) * k,
                    fillAlpha: isPrimary ? 0.10f : 0.05f);
            }

            int fontSize = Mathf.RoundToInt((isPrimary ? 13f : 11.5f) * k);
            float pillH = (isPrimary ? 27f : 23f) * k;
            float pillW = Mathf.Clamp((pillText.Length * 11.0f + 22f) * k, 82f * k, w - 10f * k);
            float pillX = (w - pillW) * 0.5f;
            float pillY = topInsetPx * k;

            Color pillFill;
            Color txtCol;
            float stroke;
            if (isBlocked)
            {
                pillFill = AdvisorComicChrome.Header;
                txtCol = AdvisorComicChrome.TextMuted;
                stroke = 1.0f * k;
            }
            else if (isPrimary)
            {
                pillFill = accentColor;
                txtCol = (accentColor == AdvisorComicChrome.LitGold || accentColor == AdvisorComicChrome.Cyan)
                    ? AdvisorComicChrome.TextDarkInk
                    : AdvisorComicChrome.TextPrimary;
                stroke = txtCol == AdvisorComicChrome.TextDarkInk ? 0f : 1.1f * k;
            }
            else if (accentColor == AdvisorComicChrome.Sky)
            {
                pillFill = AdvisorComicChrome.SkyDeep;
                txtCol = AdvisorComicChrome.SkySoft;
                stroke = 1.1f * k;
            }
            else
            {
                pillFill = AdvisorComicChrome.Face;
                txtCol = AdvisorComicChrome.TextSoft;
                stroke = 1.0f * k;
            }

            AdvisorComicChrome.AddComicPill(overlay, pillX, pillY, pillW, pillH, pillFill, AdvisorComicChrome.Ink, dieCut: isPrimary && !isBlocked);
            AdvisorComicChrome.CreateLabel(
                overlay, pillX + 3f * k, pillY, pillW - 6f * k, pillH,
                pillText, fontSize, txtCol,
                bold: true, align: AlignType.Center, valign: VertAlignType.Middle,
                stroke: stroke);

            hostFace.AddChild(overlay);
            _attachedCardFrames.Add(overlay);
        }

        private static void DrawOverlayPill(
            GComponent layer,
            float pillX,
            float pillY,
            float pillW,
            float pillH,
            string pillText,
            bool isTop1,
            bool isFocused,
            bool isBlockedOrDanger,
            int rank)
        {
            Color fill;
            Color textCol;
            float stroke;
            if (isBlockedOrDanger)
            {
                fill = AdvisorComicChrome.CrimsonDeep;
                textCol = AdvisorComicChrome.CrimsonSoft;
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

            AdvisorComicChrome.AddComicPill(layer, pillX, pillY, pillW, pillH, fill, AdvisorComicChrome.Ink, dieCut: isTop1 || isFocused);
            AdvisorComicChrome.CreateLabel(
                layer, pillX + 2f, pillY, pillW - 4f, pillH,
                pillText, isTop1 || isFocused ? 12 : 11, textCol,
                bold: true, align: AlignType.Center, valign: VertAlignType.Middle, stroke: stroke);
        }

        private bool TryProjectWorldToHost(Camera cam, Vector3 worldPos, out Vector2 hostLocal)
        {
            hostLocal = Vector2.zero;
            if (cam == null || _host == null || _host.isDisposed) return false;
            Vector3 sp = cam.WorldToScreenPoint(worldPos);
            if (sp.z <= 0.1f) return false;
            // Convert Unity bottom-left screen space to FairyGUI top-left stage space
            Vector2 fguiStage = new Vector2(sp.x, Screen.height - sp.y);
            hostLocal = _host.GlobalToLocal(fguiStage);
            return hostLocal.x >= -40f && hostLocal.x <= _host.width + 40f
                && hostLocal.y >= -40f && hostLocal.y <= _host.height + 40f;
        }

        private bool AreAttachedFramesAlive()
        {
            for (int i = 0; i < _attachedCardFrames.Count; i++)
            {
                var f = _attachedCardFrames[i];
                if (f == null || f.isDisposed || f.parent == null || !f.parent.visible) return false;
            }
            return true;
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
