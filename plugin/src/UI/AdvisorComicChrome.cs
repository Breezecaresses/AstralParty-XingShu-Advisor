using System;
using FairyGUI;
using UnityEngine;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// XingShu r8.93 PR #13 Opaque Comic-Sticker Chrome helper for FairyGUI in-game overlays.
    /// Uses saturated opaque surfaces immune to Unity Linear-space greying, white die-cut rims,
    /// crisp dark ink borders, semantic left accent stripes, and native game font with dark stroke.
    /// </summary>
    public static class AdvisorComicChrome
    {
        // Opaque comic surfaces matching XingShu ComicChrome / PanelInk
        public static readonly Color Plate = Hex(0x332E46);
        public static readonly Color Face = Hex(0x2C273C);
        public static readonly Color Card = Hex(0x3B3552);
        public static readonly Color CardHover = Hex(0x474062);
        public static readonly Color Header = Hex(0x231F32);
        public static readonly Color ButtonIdle = Hex(0x4A4460);
        public static readonly Color Ink = Hex(0x17141F);
        public static readonly Color Contour = Hex(0x2B1F24);
        public static readonly Color Edge = Hex(0xFFFFFF);
        public static readonly Color BlackStroke = Hex(0x0B0A10);
        public static readonly Color TextPrimary = Hex(0xFFFFFF);
        public static readonly Color TextSoft = Hex(0xCBC5DB);
        public static readonly Color TextMuted = Hex(0x9C95B4);
        public static readonly Color TextDarkInk = Hex(0x17141F);

        // Semantic accents
        public static readonly Color LitGold = Hex(0xFFC83D);
        public static readonly Color GoldDeep = Hex(0x5E4716);
        public static readonly Color Mint = Hex(0x1FB886);
        public static readonly Color MintDeep = Hex(0x1E4B43);
        public static readonly Color MintSoft = Hex(0x92F7CE);
        public static readonly Color Sky = Hex(0x2AA0EC);
        public static readonly Color SkyDeep = Hex(0x234264);
        public static readonly Color SkySoft = Hex(0x9BD9FF);
        public static readonly Color Cyan = Hex(0x24B8CE);
        public static readonly Color CyanDeep = Hex(0x1F4C5D);
        public static readonly Color Crimson = Hex(0xF0323C);
        public static readonly Color CrimsonDeep = Hex(0x661E2C);
        public static readonly Color CrimsonSoft = Hex(0xFFD4D8);
        public static readonly Color Amber = Hex(0xF27A1A);
        public static readonly Color AmberDeep = Hex(0x5E3619);
        public static readonly Color AmberSoft = Hex(0xFFE5A6);
        public static readonly Color Pink = Hex(0xE62980);
        public static readonly Color Violet = Hex(0x7A4FD8);

        public static Color Hex(int rgb, float alpha = 1f)
        {
            return new Color(
                ((rgb >> 16) & 0xFF) / 255f,
                ((rgb >> 8) & 0xFF) / 255f,
                (rgb & 0xFF) / 255f,
                alpha);
        }

        public static GGraph AddRoundRect(GComponent parent, float x, float y, float w, float h, Color fill, float radius)
        {
            var g = new GGraph { touchable = false };
            g.SetXY(x, y);
            g.SetSize(Math.Max(1f, w), Math.Max(1f, h));
            float r = Math.Min(radius, Math.Min(w, h) * 0.5f);
            g.DrawRoundRect(Math.Max(1f, w), Math.Max(1f, h), fill, new[] { r, r, r, r });
            parent.AddChild(g);
            return g;
        }

        /// <summary>
        /// Draws an authentic XingShu die-cut comic plate: outer contour + white sticker rim +
        /// deep purple-charcoal plate + optional darker header strip + semantic left stripe.
        /// </summary>
        public static void AddComicPlate(
            GComponent parent,
            float x,
            float y,
            float w,
            float h,
            float headerH,
            Color accentColor,
            bool dieCut = true,
            float corner = 11f)
        {
            if (w <= 4f || h <= 4f) return;
            if (dieCut)
            {
                AddRoundRect(parent, x, y, w, h, Contour, corner);
                AddRoundRect(parent, x + 1.4f, y + 1.4f, w - 2.8f, h - 2.8f, Edge, Math.Max(2f, corner - 1.4f));
                AddRoundRect(parent, x + 3.2f, y + 3.2f, w - 6.4f, h - 6.4f, Ink, Math.Max(2f, corner - 3f));
                AddRoundRect(parent, x + 4.4f, y + 4.4f, w - 8.8f, h - 8.8f, Plate, Math.Max(2f, corner - 4f));
            }
            else
            {
                AddRoundRect(parent, x, y, w, h, Ink, corner);
                AddRoundRect(parent, x + 2.2f, y + 2.2f, w - 4.4f, h - 4.4f, Plate, Math.Max(2f, corner - 2f));
            }

            float inset = dieCut ? 4.4f : 2.2f;
            float innerW = w - inset * 2f;
            float innerH = h - inset * 2f;
            if (headerH > 4f && innerW > 8f)
            {
                float hh = Math.Min(headerH, innerH);
                AddRoundRect(parent, x + inset, y + inset, innerW, hh, Header, Math.Max(2f, corner - inset));
                if (hh < innerH - 2f)
                {
                    // Square off bottom of header & draw crisp ink divider
                    AddRoundRect(parent, x + inset, y + inset + hh - 6f, innerW, 6f, Header, 0f);
                    AddRoundRect(parent, x + inset, y + inset + hh, innerW, 1.5f, Ink, 0f);
                }
            }

            if (accentColor.a > 0.05f && innerH > 16f)
            {
                float pad = Math.Min(7f, innerH * 0.14f);
                AddRoundRect(parent, x + inset + 3f, y + inset + pad, 3.6f, Math.Max(8f, innerH - pad * 2f), accentColor, 1.8f);
            }
        }

        public static void AddComicCard(
            GComponent parent,
            float x,
            float y,
            float w,
            float h,
            Color faceColor,
            Color borderColor,
            Color leftAccent,
            float corner = 7f)
        {
            AddRoundRect(parent, x, y, w, h, borderColor, corner);
            AddRoundRect(parent, x + 1.6f, y + 1.6f, w - 3.2f, h - 3.2f, faceColor, Math.Max(1.5f, corner - 1.5f));
            if (leftAccent.a > 0.05f && h > 14f)
            {
                AddRoundRect(parent, x + 3.6f, y + 5f, 3.2f, h - 10f, leftAccent, 1.6f);
            }
        }

        public static void AddComicPill(
            GComponent parent,
            float x,
            float y,
            float w,
            float h,
            Color fillColor,
            Color borderColor,
            bool dieCut = false)
        {
            float r = h * 0.5f;
            if (dieCut)
            {
                AddRoundRect(parent, x, y, w, h, Ink, r);
                AddRoundRect(parent, x + 1.2f, y + 1.2f, w - 2.4f, h - 2.4f, Edge, Math.Max(1f, r - 1.2f));
                AddRoundRect(parent, x + 2.4f, y + 2.4f, w - 4.8f, h - 4.8f, fillColor, Math.Max(1f, r - 2.4f));
            }
            else
            {
                AddRoundRect(parent, x, y, w, h, borderColor, r);
                AddRoundRect(parent, x + 1.4f, y + 1.4f, w - 2.8f, h - 2.8f, fillColor, Math.Max(1f, r - 1.4f));
            }
        }

        public static GTextField CreateLabel(
            GComponent parent,
            float x,
            float y,
            float w,
            float h,
            string text,
            int fontSize,
            Color color,
            bool bold = false,
            AlignType align = AlignType.Left,
            VertAlignType valign = VertAlignType.Middle,
            float stroke = 1.2f,
            bool ubb = false,
            bool autoHeight = false)
        {
            var lbl = new GTextField
            {
                touchable = false,
                UBBEnabled = ubb,
                autoSize = autoHeight ? AutoSizeType.Height : AutoSizeType.None,
                align = align,
                verticalAlign = valign,
            };
            lbl.SetXY(x, y);
            lbl.SetSize(Math.Max(4f, w), Math.Max(4f, h));

            var tf = lbl.textFormat;
            if (!string.IsNullOrEmpty(UIConfig.defaultFont))
            {
                tf.font = UIConfig.defaultFont;
            }
            tf.size = fontSize;
            tf.bold = bold;
            tf.color = color;
            tf.lineSpacing = 3;
            lbl.textFormat = tf;

            if (stroke > 0.05f)
            {
                lbl.stroke = stroke;
                lbl.strokeColor = BlackStroke;
            }
            lbl.text = text ?? "";
            parent.AddChild(lbl);
            return lbl;
        }

        public static GComponent CreateComicButton(
            GComponent parent,
            float x,
            float y,
            float w,
            float h,
            string caption,
            int fontSize,
            Color faceColor,
            Color textColor,
            Color borderColor,
            Action onClick,
            float corner = 6f,
            bool bold = true,
            float stroke = 1.1f)
        {
            var btn = new GComponent
            {
                touchable = true,
                opaque = true,
            };
            btn.SetXY(x, y);
            btn.SetSize(w, h);

            AddRoundRect(btn, 0f, 0f, w, h, borderColor, corner);
            AddRoundRect(btn, 1.5f, 1.5f, w - 3f, h - 3f, faceColor, Math.Max(1.5f, corner - 1.5f));
            CreateLabel(btn, 2f, 0f, w - 4f, h, caption, fontSize, textColor, bold, AlignType.Center, VertAlignType.Middle, stroke);

            btn.onTouchBegin.Add((EventCallback1)(ctx =>
            {
                ctx?.StopPropagation();
            }));
            btn.onClick.Add((EventCallback1)(ctx =>
            {
                ctx?.StopPropagation();
                onClick?.Invoke();
            }));
            parent.AddChild(btn);
            return btn;
        }
    }
}
