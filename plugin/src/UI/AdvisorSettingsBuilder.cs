using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Scanners;

namespace XingShu.Advisor.UI
{
    /// <summary>
    /// Self-contained UnityEngine.UI settings view rendered inside XingShu Core Engine's
    /// plugin settings container (zero dependency on internal XingShu.Runtime UI helpers).
    /// </summary>
    public sealed class AdvisorSettingsBuilder
    {
        private readonly AdvisorConfig _config;
        private readonly Func<AdvisorRuntimeLoop> _loopGetter;
        private readonly List<Action> _syncCallbacks = new List<Action>();
        private Text _statusLabel;

        public AdvisorSettingsBuilder(AdvisorConfig config, Func<AdvisorRuntimeLoop> loopGetter)
        {
            _config = config;
            _loopGetter = loopGetter;
        }

        public void Build(GameObject root)
        {
            if (root == null) return;
            _syncCallbacks.Clear();

            var vlg = root.GetComponent<VerticalLayoutGroup>() ?? root.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 10f;
            vlg.padding = new RectOffset(12, 12, 10, 12);
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            Font font = ResolveUiFont();

            // Header summary card
            var headerCard = CreateCard(root.transform, new Color(0.11f, 0.14f, 0.20f, 0.90f));
            AddText(headerCard.transform, font, "星枢战术顾问 (XingShu Advisor v0.1.0)", 16, FontStyle.Bold, new Color(0.98f, 0.84f, 0.42f, 1f));
            AddText(headerCard.transform, font,
                $"严格只读策略推荐（零自动点击 / 零改包）。内置全服 {ChipPriorCatalog.PriorMatchSampleCount} 场实测角色×筹码先验，可选挂载本地 Phase 2 ONNX 神经网络侧车。",
                12, FontStyle.Normal, new Color(0.82f, 0.88f, 0.94f, 0.95f));
            _statusLabel = AddText(headerCard.transform, font, "运行状态：初始化中...", 12, FontStyle.Bold, new Color(0.45f, 0.88f, 0.72f, 1f));

            // Core feature toggles card
            var featCard = CreateCard(root.transform, new Color(0.09f, 0.12f, 0.17f, 0.88f));
            AddText(featCard.transform, font, "核心场景推荐（Phase 1 本地规则引擎）", 14, FontStyle.Bold, Color.white);
            AddToggleRow(featCard.transform, font, "启用星枢战术顾问", () => _config.Enabled, v => { _config.Enabled = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "原生界面 Top-K 徽章与高亮框", () => _config.ShowNativeBadges, v => { _config.ShowNativeBadges = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "右上角可拖拽战术理由浮窗", () => _config.ShowHud, v => { _config.ShowHud = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "筹码三选一推荐 & 刷新建议", () => _config.EnableChipAdvisor, v => { _config.EnableChipAdvisor = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "商店购牌性价比推荐", () => _config.EnableShopAdvisor, v => { _config.EnableShopAdvisor = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "战斗防/闪、挑战与战斗牌数学最优解", () => _config.EnableCombatAdvisor, v => { _config.EnableCombatAdvisor = v; _config.Save(); });
            AddToggleRow(featCard.transform, font, "遥控骰子 / 岔路落点期望评分", () => _config.EnableMoveAdvisor, v => { _config.EnableMoveAdvisor = v; _config.Save(); });

            // Phase 2 ONNX & recorder card
            var mlCard = CreateCard(root.transform, new Color(0.09f, 0.12f, 0.17f, 0.88f));
            AddText(mlCard.transform, font, "Phase 2 本地 ONNX 侧车与脱敏样本采集", 14, FontStyle.Bold, new Color(0.54f, 0.86f, 1f, 1f));
            AddToggleRow(mlCard.transform, font, "连接本地 Phase 2 ONNX 推理侧车 (127.0.0.1:47820)",
                () => _config.EnableOnnxSidecar,
                v => { _config.EnableOnnxSidecar = v; _config.Save(); });
            AddToggleRow(mlCard.transform, font, "记录脱敏决策帧到本地 decision_frames.jsonl（零 UID/昵称，供离线训练）",
                () => _config.RecordDecisionFrames,
                v => { _config.RecordDecisionFrames = v; _config.Save(); });

            Sync();
        }

        public void Sync()
        {
            for (int i = 0; i < _syncCallbacks.Count; i++)
            {
                try { _syncCallbacks[i](); } catch { }
            }
            if (_statusLabel != null)
            {
                var loop = _loopGetter != null ? _loopGetter() : null;
                string st = loop != null ? loop.LiveStatusSummary : "待机";
                _statusLabel.text = "运行状态：" + st;
            }
        }

        private GameObject CreateCard(Transform parent, Color bgColor)
        {
            var go = new GameObject("AdvisorCard", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = bgColor;
            var vlg = go.GetComponent<VerticalLayoutGroup>();
            vlg.spacing = 6f;
            vlg.padding = new RectOffset(14, 14, 10, 10);
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            return go;
        }

        private Text AddText(Transform parent, Font font, string text, int size, FontStyle style, Color color)
        {
            var go = new GameObject("Label", typeof(RectTransform), typeof(Text), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            var t = go.GetComponent<Text>();
            t.font = font;
            t.fontSize = size;
            t.fontStyle = style;
            t.color = color;
            t.text = text;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            return t;
        }

        private void AddToggleRow(Transform parent, Font font, string label, Func<bool> getter, Action<bool> setter)
        {
            var row = new GameObject("ToggleRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(parent, false);
            var hlg = row.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            var le = row.GetComponent<LayoutElement>();
            le.minHeight = 28f;

            var btnGo = new GameObject("SwitchBtn", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            btnGo.transform.SetParent(row.transform, false);
            var btnLe = btnGo.GetComponent<LayoutElement>();
            btnLe.minWidth = 56f;
            btnLe.preferredWidth = 56f;
            btnLe.minHeight = 24f;

            var btnImg = btnGo.GetComponent<Image>();
            var btnTextGo = new GameObject("Text", typeof(RectTransform), typeof(Text));
            btnTextGo.transform.SetParent(btnGo.transform, false);
            var rt = btnTextGo.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            var btnTxt = btnTextGo.GetComponent<Text>();
            btnTxt.font = font;
            btnTxt.fontSize = 12;
            btnTxt.fontStyle = FontStyle.Bold;
            btnTxt.alignment = TextAnchor.MiddleCenter;

            var lbl = AddText(row.transform, font, label, 13, FontStyle.Normal, new Color(0.92f, 0.95f, 0.98f, 1f));
            var lblLe = lbl.GetComponent<LayoutElement>();
            lblLe.flexibleWidth = 1f;

            Action refresh = () =>
            {
                bool on = getter();
                btnImg.color = on ? new Color(0.16f, 0.68f, 0.52f, 0.95f) : new Color(0.28f, 0.32f, 0.38f, 0.92f);
                btnTxt.text = on ? "开启" : "关闭";
                btnTxt.color = on ? Color.white : new Color(0.75f, 0.79f, 0.85f, 1f);
            };

            btnGo.GetComponent<Button>().onClick.AddListener(() =>
            {
                setter(!getter());
                refresh();
            });

            _syncCallbacks.Add(refresh);
            refresh();
        }

        private static Font ResolveUiFont()
        {
            try
            {
                var builtin = Resources.GetBuiltinResource<Font>("Arial.ttf");
                if (builtin != null) return builtin;
            }
            catch { }
            try
            {
                return Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "Arial" }, 14);
            }
            catch
            {
                return null;
            }
        }
    }
}
