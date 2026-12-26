using System;
using Core;
using FairyGUI;
using Tools;
using UI;
using UnityEngine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Scanners
{
    /// <summary>
    /// Safe, strictly user-initiated Copilot Operation Bridge ("副驾驶操作接入").
    /// NEVER runs automatically or in a background loop — only fires in direct response to an explicit
    /// player click inside <see cref="UI.AdvisorCopilotPanel"/>.
    ///
    /// Three modes (<see cref="AdvisorConfig.CopilotClickMode"/>):
    ///   - 0 (HighlightOnly): pure focus highlight on the native UI control.
    ///   - 1 (StageSelect, default): pre-selects the recommended item in the native UI (monster target /
    ///       shop card / relic chip / remote dice point) or highlights the 3D fork direction arrow, while
    ///       always leaving final Confirm / Buy / Move click to the player.
    ///   - 2 (PveQuickExecute): in addition to StageSelect, allows explicit click on a micro "执行/走" button
    ///       in PVE rooms ONLY to trigger native arrow / station / fight / turn controls; automatically
    ///       downgrades to Mode 1 in any non-PVE room.
    /// </summary>
    public static class CopilotActionBridge
    {
        public static string HandlePopupActionClick(
            ScanContext scan,
            int actionIndex,
            int clickMode,
            bool allowPveExecute)
        {
            if (scan == null || scan.Frame == null || clickMode <= 0) return "";

            bool canPveExec = allowPveExecute && clickMode >= 2 && scan.IsPveMode;
            DecisionKind kind = scan.Frame.Kind;

            try
            {
                switch (kind)
                {
                    case DecisionKind.TargetSelect:
                        return HandleTargetSelectClick(scan, actionIndex);

                    case DecisionKind.ShopBuy:
                        return HandleShopClick(scan, actionIndex);

                    case DecisionKind.ChipSelect:
                        return HandleRelicClick(scan, actionIndex);

                    case DecisionKind.MoveDice:
                        return HandleMoveDiceClick(scan, actionIndex);

                    case DecisionKind.ForkRoute:
                        return HandleForkRouteClick(scan, actionIndex, canPveExec);

                    case DecisionKind.FillingStation:
                        return HandleFillingStationClick(scan, actionIndex, canPveExec);

                    case DecisionKind.FightChallenge:
                    case DecisionKind.FightDefendDodge:
                        return HandleFightButtonClick(scan, actionIndex, canPveExec);
                }
            }
            catch
            {
                // Fault isolation: never break native UI state
            }
            return "";
        }

        public static string HandleBoardTurnClick(
            BoardTurnScanContext scan,
            string targetKey,
            int clickMode,
            bool allowPveExecute)
        {
            if (scan == null || string.IsNullOrEmpty(targetKey) || clickMode <= 0) return "";
            if (!allowPveExecute || clickMode < 2 || !scan.IsPveMode) return "";

            try
            {
                if ((string.Equals(targetKey, "skill", StringComparison.Ordinal)
                     || string.Equals(targetKey, "move", StringComparison.Ordinal))
                    && scan.NativeTargets.TryGetValue(targetKey, out GObject obj)
                    && obj != null && !obj.isDisposed && obj.visible && obj.touchable && !obj.grayed)
                {
                    obj.onClick.Call();
                    return targetKey == "skill" ? "已触发技能(PVE点执)" : "已触发掷骰移动(PVE点执)";
                }
            }
            catch { }
            return "";
        }

        private static string HandleTargetSelectClick(ScanContext scan, int actionIndex)
        {
            if (!scan.ActionTargets.TryGetValue(actionIndex, out GObject target) || target == null || target.isDisposed || !target.touchable)
            {
                return "";
            }
            if (target is UIButton_MonsterItem monsterBtn)
            {
                // Only call onClick to pre-select when not already selected; human clicks [确认]!
                if (monsterBtn.status == null || monsterBtn.status.selectedIndex != 1)
                {
                    monsterBtn.onClick.Call();
                }
                return "已预选该目标，请点[确认]";
            }
            if (target is UIBattleInfo_Button_PlayerInfo playerBtn)
            {
                playerBtn.onClick.Call();
                return "已选定该队友目标";
            }
            return "";
        }

        private static string HandleShopClick(ScanContext scan, int actionIndex)
        {
            if (!scan.ActionTargets.TryGetValue(actionIndex, out GObject target) || target == null || target.isDisposed)
            {
                return "";
            }
            if (target is UILandShop_Button_Card shopBtn)
            {
                if (shopBtn.isSold != null && shopBtn.isSold.selectedIndex == 1) return "该卡牌已售罄";
                // LandShopWindow registers ChooseCard on onTouchBegin; toggles selection & updates [购买! -X]
                shopBtn.onTouchBegin.Call();
                return "已切换勾选此卡，请点[购买!]确认";
            }
            return "";
        }

        private static string HandleRelicClick(ScanContext scan, int actionIndex)
        {
            if (!scan.ActionTargets.TryGetValue(actionIndex, out GObject target) || target == null || target.isDisposed)
            {
                return "";
            }
            if (target is UIRelic_Button_Item relicBtn)
            {
                relicBtn.onClick.Call();
                return "已预选该筹码，请点[确定]";
            }
            return "";
        }

        private static string HandleMoveDiceClick(ScanContext scan, int actionIndex)
        {
            if (scan.DiceList == null || scan.DiceList.isDisposed) return "";
            if (actionIndex < 0 || actionIndex >= scan.DiceList.numChildren) return "";
            GObject item = scan.DiceList.GetChildAt(actionIndex);
            if (item == null || item.isDisposed) return "";
            scan.DiceList.selectedIndex = actionIndex;
            scan.DiceList.onClickItem.Call(item);
            return $"已预选 {actionIndex + 1} 点，请点[确定]";
        }

        private static string HandleForkRouteClick(ScanContext scan, int actionIndex, bool canPveExec)
        {
            if (!scan.ForkFirstStepByAction.TryGetValue(actionIndex, out int firstStepId) || firstStepId < 0)
            {
                return "";
            }
            var arrowMgr = SimpleSingletonProvider<MoveArrowManager>.inst;
            if (arrowMgr == null || !arrowMgr.IsSelectDir() || arrowMgr.ArrowPool == null) return "";

            if (canPveExec)
            {
                for (int i = 0; i < arrowMgr.ArrowPool.Count; i++)
                {
                    var arrow = arrowMgr.ArrowPool[i];
                    if (arrow != null && arrow.EndLandId == firstStepId && arrow.gameObject != null && arrow.gameObject.activeInHierarchy)
                    {
                        var uiPanel = arrow.GetComponentInChildren<UIPanel>();
                        if (uiPanel?.ui is GButton btn)
                        {
                            btn.onClick.Call();
                            return "已沿推荐方向前进(PVE点执)";
                        }
                    }
                }
            }

            // Safe Mode 1: glow-highlight the matching native 3D branch arrow!
            arrowMgr.CloseArrowEffect();
            if (scan.StandLandId >= 0)
            {
                arrowMgr.ShowArrowEffect(scan.StandLandId, firstStepId);
                return "已点亮对应岔路3D箭头，点击箭头前行";
            }
            return "";
        }

        private static string HandleFillingStationClick(ScanContext scan, int actionIndex, bool canPveExec)
        {
            if (!canPveExec) return "请直接点击下方[停留]/[继续]";
            if (!scan.ActionTargets.TryGetValue(actionIndex, out GObject target) || target == null || target.isDisposed || !target.touchable)
            {
                return "";
            }
            target.onClick.Call();
            return "已执行保障点选择(PVE点执)";
        }

        private static string HandleFightButtonClick(ScanContext scan, int actionIndex, bool canPveExec)
        {
            if (!canPveExec) return "已高亮推荐按钮，请手动点击";
            if (!scan.ActionTargets.TryGetValue(actionIndex, out GObject target) || target == null || target.isDisposed || !target.touchable)
            {
                return "";
            }
            target.onClick.Call();
            return "已执行战斗选择(PVE点执)";
        }
    }
}
