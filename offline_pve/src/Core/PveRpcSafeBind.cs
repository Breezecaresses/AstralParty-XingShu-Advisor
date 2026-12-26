using System;
using System.Reflection;
using Core.Net;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.protocol;
using Tools;

namespace JxpdPve
{
    /// <summary>
    /// Cycle-proof S2C vanilla callback binder for XingShu.OfflinePve.
    ///
    /// Why this exists:
    /// XingShu.Runtime (MonsterTargetRuntime, MatchProtocolObserver, etc.) polls
    /// RPCMsgManager.*S2C delegates and re-wraps them whenever the delegate does not
    /// equal its own wrapper. If an external plugin wraps rpc.X by capturing the
    /// current delegate (XingShu.Runtime's wrapper) and overwriting rpc.X, XingShu.Runtime
    /// re-wraps on the next tick and overwrites its own _orig with our wrapper, creating
    /// a 2-wrapper infinite recursion cycle (Runtime -> OfflinePve -> Runtime -> ...)
    /// that crashes IL2CPP with a 1 MB native stack overflow (0xc0000005 in ntdll.dll)
    /// on the very first ThrowDiceS2C / MoveS2C / BattleS2C / PVEShopBuyS2C event.
    ///
    /// Binding directly to the canonical AstralParty.Runtime GameLogic.* handler guarantees
    /// a strictly acyclic DAG:
    ///   [Optional XingShu.Runtime Wrapper] -> [XingShu.OfflinePve Wrapper] -> [GameLogic.*]
    /// And when PveCoop.Active is false (e.g., after returning to Home / entering online play),
    /// every OfflinePve wrapper transparently forwards directly to GameLogic.* with zero
    /// side effects and zero dropped packets.
    /// </summary>
    public static class PveRpcSafeBind
    {
        private const BindingFlags VanillaMethodFlags =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly MethodInfo MiThrowDice =
            typeof(BattleLogic).GetMethod("OnThrowDiceS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiMove =
            typeof(BattleLogic).GetMethod("OnMoveS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiBattle =
            typeof(FightLogic).GetMethod("OnBattleS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiBattleUseCard =
            typeof(FightLogic).GetMethod("OnBattleUseCardS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiUpdateHeroAttr =
            typeof(ActionLogic).GetMethod("OnUpdateHeroAttrS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiPveShopBuy =
            typeof(LandLogic).GetMethod("OnPVEShopBuyS2CServerCallBack", VanillaMethodFlags);

        private static readonly MethodInfo MiUseEffectCard =
            typeof(CardLogic).GetMethod("OnUseEffectCardS2CServerCallBack", VanillaMethodFlags);

        private static object _cachedBattleOwner;
        private static ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate _vanillaThrowDice;
        private static MoveS2CRPC.OnMoveS2CServerDelegate _vanillaMove;

        private static object _cachedFightOwner;
        private static BattleS2CRPC.OnBattleS2CServerDelegate _vanillaBattle;
        private static BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate _vanillaBattleUseCard;

        private static object _cachedActionOwner;
        private static UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate _vanillaUpdateHeroAttr;

        private static object _cachedLandOwner;
        private static PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate _vanillaPveShopBuy;

        private static object _cachedCardOwner;
        private static UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate _vanillaUseEffectCard;

        public static bool IsVanillaGameDelegate(Delegate d)
        {
            if (d == null || d.Method == null || d.Method.DeclaringType == null) return false;
            return ReferenceEquals(d.Method.DeclaringType.Assembly, typeof(GameLogicManager).Assembly);
        }

        private static Delegate TryBind(Type delegateType, object owner, MethodInfo mi, string tag)
        {
            if (owner == null || mi == null) return null;
            try
            {
                return Delegate.CreateDelegate(delegateType, owner, mi, false);
            }
            catch (Exception e)
            {
                PveLog.W("[rpc-bind] CreateDelegate fallback for " + tag + ": " + e.GetType().Name + " " + e.Message);
                return null;
            }
        }

        private static UniTask InvokeReflected(object owner, MethodInfo mi, object model, int errId, bool isDispatch, string tag)
        {
            if (owner == null || mi == null) return UniTask.CompletedTask;
            try
            {
                object res = mi.Invoke(owner, new object[] { model, errId, isDispatch });
                if (res is UniTask ut) return ut;
            }
            catch (Exception e)
            {
                PveLog.W("[rpc-bind] InvokeReflected EX " + tag + ": " + e.GetType().Name + " " + e.Message);
            }
            return UniTask.CompletedTask;
        }

        public static ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate ResolveVanillaThrowDice()
        {
            BattleLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.battle : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedBattleOwner, owner))
            {
                _cachedBattleOwner = owner;
                _vanillaThrowDice = null;
                _vanillaMove = null;
            }
            if (_vanillaThrowDice == null)
            {
                _vanillaThrowDice = TryBind(
                    typeof(ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate),
                    owner, MiThrowDice, "ThrowDiceS2C") as ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate;
                if (_vanillaThrowDice == null && MiThrowDice != null)
                {
                    BattleLogic captured = owner;
                    _vanillaThrowDice = (m, e, d) => InvokeReflected(captured, MiThrowDice, m, e, d, "ThrowDiceS2C");
                }
            }
            return _vanillaThrowDice;
        }

        public static MoveS2CRPC.OnMoveS2CServerDelegate ResolveVanillaMove()
        {
            BattleLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.battle : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedBattleOwner, owner))
            {
                _cachedBattleOwner = owner;
                _vanillaThrowDice = null;
                _vanillaMove = null;
            }
            if (_vanillaMove == null)
            {
                _vanillaMove = TryBind(
                    typeof(MoveS2CRPC.OnMoveS2CServerDelegate),
                    owner, MiMove, "MoveS2C") as MoveS2CRPC.OnMoveS2CServerDelegate;
                if (_vanillaMove == null && MiMove != null)
                {
                    BattleLogic captured = owner;
                    _vanillaMove = (m, e, d) => InvokeReflected(captured, MiMove, m, e, d, "MoveS2C");
                }
            }
            return _vanillaMove;
        }

        public static BattleS2CRPC.OnBattleS2CServerDelegate ResolveVanillaBattle()
        {
            FightLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.fight : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedFightOwner, owner))
            {
                _cachedFightOwner = owner;
                _vanillaBattle = null;
                _vanillaBattleUseCard = null;
            }
            if (_vanillaBattle == null)
            {
                _vanillaBattle = TryBind(
                    typeof(BattleS2CRPC.OnBattleS2CServerDelegate),
                    owner, MiBattle, "BattleS2C") as BattleS2CRPC.OnBattleS2CServerDelegate;
                if (_vanillaBattle == null && MiBattle != null)
                {
                    FightLogic captured = owner;
                    _vanillaBattle = (m, e, d) => InvokeReflected(captured, MiBattle, m, e, d, "BattleS2C");
                }
            }
            return _vanillaBattle;
        }

