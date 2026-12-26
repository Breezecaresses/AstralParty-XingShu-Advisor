using System;
using Core.Net;
using Core.Tutorial;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.protocol;
using Tools;
using UI;

namespace JxpdPve
{
    // B2a runtime hooks that cannot live inside PveRelics' data helpers:
    //   * UpdateHeroAttrS2C: 50081 (+2 effect-card damage) / 50082 (-1 incoming damage at
    //     <=50% HP) must be applied to HeroHpChangeS2C BEFORE the original BattleLogic
    //     handler writes the HP value;
    //   * UseEffectCardS2C: 50035 effect-card counter and the caster context used by 50081;
    //   * AskBattleC2S: serve the challenge-window "放过" (Leave) request locally so EVERY
    //     local four-seat hero can pass even though MapType 10 hides the official Leave
    //     button (no 50078/50079 requirement; those chips' triggers still fire for owners via
    //     PveRelics.OnForgiveMonster). The button itself stays governed by PveRelics.
    //     TryEnableForgiveButton, which keeps the official Skill_307.CheckChallengeLeave
    //     restriction. The request never leaves the device; the corresponding
    //     AskBattleS2C{IsBattle=false} and TutorialBoardGameManager.FinishPK() are dispatched locally.
    // PveBattle.cs is not involved.
    public static class PveChipHooks
    {
        private static bool _installed;
        private static UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate _origAttr;
        private static BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate _origBattleCard;
        private static AskBattleC2SRPC _origAsk;
        [ThreadStatic] private static int _reentryAttr;
        [ThreadStatic] private static int _reentryBattleCard;

