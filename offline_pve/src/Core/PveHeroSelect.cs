using System;
using System.Collections.Generic;
using System.Reflection;
using Core;
using Core.Net;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    public class HeroPickResult
    {
        public bool Ok;
        public bool Cancelled;
        public int HeroId;
        public int SkinId;
    }

    // Offline simulation for the official RoomHeroPanel flow on local map 82016.
    //
    // The panel is the stock UI.RoomHeroPanel / UIPanelType.RoomHero; it reads the real
    // account card list (heroCard.GetHeroCards(checkStatus:true)), skin ownership and the
    // usual sort/confirm flow. While the local selection room is open we swap the three
    // C2S call objects for local ones, so ChoiceHero/AffirmHero/ChooseSkin never hit the
    // network and the panel still receives the same callbacks the server would send.
    public static class PveHeroSelect
    {
        public static bool Active;

        private static RoomInfo _room;
        private static long _selfId;
        private static int _heroId;
        private static int _skinId;
        private static bool _done;
        private static bool _ok;
        private static bool _cancelled;
        private static bool _affirm;
        private static int _seatIndex = -1;
        private static MethodInfo _finishMethod;
        private static FieldInfo _timerField;
        private static bool _timerWarned;

        private static ChoiceHeroC2S2RPC _origChoice;
        private static AffirmHeroC2SRPC _origAffirm;
        private static ChooseSkinC2SRPC _origChooseSkin;
        private static ApplyChangeSlotC2SRPC _origApplySlot;

        public static void Install(RoomInfo room)
        {
            Install(room, -1);
        }

        public static void Install(RoomInfo room, int seatIndex)
        {
            _room = room;
            _seatIndex = seatIndex;
            _selfId = SimpleSingletonProvider<GameLogicManager>.inst.account.GetPlayerID();
            _heroId = 0;
            _skinId = 0;
            _done = false;
            _ok = false;
            _cancelled = false;
            _affirm = false;
            if (_finishMethod == null)
                _finishMethod = typeof(RPCAsyncResult).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic);

            RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
            _origChoice = rpc.ChoiceHeroC2S2;
            _origAffirm = rpc.AffirmHeroC2S;
            _origChooseSkin = rpc.ChooseSkinC2S;
            _origApplySlot = rpc.ApplyChangeSlotC2S;
            rpc.ChoiceHeroC2S2 = new PveLocalChoiceHeroRPC();
            rpc.AffirmHeroC2S = new PveLocalAffirmHeroRPC();
            rpc.ChooseSkinC2S = new PveLocalChooseSkinRPC();
            rpc.ApplyChangeSlotC2S = new PveLocalApplyChangeSlotRPC();
            Active = true;
            PveLog.W("[select] local RPC simulation installed (RoomHero official flow) room=" + room.Id
                + " state=" + room.State + " map=" + room.MapId + " mapType=" + room.MapType);
        }

        public static void Uninstall()
        {
            Active = false;
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (_origChoice != null) rpc.ChoiceHeroC2S2 = _origChoice;
                if (_origAffirm != null) rpc.AffirmHeroC2S = _origAffirm;
                if (_origChooseSkin != null) rpc.ChooseSkinC2S = _origChooseSkin;
                if (_origApplySlot != null) rpc.ApplyChangeSlotC2S = _origApplySlot;
            }
            catch (Exception e) { PveLog.W("[select] rpc restore fail " + e.Message); }
            _room = null;
        }

        public static void LogAccountHeroes()
        {
            try
            {
                List<HeroCardData> cards = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetHeroCards(true);
                PveLog.W("[select] account selectable cards=" + cards.Count);
                for (int i = 0; i < cards.Count; i++)
                {
                    HeroCardData c = cards[i];
                    int lv = c.PveData != null ? c.PveData.Level : c.LV;
                    int skin = c.standingPainting != null ? c.standingPainting.ItemID : 0;
                    string talent = c.PveData != null ? string.Join(",", c.PveData.Talent) : "";
                    PveLog.W("[select] hero[" + i + "] id=" + c.HeroId + " nameId=" + (c.InfoConfig != null ? c.InfoConfig.NameID : 0)
                        + " lv=" + lv + " cardLv=" + c.LV + " status=" + c.heroStatus + " has=" + c.IsHas
                        + " collect=" + c.CollectStatus + " skin=" + skin + " talent=[" + talent + "]"
                        + " weight=" + (c.InfoConfig != null ? c.InfoConfig.OrderWeight : 0));
                }
            }
            catch (Exception e) { PveLog.W("[select] hero list log fail " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask<HeroPickResult> Wait()
        {
            while (!_done)
            {
                CancelCountdown();
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    PveLog.W("[select] back key -> cancel local 82016 hero selection");
                    Cancel();
                }
                await UniTask.DelayFrame(1);
            }
            HeroPickResult r = new HeroPickResult
            {
                Ok = _ok,
                Cancelled = _cancelled,
                HeroId = _heroId,
                SkinId = _skinId
            };
            PveLog.W("[select] wait done ok=" + r.Ok + " cancelled=" + r.Cancelled + " hero=" + r.HeroId + " skin=" + r.SkinId);
            return r;
        }

        public static void Cancel()
        {
            if (_done) return;
            _cancelled = true;
            _ok = false;
            _done = true;
        }

        public static void HandleChoice(int heroId)
        {
            if (!Active) return;
            HeroCardData card = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetCardData(heroId);
            if (card == null)
            {
                PveLog.W("[select] choice ignored, no card data hero=" + heroId);
                return;
            }
            if (card.heroStatus == HeroStatus.None)
            {
                PveLog.W("[select] choice ignored, locked hero=" + heroId + " status=" + card.heroStatus + " has=" + card.IsHas);
                return;
            }
            if (!card.IsHas)
            {
                // Four-seat mode is account-owned only: no trial / unowned heroes.
                PveLog.W("[select] choice ignored, hero=" + heroId + " not owned (IsHas=false, status=" + card.heroStatus + ")");
                _heroId = 0;
                return;
            }
            if (PveCoop.Active && PveCoop.HeroUsed(heroId, _seatIndex))
            {
                PveLog.W("[select] choice ignored, hero=" + heroId + " already picked by another seat");
                _heroId = 0;
                return;
            }
            _heroId = heroId;
            _skinId = card.standingPainting != null ? card.standingPainting.ItemID : 0;
            int battleLevel = card.PveData != null ? card.PveData.GetBattlePveLevel() : card.LV;
            if (battleLevel <= 0 && card.PveData != null) battleLevel = card.PveData.Level;
            HeroBar bar = EnsureBar();
            bar.HeroId = heroId;
            bar.Affirm = false;
            bar.AffirmedSkin = false;
            bar.UseAdorn = _skinId;
            bar.PveLevel = battleLevel;
            bar.PveTalentId = card.PveData != null ? card.PveData.GetLastLockTalentId() : 0;
            RoomPlayer self = _room.GetSelfInfo();
            if (self != null) self.UpdateStandingPainting(heroId, _skinId);
            PveLog.W("[select] choice hero=" + heroId + " pveLevel=" + battleLevel
                + " cardLevel=" + card.LV + " pveData=" + (card.PveData != null ? card.PveData.Level : -1)
                + " status=" + card.heroStatus + " has=" + card.IsHas
                + " talent=" + bar.PveTalentId + " skin=" + _skinId);
            DispatchBox();
        }

        public static void HandleAffirm()
        {
            if (!Active) return;
            if (_heroId == 0)
            {
                // Manual-only: never auto-pick. A rejected (unowned/trial/duplicate) pick
                // leaves the panel's confirm button retained and its list untouchable, so
                // restore interaction instead of soft-locking the selection.
                PveLog.W("[select] affirm ignored: no valid hero chosen (auto-pick disabled); restoring panel");
                RestorePanelAfterRejectedAffirm();
                return;
            }
            HeroBar bar = EnsureBar();
            bar.HeroId = _heroId;
            bar.Affirm = true;
            bar.AffirmedSkin = false;
            bar.UseAdorn = _skinId;
            RoomPlayer self = _room.GetSelfInfo();
            if (self != null) self.UpdateStandingPainting(_heroId, _skinId);
            _affirm = true;
            _room.State = Room.Types.State.ChoiceSkin;
            PveLog.W("[select] affirm hero=" + _heroId + " skin=" + _skinId + " (self)");
            DispatchBox();
            try { SimpleSingletonProvider<GameLogicManager>.inst.room.signal.SureHero.Dispatch(_heroId, _selfId, false); }
            catch (Exception e) { PveLog.W("[select] SureHero dispatch fail " + e.Message); }
        }

        public static void HandleChooseSkin(int heroId, int useAdorn, bool affirmed)
        {
            if (!Active) return;
            if (!_affirm)
            {
                PveLog.W("[select] choose skin before affirm ignored hero=" + heroId);
                return;
            }
            if (heroId != 0 && heroId != _heroId) _heroId = heroId;
            if (useAdorn != 0) _skinId = useAdorn;
            if (_skinId == 0) _skinId = DefaultSkin(_heroId);
            HeroBar bar = EnsureBar();
            bar.HeroId = _heroId;
            bar.Affirm = true;
            bar.UseAdorn = _skinId;
            RoomPlayer self = _room.GetSelfInfo();
            if (self != null) self.UpdateStandingPainting(_heroId, _skinId);
            if (affirmed)
            {
                bar.AffirmedSkin = true;
                _room.State = Room.Types.State.ChoiceSkin;
                PveLog.W("[select] skin affirmed hero=" + _heroId + " skin=" + _skinId + " -> local 82016 start");
                try { SimpleSingletonProvider<GameLogicManager>.inst.room.signal.SureSkin.Dispatch(_selfId, true); }
                catch (Exception e) { PveLog.W("[select] SureSkin dispatch fail " + e.Message); }
                _ok = true;
                _done = true;
            }
            else
            {
                PveLog.W("[select] skin preview hero=" + _heroId + " skin=" + _skinId);
                try { SimpleSingletonProvider<GameLogicManager>.inst.room.signal.SureSkin.Dispatch(_selfId, false); }
                catch (Exception e) { PveLog.W("[select] SureSkin preview dispatch fail " + e.Message); }
            }
        }

        // A completed RPCAsyncResult is expected by the panel's OnFinishedOnly hooks. The
        // real result is created by an internal ctor, so build/finish it through reflection
        // one frame later (after the caller has attached its listener).
        public static RPCAsyncResult PendingResult()
        {
            RPCAsyncResult res = (RPCAsyncResult)Activator.CreateInstance(typeof(RPCAsyncResult), true);
            FinishLater(res).Forget();
            return res;
        }

        private static async UniTaskVoid FinishLater(RPCAsyncResult res)
        {
            await UniTask.DelayFrame(1);
            try
            {
                if (_finishMethod == null)
                    _finishMethod = typeof(RPCAsyncResult).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic);
                _finishMethod.Invoke(res, null);
            }
            catch (Exception e) { PveLog.W("[select] rpc finish fail " + e.GetType().Name + " " + e.Message); }
        }

        // Re-enable the official panel after a confirm that could not be honoured
        // (invalid choice). Without this the list stays untouchable and the player cannot
        // choose another hero.
        public static void RestorePanelAfterRejectedAffirm()
        {
            try
            {
                RoomHeroPanel panel = SimpleSingletonProvider<UIManager>.inst.currentPanel as RoomHeroPanel;
                if (panel == null || panel.UIObject == null) return;
                UIRoomHeroPanel ui = panel.UIObject;
                if (ui.list_RendererSelectRole != null)
                    ui.list_RendererSelectRole.touchable = true;
                if (ui.btn_SureHero != null)
                {
                    ui.btn_SureHero.grayed = false;
                    ui.btn_SureHero.touchable = true;
                    ui.btn_SureHero.onClick.Release();
                }
                PveLog.W("[select] panel interaction restored after rejected confirm");
            }
            catch (Exception e) { PveLog.W("[select] restore panel EX " + e.GetType().Name + " " + e.Message); }
        }

        // Four-seat manual selection: the official RoomHeroPanel starts a countdown that
        // auto-confirms on timeout. Cancel it every frame while waiting for the human pick,
        // and clear the field so a later "resume" cannot restart it.
        private static void CancelCountdown()
        {
            try
            {
                RoomHeroPanel panel = SimpleSingletonProvider<UIManager>.inst.currentPanel as RoomHeroPanel;
                if (panel == null) return;
                if (_timerField == null)
                    _timerField = typeof(RoomHeroPanel).GetField("timeLimiter", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_timerField == null)
                {
                    if (!_timerWarned)
                    {
                        _timerWarned = true;
                        PveLog.W("[select] WARN RoomHeroPanel.timeLimiter field missing: timeout auto-confirm cannot be verified off");
                    }
                    return;
                }
                object timer = _timerField.GetValue(panel);
                if (timer == null) return;
                MethodInfo cancel = timer.GetType().GetMethod("Cancel", Type.EmptyTypes);
                if (cancel != null) cancel.Invoke(timer, null);
                _timerField.SetValue(panel, null);
                PveLog.W("[select] countdown cancelled (manual selection, no auto-confirm)");
            }
            catch (Exception e) { PveLog.W("[select] cancel countdown EX " + e.GetType().Name + " " + e.Message); }
        }

        private static int DefaultSkin(int heroId)
        {
            try
            {
                HeroCardData c = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetCardData(heroId);
                if (c != null && c.standingPainting != null) return c.standingPainting.ItemID;
            }
            catch { }
            return 0;
        }

        private static HeroBar EnsureBar()
        {
            if (_room.Box == null)
            {
                _room.UpdateHeroBox(new HeroBarBox());
            }
            HeroBar bar;
            if (!_room.Box.Box.TryGetValue(_selfId, out bar))
            {
                bar = new HeroBar { PlayerId = _selfId };
                _room.Box.Box.Add(_selfId, bar);
            }
            return bar;
        }

        private static void DispatchBox()
        {
            try { SimpleSingletonProvider<GameLogicManager>.inst.room.signal.refreshHeroList.Dispatch(_room.Box, false); }
            catch (Exception e) { PveLog.W("[select] refreshHeroList dispatch fail " + e.Message); }
        }
    }

    public class PveLocalChoiceHeroRPC : ChoiceHeroC2S2RPC
    {
        public override RPCAsyncResult ChoiceHeroC2S2Call(ChoiceHeroC2S2 req)
        {
            if (!PveHeroSelect.Active) { PveLog.W("[select] stale local ChoiceHero call ignored"); return PveHeroSelect.PendingResult(); }
            PveHeroSelect.HandleChoice(req.HeroId);
            return PveHeroSelect.PendingResult();
        }
    }

    public class PveLocalAffirmHeroRPC : AffirmHeroC2SRPC
    {
        public override RPCAsyncResult AffirmHeroC2SCall(AffirmHeroC2S req)
        {
            if (!PveHeroSelect.Active) { PveLog.W("[select] stale local AffirmHero call ignored"); return PveHeroSelect.PendingResult(); }
            PveHeroSelect.HandleAffirm();
            return PveHeroSelect.PendingResult();
        }
    }

    public class PveLocalChooseSkinRPC : ChooseSkinC2SRPC
    {
        public override RPCAsyncResult ChooseSkinC2SCall(ChooseSkinC2S req)
        {
            if (!PveHeroSelect.Active) { PveLog.W("[select] stale local ChooseSkin call ignored"); return PveHeroSelect.PendingResult(); }
            PveHeroSelect.HandleChooseSkin(req.HeroId, req.UseAdorn, req.Affirmed);
            return PveHeroSelect.PendingResult();
        }
    }

    public class PveLocalApplyChangeSlotRPC : ApplyChangeSlotC2SRPC
    {
        public override RPCAsyncResult ApplyChangeSlotC2SCall(ApplyChangeSlotC2S req)
        {
            PveLog.W("[select] local change-slot request ignored (single local player)");
            return PveHeroSelect.PendingResult();
        }
    }
}