        public static BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate ResolveVanillaBattleUseCard()
        {
            FightLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.fight : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedFightOwner, owner))
            {
                _cachedFightOwner = owner;
                _vanillaBattle = null;
                _vanillaBattleUseCard = null;
            }
            if (_vanillaBattleUseCard == null)
            {
                _vanillaBattleUseCard = TryBind(
                    typeof(BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate),
                    owner, MiBattleUseCard, "BattleUseCardS2C") as BattleUseCardS2CRPC.OnBattleUseCardS2CServerDelegate;
                if (_vanillaBattleUseCard == null && MiBattleUseCard != null)
                {
                    FightLogic captured = owner;
                    _vanillaBattleUseCard = (m, e, d) => InvokeReflected(captured, MiBattleUseCard, m, e, d, "BattleUseCardS2C");
                }
            }
            return _vanillaBattleUseCard;
        }

        public static UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate ResolveVanillaUpdateHeroAttr()
        {
            ActionLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.action : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedActionOwner, owner))
            {
                _cachedActionOwner = owner;
                _vanillaUpdateHeroAttr = null;
            }
            if (_vanillaUpdateHeroAttr == null)
            {
                _vanillaUpdateHeroAttr = TryBind(
                    typeof(UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate),
                    owner, MiUpdateHeroAttr, "UpdateHeroAttrS2C") as UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate;
                if (_vanillaUpdateHeroAttr == null && MiUpdateHeroAttr != null)
                {
                    ActionLogic captured = owner;
                    _vanillaUpdateHeroAttr = (m, e, d) => InvokeReflected(captured, MiUpdateHeroAttr, m, e, d, "UpdateHeroAttrS2C");
                }
            }
            return _vanillaUpdateHeroAttr;
        }

        public static PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate ResolveVanillaPveShopBuy()
        {
            LandLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.land : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedLandOwner, owner))
            {
                _cachedLandOwner = owner;
                _vanillaPveShopBuy = null;
            }
            if (_vanillaPveShopBuy == null)
            {
                _vanillaPveShopBuy = TryBind(
                    typeof(PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate),
                    owner, MiPveShopBuy, "PVEShopBuyS2C") as PVEShopBuyS2CRPC.OnPVEShopBuyS2CServerDelegate;
                if (_vanillaPveShopBuy == null && MiPveShopBuy != null)
                {
                    LandLogic captured = owner;
                    _vanillaPveShopBuy = (m, e, d) => InvokeReflected(captured, MiPveShopBuy, m, e, d, "PVEShopBuyS2C");
                }
            }
            return _vanillaPveShopBuy;
        }

        public static UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate ResolveVanillaUseEffectCard()
        {
            CardLogic owner = SimpleSingletonProvider<GameLogicManager>.hasInstance
                ? SimpleSingletonProvider<GameLogicManager>.inst.card : null;
            if (owner == null) return null;
            if (!ReferenceEquals(_cachedCardOwner, owner))
            {
                _cachedCardOwner = owner;
                _vanillaUseEffectCard = null;
            }
            if (_vanillaUseEffectCard == null)
            {
                _vanillaUseEffectCard = TryBind(
                    typeof(UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate),
                    owner, MiUseEffectCard, "UseEffectCardS2C") as UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate;
                if (_vanillaUseEffectCard == null && MiUseEffectCard != null)
                {
                    CardLogic captured = owner;
                    _vanillaUseEffectCard = (m, e, d) => InvokeReflected(captured, MiUseEffectCard, m, e, d, "UseEffectCardS2C");
                }
            }
            return _vanillaUseEffectCard;
        }

        public static UniTask InvokeVanillaThrowDice(ThrowDiceS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaThrowDice();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaMove(MoveS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaMove();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaBattle(BattleS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaBattle();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaBattleUseCard(BattleUseCardS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaBattleUseCard();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaUpdateHeroAttr(UpdateHeroAttrS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaUpdateHeroAttr();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaPveShopBuy(PVEShopBuyS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaPveShopBuy();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }

        public static UniTask InvokeVanillaUseEffectCard(UseEffectCardS2C model, int errId, bool isDispatch)
        {
            var fn = ResolveVanillaUseEffectCard();
            return fn != null ? fn(model, errId, isDispatch) : UniTask.CompletedTask;
        }
    }
}