        public static void Install()
        {
            // Re-install when the RPC manager rebuilt its handlers (new scene / new
            // TutorialGame). Always bind directly to canonical GameLogic.* handlers via
            // PveRpcSafeBind so outer XingShu.Runtime polling hooks (MatchProtocolObserver,
            // LocalHandCardProbe) can never create a 2-wrapper recursion cycle.
            if (_installed && ChainIntact()) return;
            if (_installed) PveLog.W("[chip-hooks] chain lost; re-installing");
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc == null)
                {
                    PveLog.W("[chip-hooks] install skipped: RPCMsgManager missing");
                    return;
                }
                if (rpc.UpdateHeroAttrS2C != null && !AttrWrapped(rpc))
                {
                    _origAttr = PveRpcSafeBind.ResolveVanillaUpdateHeroAttr();
                    if (_origAttr != null)
                    {
                        rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync = WrappedAttr;
                        PveLog.W("[chip-hooks] UpdateHeroAttrS2C wrapped (cycle-proof vanilla bind; 50081 +2 dmg / 50082 -1 dmg)");
                    }
                    else PveLog.W("[chip-hooks] WARN vanilla UpdateHeroAttrS2C handler unavailable; 50081/50082 hp hooks inactive");
                }
                // UseEffectCardS2C has exactly ONE wrapper (PveCardHook). Two independent
                // wrappers on the same delegate used to re-wrap each other and end in a
                // delegate cycle (stack overflow on skill release). PveCardHook now calls
                // into this class through BeforeEffectCard / AfterEffectCard instead.
                if (rpc.UseEffectCardS2C != null) PveCardHook.Install();
                if (rpc.BattleUseCardS2C != null && !BattleCardWrapped(rpc))
                {
                    _origBattleCard = PveRpcSafeBind.ResolveVanillaBattleUseCard();
                    if (_origBattleCard != null)
                    {
                        rpc.BattleUseCardS2C.OnBattleUseCardS2CServerCallBackAsync = WrappedBattleCard;
                        PveLog.W("[chip-hooks] BattleUseCardS2C wrapped (cycle-proof vanilla bind; 50033 hand card played)");
                    }
                    else PveLog.W("[chip-hooks] WARN vanilla BattleUseCardS2C handler unavailable; 50033 battle-card branch inactive");
                }
                if (rpc.AskBattleC2S != null && !(rpc.AskBattleC2S is PveLocalAskBattleRPC))
                {
                    _origAsk = rpc.AskBattleC2S;
                    rpc.AskBattleC2S = new PveLocalAskBattleRPC(_origAsk);
                    PveLog.W("[chip-hooks] AskBattleC2S wrapped (local 放过 for any hero; 50078/50079 triggers kept; no packet)");
                }
                _installed = true;
            }
            catch (Exception e)
            {
                PveLog.W("[chip-hooks] install EX " + e.GetType().Name + " " + e.Message);
            }
        }

        // Delegate == is value equality (target + method), so this is true whenever our
        // static wrapper is the handler currently installed.
        private static bool AttrWrapped(RPCMsgManager rpc)
        {
            return rpc.UpdateHeroAttrS2C != null
                && rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync
                    == (UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate)WrappedAttr;
        }

        private static bool BattleCardWrapped(RPCMsgManager rpc)
        {
            return rpc.BattleUseCardS2C != null
                && rpc.BattleUseCardS2C.OnBattleUseCardS2CServerCallBackAsync
                    == (BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate)WrappedBattleCard;
        }

        private static bool ChainIntact()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc == null) return false;
                if (_origAsk != null && !(rpc.AskBattleC2S is PveLocalAskBattleRPC)) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        public static void Uninstall()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null)
                {
                    if (rpc.UpdateHeroAttrS2C != null && AttrWrapped(rpc))
                        rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaUpdateHeroAttr() ?? _origAttr;
                    if (rpc.BattleUseCardS2C != null && BattleCardWrapped(rpc))
                        rpc.BattleUseCardS2C.OnBattleUseCardS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaBattleUseCard() ?? _origBattleCard;
                    if (rpc.AskBattleC2S is PveLocalAskBattleRPC && _origAsk != null)
                        rpc.AskBattleC2S = _origAsk;
                }
            }
            catch (Exception e) { PveLog.W("[chip-hooks] uninstall EX " + e.GetType().Name + " " + e.Message); }
            // The single UseEffectCardS2C wrapper belongs to PveCardHook; drop it there.
            PveCardHook.Uninstall();
            _installed = false;
            _origAsk = null;
        }

        private static async UniTask WrappedAttr(UpdateHeroAttrS2C model, int errId, bool isDispatch)
        {
            if (!PveCoop.Active || !_installed || _reentryAttr >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaUpdateHeroAttr(model, errId, isDispatch);
                return;
            }
            _reentryAttr++;
            try
            {
                System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<long, int>> gains = null;
                System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<long, long>> heals = null;
                try { PveRelics.AdjustAttrS2C(model); }
                catch (Exception e) { PveLog.W("[chip-hooks] attr adjust EX " + e.GetType().Name + " " + e.Message); }
                System.Collections.Generic.List<PveRelics.EnergyHpTrigger> energyHp = null;
                try { energyHp = PveRelics.CaptureEnergyHpTriggers(model); }
                catch (Exception e) { PveLog.W("[chip-hooks] energy hp capture EX " + e.GetType().Name + " " + e.Message); }
                try { gains = PveRelics.CaptureCardGains(model); }
                catch (Exception e) { PveLog.W("[chip-hooks] card gain capture EX " + e.GetType().Name + " " + e.Message); }
                try { heals = PveRelics.CaptureHealTriggers(model); }
                catch (Exception e) { PveLog.W("[chip-hooks] heal capture EX " + e.GetType().Name + " " + e.Message); }
                System.Collections.Generic.List<PveRelics.MarkTrigger> marks = null;
                try { marks = PveRelics.CaptureMarkTriggers(model); }
                catch (Exception e) { PveLog.W("[chip-hooks] mark capture EX " + e.GetType().Name + " " + e.Message); }
                await PveRpcSafeBind.InvokeVanillaUpdateHeroAttr(model, errId, isDispatch);
                try { await PveRelics.ApplyEnergyHpTriggers(energyHp); }
                catch (Exception e) { PveLog.W("[chip-hooks] energy hp apply EX " + e.GetType().Name + " " + e.Message); }
                try { await PveRelics.ApplyCardGains(gains); }
                catch (Exception e) { PveLog.W("[chip-hooks] card gain apply EX " + e.GetType().Name + " " + e.Message); }
                try { await PveRelics.ApplyHealTriggers(heals); }
                catch (Exception e) { PveLog.W("[chip-hooks] heal apply EX " + e.GetType().Name + " " + e.Message); }
                try { await PveRelics.ApplyMarkTriggers(marks); }
                catch (Exception e) { PveLog.W("[chip-hooks] mark apply EX " + e.GetType().Name + " " + e.Message); }
            }
            finally
            {
                _reentryAttr--;
            }
        }

        private static async UniTask WrappedBattleCard(BattleUseCardS2C model, int errId, bool isDispatch)
        {
            if (!PveCoop.Active || !_installed || _reentryBattleCard >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaBattleUseCard(model, errId, isDispatch);
                return;
            }
            _reentryBattleCard++;
            try
            {
                try
                {
                    if (model != null && model.CardId != 0)
                        PveRelics.OnHandCardPlayed(model.PlayerId, model.CardId, false);
                }
                catch (Exception e) { PveLog.W("[chip-hooks] battle card EX " + e.GetType().Name + " " + e.Message); }
                await PveRpcSafeBind.InvokeVanillaBattleUseCard(model, errId, isDispatch);
            }
            finally
            {
                _reentryBattleCard--;
            }
        }

        // Called by PveCardHook (the single owner of the UseEffectCardS2C wrapper) before
        // the original handler runs. Kept as free functions so that only one delegate
        // wrapper ever exists on that RPC — see the class comment.
        public static void BeforeEffectCard(UseEffectCardS2C model)
        {
            try
            {
                if (model == null) return;
                if (model.UseSkill) PveRelics.ClearCardContext();
                else
                {
                    PveRelics.OnHandCardPlayed(model.PlayerId, model.CardId, true);
                    PveRelics.OnEffectCardUsed(model.PlayerId, model.CardId);
                }
            }
            catch (Exception e) { PveLog.W("[chip-hooks] effect card EX " + e.GetType().Name + " " + e.Message); }
        }

        // Called by PveCardHook after the original handler ran.
        public static async UniTask AfterEffectCard(UseEffectCardS2C model)
        {
            try
            {
                // 50030 / 50048: "使用主动技能后" — after the original skill handler ran.
                if (model != null && model.UseSkill) await PveRelics.OnActiveSkillUsed(model.PlayerId);
            }
            catch (Exception e) { PveLog.W("[chip-hooks] active skill chip EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    public class PveLocalAskBattleRPC : AskBattleC2SRPC
    {
        private readonly AskBattleC2SRPC _orig;

        public PveLocalAskBattleRPC(AskBattleC2SRPC orig) { _orig = orig; }

        public override RPCAsyncResult AskBattleC2SCall(AskBattleC2S req)
        {
            try
            {
                if (PveCoop.Active)
                {
                    if (req != null && !req.IsBattle)
                    {
                        long attacker, defender;
                        PveRelics.TryGetFightPair(out attacker, out defender);
                        PveLog.W("[chip-hooks] local RPC: AskBattleC2S is_battle=false (放过) attacker="
                            + attacker + " monster=" + defender + " -> served locally, no packet");
                        // 1) hide the challenge window the same way the server response would.
                        MonoSingletonProvider<NetManager>.inst.RPC.AskBattleS2C
                            .OnAskBattleS2CServerCallBackAsync(new AskBattleS2C { IsBattle = false }, 0, isDispatch: true)
                            .Forget();
                        // 2) release TutorialBoardGameManager.StartPK's wait so MoveStop continues.
                        try
                        {
                            TutorialGame.GetSystem<TutorialBoardManager>().gameManager.FinishPK();
                            PveLog.W("[chip-hooks] 放过: TutorialBoardGameManager.FinishPK() (PK wait cancelled)");
                        }
                        catch (Exception e) { PveLog.W("[chip-hooks] FinishPK EX " + e.GetType().Name + " " + e.Message); }
                        // 3) 50078/50079 "放过怪物后" effects.
                        PveRelics.OnForgiveMonster(attacker, defender).Forget();
                        return PveHeroSelect.PendingResult();
                    }
                    // Four-seat local mode: the tutorial path dispatches AskBattleS2C directly,
                    // so this RPC is only reached by the Leave path; never send it.
                    PveLog.W("[chip-hooks] AskBattleC2S is_battle=true suppressed in four-seat local mode (no packet)");
                    return PveHeroSelect.PendingResult();
                }
            }
            catch (Exception e) { PveLog.W("[chip-hooks] AskBattle local EX " + e.GetType().Name + " " + e.Message); }
            return _orig != null ? _orig.AskBattleC2SCall(req) : PveHeroSelect.PendingResult();
        }
    }
}