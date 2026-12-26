using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Net;
using Core.Tutorial.Tools;
using Cysharp.Threading.Tasks;
using FairyGUI;
using GameLogic;
using Google.Protobuf;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    // ==================================================================
    // B3 — official relic shop (5249 price confirm -> 5211 shelf -> pick -> pay)
    //
    // Official 82016 D3 evidence (R7 §11.4):
    //   * LandRelicWindow.ShowPurchase shows the 5249 price window from a
    //     BuyRelicC2S{RelicGold, DivinationGold=5, Discount=0}; Sure -> Select=2,
    //     Cancel -> Select=0.
    //   * price is NOT quality based: it is the seat's n-th purchase: 10 / 15 / 20 ...
    //   * after the price confirmation the shelf is a 5211 3-choice
    //     (Lv == SupLv == current star, first slot fixed = current star quality).
    //
    // Local shape: PveRelicReward.OfferLand used to be a FREE local 3-choice. B3 replaces
    // it with: 5249 price window (official LandRelicWindow, real gold gate) -> 5211 shelf
    // (official RelicWindow) -> grant -> deduct gold + bump the per-seat purchase count.
    // A legal Cancel (or a shelf that is never completed) deducts nothing and never bumps
    // the count ("purchase not completed -> no gold, no count", per the task invariant).
    //
    // Packets: BuyRelicC2S is replaced by a local RPC (same trick as SelectRelicC2S); no
    // packet ever leaves the device.
    // ==================================================================

    public static class PveRelicShop
    {
        public static bool Active;

        private static BuyRelicC2SRPC _origBuy;

        private class Pending
        {
            public long Sn;
            public long PlayerId;
            public int Price;
            public int Select = -1;   // -1 waiting, 0 = Cancel, 2 = Sure(confirm)
            public bool Done;
        }

        private static Pending _pending;

        // Price = the seat's n-th purchase: 0->10, 1->15, 2->20, 3->25 ... (R7: 10/15 递增).
        public static int PriceFor(int boughtSoFar)
        {
            return 10 + 5 * Mathf.Max(0, boughtSoFar);
        }

        public static int BoughtCount(long playerId)
        {
            return PveRelicLedger.Seat(playerId).ShopBuyCount;
        }

        public static void Install()
        {
            if (Active) return;
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                _origBuy = rpc.BuyRelicC2S;
                rpc.BuyRelicC2S = new PveLocalBuyRelicRPC();
                Active = true;
                PveLog.W("[b3-shop] local BuyRelicC2S RPC installed (official LandRelicWindow 5249 price"
                    + " confirm; no packet leaves the device)");
            }
            catch (Exception e)
            {
                Active = false;
                PveLog.W("[b3-shop] install EX " + e.GetType().Name + " " + e.Message);
            }
        }

        public static void Uninstall()
        {
            Active = false;
            Reset();
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && _origBuy != null) rpc.BuyRelicC2S = _origBuy;
            }
            catch (Exception e) { PveLog.W("[b3-shop] uninstall EX " + e.GetType().Name + " " + e.Message); }
            _origBuy = null;
        }

        public static void Reset()
        {
            Pending p = _pending;
            if (p != null) p.Done = true;
            _pending = null;
            try
            {
                if (SimpleSingletonProvider<UIManager>.hasInstance)
                {
                    LandRelicWindow w = SimpleSingletonProvider<UIManager>.inst.landRelic;
                    if (w != null && w.isShowing) w.Hide();
                }
            }
            catch { }
        }

        // Called by the local BuyRelicC2S RPC when LandRelicWindow Sure/Cancel is clicked.
        internal static void HandleResult(long sn, int select, int relicGold)
        {
            Pending p = _pending;
            if (p == null || p.Sn != sn)
            {
                PveLog.W("[b3-shop] local BuyRelicC2S sn=" + sn + " (select=" + select
                    + ") does not match a pending price window -> ignored");
                return;
            }
            if (select == 2 && relicGold > 0) p.Price = relicGold;
            p.Select = select;
            p.Done = true;
            PveLog.W("[b3-shop] price window answered sn=" + sn + " select=" + select
                + " (" + (select == 2 ? "Sure/confirm" : select == 0 ? "Cancel" : "other") + ")");
        }

        // Full official-shop replacement for one relic-land visit of one seat.
        public static async UniTask<bool> Purchase(long playerId, string source)
        {
            long prevFocus = PveCoop.ActivePlayerId;
            try
            {
                if (!Active)
                {
                    PveLog.W("[b3-shop] " + source + " purchase ignored: local BuyRelicC2S RPC not installed");
                    return false;
                }
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.Property == null)
                {
                    PveLog.W("[b3-shop] " + source + " purchase -> " + playerId + ": no BattlePlayerData");
                    return false;
                }
                int bought = BoughtCount(playerId);
                int price = PriceFor(bought);
                PveCoop.SetActivePlayer(playerId, "relic shop price confirm");

                Pending p = new Pending { Sn = UIDGenerator.NextUID(), PlayerId = playerId, Price = price };
                _pending = p;

                BuyRelicC2S buy = new BuyRelicC2S { RelicGold = price, DivinationGold = 5, Discount = 0 };
                party.model.Action action = new party.model.Action
                {
                    Sn = p.Sn,
                    PlayerId = playerId,
                    Data = ByteString.CopyFrom(buy.ToByteArray())
                };
                PveLog.W("[b3-shop] " + source + " " + playerId + " 5249 price confirm price=" + price
                    + " (per-seat purchase #" + (bought + 1) + "; 10/15/20 by count) DivinationGold=5 Discount=0"
                    + " ownGold=" + pd.Property.gold.Value);
                await SimpleSingletonProvider<UIManager>.inst.landRelic.ShowPurchase(pd, action);

                // Guard: if the official price window never showed (e.g. missing package), do
                // not block the turn loop — abort with no charge / no count.
                bool anyShowing = false;
                for (int i = 0; i < 30 && !p.Done; i++)
                {
                    try { anyShowing = SimpleSingletonProvider<UIManager>.inst.landRelic.isShowing; } catch { anyShowing = false; }
                    if (anyShowing) break;
                    await UniTask.DelayFrame(1);
                }
                if (!anyShowing && !p.Done)
                {
                    PveLog.W("[b3-shop] " + source + " " + playerId + " 5249 price window did not show"
                        + " -> skipped (no gold, no count)");
                    return false;
                }

                int frames = 0;
                while (!p.Done && frames < 3600 && Active && PveRelicReward.IsInBattleScene()) { await UniTask.DelayFrame(1); frames++; }
                try { if (SimpleSingletonProvider<UIManager>.inst.landRelic.isShowing)
                    SimpleSingletonProvider<UIManager>.inst.landRelic.Hide(); } catch { }

                if (!p.Done)
                {
                    PveLog.W("[b3-shop] " + source + " " + playerId + " 5249 price window timed out with no"
                        + " answer -> treated as cancel (no gold, no count)");
                    return false;
                }
                if (p.Select != 2)
                {
                    PveLog.W("[b3-shop] " + source + " " + playerId + " CANCELLED the purchase (legit);"
                        + " gold=0 deducted, purchase count unchanged at " + bought);
                    return false;
                }
                // Sure was pressed (window already gates gold < price). Re-check defensively.
                if (pd.Property.gold.Value < price)
                {
                    PveLog.W("[b3-shop] " + source + " " + playerId + " confirm but gold "
                        + pd.Property.gold.Value + " < price " + price + " -> refused, no charge");
                    try { SimpleSingletonProvider<UIManager>.inst.tips.ShowTips(10013); } catch { }
                    return false;
                }

                // Official shelf: 5211 3-choice, Lv=SupLv=current star, first slot fixed to the
                // current star quality. OfferLand grants the picked chip on its own. Only after a
                // successful pick do we charge and bump the count (purchase is complete).
                int picked = await PveRelicReward.OfferLand(playerId, "shop shelf (5249 price " + price + ")");
                if (picked == 0)
                {
                    PveLog.W("[b3-shop] " + source + " " + playerId + " purchase NOT completed (no chip"
                        + " picked from the shelf) -> no gold deducted, count unchanged at " + bought);
                    return false;
                }
                await PveData.AddGold(playerId, -price, "relic shop purchase price " + price + " (" + source + ")");
                PveRelicLedger.Seat(playerId).ShopBuyCount = bought + 1;
                PveLog.W("[b3-shop] " + playerId + " BOUGHT chip " + picked + " " + PveRelics.Name(picked)
                    + " for " + price + " gold (purchase #" + (bought + 1) + ", next price="
                    + PriceFor(bought + 1) + ")");
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[b3-shop] purchase EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
            finally
            {
                _pending = null;
                if (prevFocus != 0 && prevFocus != playerId)
                    PveCoop.SetActivePlayer(prevFocus, "restore after relic shop");
            }
        }
    }

    // Local BuyRelicC2S: consumes the price window's Sure/Cancel and never sends a packet.
    public class PveLocalBuyRelicRPC : BuyRelicC2SRPC
    {
        public override RPCAsyncResult BuyRelicC2SCall(BuyRelicC2S req)
        {
            long sn = req.Info != null ? req.Info.Sn : 0L;
            if (!PveRelicShop.Active)
            {
                PveLog.W("[b3-shop] stale local BuyRelicC2S ignored (relic shop flow not active)");
                return PveHeroSelect.PendingResult();
            }
            PveLog.W("[b3-shop] local RPC: BuyRelicC2S{Sn=" + sn + ", Select=" + req.Select
                + ", RelicGold=" + req.RelicGold + ", DivinationGold=" + req.DivinationGold
                + ", Discount=" + req.Discount + "} (never sent)");
            PveRelicShop.HandleResult(sn, req.Select, req.RelicGold);
            return PveHeroSelect.PendingResult();
        }
    }

    // ==================================================================
    // B3 — reachable local transfer path for 50093/50098/50042/50041
    //
    // Official 82016 D3 evidence: the transfer is PVEShopBuyC2S.AssistPlayer + AssistGold
    // in the 5215 PVE card shop ATM (AssistGold=5). Blockers found in the local four-seat
    // build, all documented (not hidden):
    //   1) cs/UI/LandShopWindow.OnShown hides btn_Transfer (and child "n30") when
    //      room.MapType == 10 (and MapType==6 && MapId==101). The local four-seat battle is
    //      exactly MapType 10, so the official transfer button is hidden by default.
    //   2) cs/Core.Tutorial/TutorialLandPveshop.RequestPVEShopBuyC2S ignores assistPlayer
    //      entirely and always sends AssistPlayer=0 (MapType10 uses the tutorial path).
    //   3) The official LandLogic.RequestPVEShopBuyC2S builds PVEShopBuyC2S WITHOUT AssistGold
    //      (the 5 lives in the shop-opening PVEShopBuyC2S / PVEShopData.AssistGold).
    //
    // B3 resolution (prefers official UI): after the PVE card shop opens, re-show the
    // official transfer button (same window, same ATM, same PVEShopBuyC2S shape); the
    // transfer itself is consumed by the local PVEShopBuyC2S RPC -> PveRelics.LocalTransfer
    // (moves the AssistGold gold between the two local seats and fires the chip hooks).
    // No packet is sent. The exact gold amount comes from PVEShopData.AssistGold, never
    // fabricated. If the official ATM cannot be reached in some build, the same
    // PveRelics.LocalTransfer entry point is the verifiable local path.
    // ==================================================================

    public static class PveB3Transfer
    {
        // Re-show the official transfer button on the PVE card shop after it opens.
        public static void EnableTransferButton()
        {
            try
            {
                if (!PveCoop.Active) return;
                if (!PveNurture.IsLocalPve()) return;
                int heroes = 0;
                foreach (BattlePlayerData pd in PveBoard.AllHeroes()) if (pd != null) heroes++;
                if (heroes < 2)
                {
                    PveLog.W("[b3-transfer] only " + heroes + " hero in the battle -> transfer not offered");
                    return;
                }
                LandShopWindow shop = SimpleSingletonProvider<UIManager>.inst.landShop;
                UILandShopWindow win = shop != null ? shop.contentPane as UILandShopWindow : null;
                if (win == null)
                {
                    PveLog.W("[b3-transfer] PVE shop contentPane is not UILandShopWindow -> transfer button not re-enabled");
                    return;
                }
                if (win.btn_Transfer != null) win.btn_Transfer.visible = true;
                GObject n30 = win.GetChild("n30");
                if (n30 != null) n30.visible = true;
                int assist = 0;
                try
                {
                    LandLogic land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                    if (land != null && land.PVEShopData != null) assist = land.PVEShopData.AssistGold;
                }
                catch { }
                PveLog.W("[b3-transfer] official ATM transfer button re-enabled (MapType10 hides it by"
                    + " default; PVEShopData.AssistGold=" + assist + ", heroes=" + heroes + ")");
            }
            catch (Exception e) { PveLog.W("[b3-transfer] enable button EX " + e.GetType().Name + " " + e.Message); }
        }

        // Consume a PVEShopBuyC2S locally. Returns true when handled (never send a packet).
        public static bool HandleLocalBuy(PVEShopBuyC2S req)
        {
            if (!PveCoop.Active || req == null) return false;
            LandLogic land = null;
            long sender = 0L;
            int assistGold = req.AssistGold;
            try
            {
                land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                if (land != null && land.CardShopAction != null) sender = land.CardShopAction.PlayerId;
                if (assistGold <= 0 && land != null && land.PVEShopData != null)
                    assistGold = land.PVEShopData.AssistGold;
            }
            catch (Exception e) { PveLog.W("[b3-transfer] sender/amount read EX " + e.Message); }

            if (req.AssistPlayer != 0L)
            {
                PveLog.W("[b3-transfer] ATM transfer request sender=" + sender + " target=" + req.AssistPlayer
                    + " gold=" + assistGold + " (local, no packet)");
                if (sender != 0L)
                    PveRelics.LocalTransfer(sender, req.AssistPlayer, assistGold, "ATM transfer (PVEShopBuyC2S.AssistPlayer)").Forget();
                else
                    PveLog.W("[b3-transfer] transfer ignored: shop owner (sender) unknown");
                return true;
            }
            if (req.IsClose)
            {
                CloseShopLocally(sender);
                return true;
            }
            // Normal card buy under MapType10 uses the tutorial handler, not this RPC; a stray
            // non-assist buy is suppressed so it can never put a packet on the wire.
            PveLog.W("[b3-transfer] non-assist PVEShopBuyC2S in four-seat local mode suppressed (no packet)");
            return true;
        }

        public static void CloseShopLocally(long playerId)
        {
            try
            {
                PveNurtureShop.CancelWait();
                MonoSingletonProvider<NetManager>.inst.RPC.PVEShopBuyS2C
                    .OnPVEShopBuyS2CServerCallBackAsync(new PVEShopBuyS2C { PlayerId = playerId, IsClose = true },
                        0, isDispatch: true)
                    .Forget();
                PveLog.W("[b3-transfer] local shop/ATM close dispatched (PVEShopBuyS2C.IsClose=true, no packet)");
            }
            catch (Exception e) { PveLog.W("[b3-transfer] close EX " + e.GetType().Name + " " + e.Message); }
        }
    }
}
