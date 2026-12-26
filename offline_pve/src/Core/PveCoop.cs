using System;
using System.Collections.Generic;
using System.Reflection;
using Core;
using Core.Net;
using Core.Tutorial;
using Core.Tutorial.Tools;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    // ------------------------------------------------------------------
    // Four-seat local co-op session (A1).
    //
    // One real account, four heroes, four Room.Players. P1 uses the account player id,
    // P2-P4 use locally synthesised ids (never written back to the account). Only one
    // seat is "self" at any time; the account object is replaced with an IAccount wrapper
    // whose IsSelf/GetPlayerInfo follow the current seat (reflection on the private
    // AccountLogic.accountData field, no new IL in the original DLL).
    // ------------------------------------------------------------------
    public class PveSeat
    {
        public int Index;
        public long PlayerId;
        public int HeroId;
        public int SkinId;
        public bool Picked;

        public override string ToString()
        {
            return "P" + (Index + 1) + "(pid=" + PlayerId + " hero=" + HeroId + " skin=" + SkinId
                + (Picked ? " picked" : " empty") + ")";
        }
    }

    public static class PveCoop
    {
        public const int SeatCount = 4;

        public static bool Active;
        public static readonly List<PveSeat> Seats = new List<PveSeat>();

        public static int ActiveSeat = -1;
        public static long ActivePlayerId;

        private static IAccount _originalAccount;
        private static FieldInfo _accountField;
        private static bool _accountInstalled;

        public static bool AccountInstalled { get { return _accountInstalled; } }
        public static bool HandCardRebindAvailable { get { return _handCardFieldFound; } }

        private static bool _handCardFieldFound;

        public static void ResetSession()
        {
            Active = false;
            Seats.Clear();
            ActiveSeat = -1;
            ActivePlayerId = 0;
            PveLog.W("[coop] session reset");
        }

        public static void Begin(List<PveSeat> seats)
        {
            Seats.Clear();
            Seats.AddRange(seats);
            Active = true;
            ActiveSeat = -1;
            ActivePlayerId = 0;
            PveLog.W("[coop] begin four-seat session: " + DescribeSeats());
        }

        public static string DescribeSeats()
        {
            List<string> s = new List<string>();
            for (int i = 0; i < Seats.Count; i++) s.Add(Seats[i].ToString());
            return string.Join(" | ", s);
        }

        public static PveSeat SeatOf(long pid)
        {
            for (int i = 0; i < Seats.Count; i++) if (Seats[i].PlayerId == pid) return Seats[i];
            return null;
        }

        public static PveSeat SeatAt(int index)
        {
            return index >= 0 && index < Seats.Count ? Seats[index] : null;
        }

        public static bool IsSeatPlayer(long pid)
        {
            return SeatOf(pid) != null;
        }

        public static bool HeroUsed(int heroId, int exceptSeat)
        {
            for (int i = 0; i < Seats.Count; i++)
            {
                if (i == exceptSeat) continue;
                if (Seats[i].Picked && Seats[i].HeroId == heroId) return true;
            }
            return false;
        }

        public static int PlaceholderHeroId(int seatIndex)
        {
            // A valid owned hero for the current (not yet picked) seat's room player.
            // Only visual/room data; the real pick is stored in the seat later.
            try
            {
                List<HeroCardData> cards = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetHeroCards(true);
                for (int i = 0; i < cards.Count; i++)
                {
                    HeroCardData c = cards[i];
                    if (c == null || c.InfoConfig == null) continue;
                    if (!c.IsHas || c.heroStatus == HeroStatus.None) continue;
                    if (HeroUsed(c.HeroId, seatIndex)) continue;
                    return c.HeroId;
                }
                for (int i = 0; i < cards.Count; i++)
                {
                    HeroCardData c = cards[i];
                    if (c != null && c.InfoConfig != null && c.IsHas && c.heroStatus != HeroStatus.None)
                        return c.HeroId;
                }
            }
            catch (Exception e) { PveLog.W("[coop] placeholder hero read EX " + e.Message); }
            return 0;
        }

        public static int AccountLevel()
        {
            try
            {
                if (_originalAccount != null)
                {
                    Player pi = _originalAccount.GetPlayerInfo();
                    if (pi != null && pi.Level > 0) return pi.Level;
                }
                Player p = SimpleSingletonProvider<GameLogicManager>.inst.account.GetPlayerInfo();
                if (p != null && p.Level > 0) return p.Level;
            }
            catch { }
            return 1;
        }

        public static string SeatNick(int seatIndex)
        {
            string nick = "P" + (seatIndex + 1);
            try
            {
                string account = SimpleSingletonProvider<GameLogicManager>.inst.account.GetName();
                if (!string.IsNullOrEmpty(account)) nick = account + " P" + (seatIndex + 1);
            }
            catch { }
            return nick;
        }

        // 82016 official monster action order (R6/R7 replay): ascending ActionWeight.
        // 1001/1024 were never observed -> 0 (last, stable order), never invented.
        public static int MonsterWeight(int monsterId)
        {
            switch (monsterId)
            {
                case 1070: return 10;
                case 1076: return 20;
                case 1022: return 20;
                case 1068: return 30;
                case 1069: return 40;
                case 1023: return 50;
                case 1067: return 60;
                default: return 0;
            }
        }

        // ---------------- dynamic self ----------------

        public static bool InstallAccount()
        {
            if (_accountInstalled) return true;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.account == null)
                {
                    PveLog.W("[coop] ERROR InstallAccount: GameLogicManager/AccountLogic missing");
                    return false;
                }
                if (_accountField == null)
                    _accountField = typeof(AccountLogic).GetField("accountData", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_accountField == null)
                {
                    PveLog.W("[coop] ERROR AccountLogic.accountData (private) not found: dynamic self unavailable");
                    return false;
                }
                IAccount cur = _accountField.GetValue(glm.account) as IAccount;
                if (cur == null)
                {
                    PveLog.W("[coop] ERROR AccountLogic.accountData is null");
                    return false;
                }
                if (cur is PveCoopAccount)
                {
                    _originalAccount = PveCoopAccount.Original;
                }
                else
                {
                    _originalAccount = cur;
                }
                if (_originalAccount == null)
                {
                    PveLog.W("[coop] ERROR canonical account not resolvable");
                    return false;
                }
                PveCoopAccount wrapper = new PveCoopAccount(_originalAccount);
                _accountField.SetValue(glm.account, wrapper);
                _accountInstalled = true;
                PveLog.W("[coop] accountData <- PveCoopAccount (only the active seat is self); canonical="
                    + _originalAccount.GetType().Name);
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[coop] ERROR accountData reflection failed " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        // True while AccountLogic.accountData is still our wrapper. A later official
        // InitFromServer/login would replace it and silently break dynamic self.
        public static bool VerifyInstalled()
        {
            if (!_accountInstalled || _accountField == null) return false;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.account == null) return false;
                return _accountField.GetValue(glm.account) is PveCoopAccount;
            }
            catch { return false; }
        }

        public static bool VerifyLoopInstalled()
        {
            try
            {
                GamePlayManager gpm = TutorialGame.GetSystem<GamePlayManager>();
                return gpm != null && gpm.GameLoop is PveCoopTurnLoop;
            }
            catch { return false; }
        }

        public static void RestoreAccount()
        {
            if (!_accountInstalled) return;
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm != null && glm.account != null && _accountField != null && _originalAccount != null)
                {
                    _accountField.SetValue(glm.account, _originalAccount);
                    PveLog.W("[coop] accountData restored to the canonical account");
                }
            }
            catch (Exception e) { PveLog.W("[coop] account restore EX " + e.Message); }
            _accountInstalled = false;
            Active = false;
            ActiveSeat = -1;
            ActivePlayerId = 0;
        }

        public static Player ResolveActivePlayer()
        {
            if (ActivePlayerId == 0) return null;
            try
            {
                RoomLogic rl = SimpleSingletonProvider<GameLogicManager>.inst.room;
                RoomInfo ri = rl != null ? rl.curRoomInfo : null;
                if (ri != null)
                {
                    RoomPlayer rp = ri.GetPlayerById(ActivePlayerId);
                    if (rp != null && rp.serverPlayer != null) return rp.serverPlayer;
                }
            }
            catch { }
            return null;
        }

        public static bool SetActiveSeat(int index, string reason)
        {
            PveSeat s = SeatAt(index);
            if (s == null) return false;
            ActiveSeat = index;
            ActivePlayerId = s.PlayerId;
            PveLog.W("[coop] focus seat=P" + (index + 1) + " pid=" + s.PlayerId + " hero=" + s.HeroId
                + " reason=" + reason);
            return RebindHandCard(s.PlayerId, reason);
        }

        public static bool SetActivePlayer(long pid, string reason)
        {
            PveSeat seat = SeatOf(pid);
            ActiveSeat = seat != null ? seat.Index : -1;
            ActivePlayerId = pid;
            PveLog.W("[coop] focus pid=" + pid + (seat != null ? " seat=P" + (seat.Index + 1) : "")
                + " reason=" + reason);
            return RebindHandCard(pid, reason);
        }

        public static void ClearFocus()
        {
            ActiveSeat = -1;
            ActivePlayerId = 0;
        }

        // ---------------- HandCardPanel._SelfPlayer rebind ----------------

        private static FieldInfo _handCardSelfField;
        private static MethodInfo _removeSelfListener;
        private static MethodInfo _addSelfListener;
        private static MethodInfo _updateCardList;
        private static MethodInfo _refreshCardInfo;
        private static bool _rebindErrorLogged;

        public static bool ProbeHandCard()
        {
            try
            {
                Type t = typeof(HandCardPanel);
                if (_handCardSelfField == null)
                    _handCardSelfField = t.GetField("_SelfPlayer", BindingFlags.NonPublic | BindingFlags.Instance);
                _handCardFieldFound = _handCardSelfField != null;
                PveLog.W("[coop] HandCardPanel._SelfPlayer probe=" + (_handCardFieldFound ? "ok" : "MISSING")
                    + " type=" + (_handCardSelfField != null ? _handCardSelfField.FieldType.Name : "-"));
                return _handCardFieldFound;
            }
            catch (Exception e)
            {
                PveLog.W("[coop] handcard probe EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        public static bool RebindHandCard(long pid, string reason)
        {
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                HandCardPanel panel = glm != null && glm.battle != null ? glm.battle.handCard : null;
                if (panel == null)
                {
                    PveLog.W("[coop] handcard panel not open yet (" + reason + ")");
                    return false;
                }
                BattlePlayerData np = PveData.PD(pid);
                if (np == null)
                {
                    PveLog.W("[coop] no BattlePlayerData for pid=" + pid + " (handcard rebind skipped)");
                    return false;
                }
                Type t = typeof(HandCardPanel);
                if (_handCardSelfField == null)
                {
                    _handCardSelfField = t.GetField("_SelfPlayer", BindingFlags.NonPublic | BindingFlags.Instance);
                    _handCardFieldFound = _handCardSelfField != null;
                }
                if (_handCardSelfField == null)
                {
                    if (!_rebindErrorLogged)
                    {
                        _rebindErrorLogged = true;
                        PveLog.W("[coop] ERROR HandCardPanel._SelfPlayer not found: hand cards cannot follow the active seat");
                    }
                    return false;
                }
                if (_removeSelfListener == null)
                    _removeSelfListener = t.GetMethod("RemoveSelfPlayerListener", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_addSelfListener == null)
                    _addSelfListener = t.GetMethod("AddSelfPlayerListener", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_updateCardList == null)
                    _updateCardList = t.GetMethod("UpdateCardList", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_refreshCardInfo == null) _refreshCardInfo = FindRefreshCardInfo(t);

                BattlePlayerData old = _handCardSelfField.GetValue(panel) as BattlePlayerData;
                if (_removeSelfListener != null)
                {
                    try { _removeSelfListener.Invoke(panel, null); }
                    catch (Exception e) { PveLog.W("[coop] RemoveSelfPlayerListener EX " + e.Message); }
                }
                _handCardSelfField.SetValue(panel, np);
                if (_addSelfListener != null)
                {
                    try { _addSelfListener.Invoke(panel, null); }
                    catch (Exception e) { PveLog.W("[coop] AddSelfPlayerListener EX " + e.Message); }
                }
                if (_updateCardList != null)
                {
                    try { _updateCardList.Invoke(panel, null); }
                    catch (Exception e) { PveLog.W("[coop] UpdateCardList EX " + e.Message); }
                }
                if (_refreshCardInfo != null)
                {
                    try { _refreshCardInfo.Invoke(panel, new object[] { 0 }); }
                    catch (Exception e) { PveLog.W("[coop] RefreshCardInfo EX " + e.Message); }
                }
                PveLog.W("[coop] handcard rebound pid " + (old != null ? old.player.Id : 0L) + " -> " + pid
                    + " reason=" + reason);
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[coop] handcard rebind EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        private static MethodInfo FindRefreshCardInfo(Type t)
        {
            MethodInfo[] ms = t.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < ms.Length; i++)
            {
                if (ms[i].Name != "RefreshCardInfo") continue;
                ParameterInfo[] ps = ms[i].GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(int)) return ms[i];
            }
            return null;
        }
    }

    // IAccount wrapper: explicit interface re-implementation makes IsSelf/GetPlayerInfo
    // follow the currently operated seat while everything else delegates to the real
    // account. Inherits AccountBase<ulong> so AccountLogic.GetAccountId() still works.
    public class PveCoopAccount : AccountBase<ulong>, IAccount
    {
        public static IAccount Original;

        private readonly IAccount _orig;

        public PveCoopAccount(IAccount orig)
        {
            _orig = orig;
            Original = orig;
            try
            {
                AccountBase<ulong> ab = orig as AccountBase<ulong>;
                if (ab != null) AccountID = ab.AccountID;
                AccountInfo ai = orig.GetAccountInfo();
                Player pi = orig.GetPlayerInfo();
                if (ai != null && pi != null) Login(ai, pi);
            }
            catch (Exception e) { PveLog.W("[coop] account wrapper init EX " + e.Message); }
        }

        bool IAccount.IsSelf(long playerId)
        {
            if (PveCoop.Active) return playerId == PveCoop.ActivePlayerId;
            return _orig.IsSelf(playerId);
        }

        Player IAccount.GetPlayerInfo()
        {
            if (PveCoop.Active)
            {
                Player p = PveCoop.ResolveActivePlayer();
                if (p != null) return p;
            }
            return _orig.GetPlayerInfo();
        }

        string IAccount.GetAccountName() { return _orig.GetAccountName(); }
        AccountInfo IAccount.GetAccountInfo() { return _orig.GetAccountInfo(); }
        void IAccount.UpdateLevel(int level, int exp) { _orig.UpdateLevel(level, exp); }
        void IAccount.SetAccountName(string name) { _orig.SetAccountName(name); }
        void IAccount.Login(AccountInfo accountInfo, Player playerInfo) { _orig.Login(accountInfo, playerInfo); }
    }

    // ------------------------------------------------------------------
    // Four-seat turn loop: copies DefaultGameLoop, but switches the local self to the
    // hero whose turn starts, sorts heroes by ChangeSlot and monsters by ActionWeight.
    // Every manual state (idle/throw/move/fight/shop) then sees IsSelf == true.
    // ------------------------------------------------------------------
    public class PveCoopTurnLoop : IGameLoop
    {
        private GamePlayManager _gamePlayManager;

        public PveCoopTurnLoop(GamePlayManager gamePlayManager)
        {
            _gamePlayManager = gamePlayManager;
        }

        public async UniTask<bool> Execute()
        {
            List<BattlePlayerData> ordered = BuildOrder();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (_gamePlayManager.CancellationTokenSource.IsCancellationRequested) return false;
                BattlePlayerData player = ordered[i];
                try { PveSummons.OnTurnStart(player.player.Id); }
                catch (Exception e) { PveLog.W("[coop] summon turn-start EX " + e.Message); }
                if (player.characterType == CharacterType.Hero && PveCoop.Active)
                {
                    // Focus must be set before PlayerStartAction because that dispatches
                    // ActionStartNotifyS2C (camera / "your turn" tip keyed on IsSelf).
                    PveCoop.SetActivePlayer(player.player.Id, "turn start");
                }
                if (await DoPlayerStartAction(player))
                {
                    SeedFairDiceIfNeeded(player);
                    await DoPlayerAction(player);
                    await DoMoving(player);
                    await DoStopEffect(player);
                    // 13012 仙酿 / 疾行地块: run extra movements after stop effect.
                    int extra = PveSummons.ConsumeExtraMoves(player.player.Id);
                    int extraGuard = 0;
                    while (extra > 0 && extraGuard++ < 4)
                    {
                        extra--;
                        SeedFairDiceIfNeeded(player);
                        await TutorialGame.GetSystem<TutorialPlayerActionFSM>()
                            .StartAction(PlayerActionType.ThrowDice, player.player.Id);
                        await DoMoving(player);
                        await DoStopEffect(player);
                        extra += PveSummons.ConsumeExtraMoves(player.player.Id);
                    }
                    await DoPlayerStopAction(player);
                    if (_gamePlayManager.CancellationTokenSource.IsCancellationRequested) return false;
                }
                else if (player.characterType == CharacterType.Hero)
                {
                    PveLog.W("[coop] hero pid=" + player.player.Id
                        + " HP was 0 at turn start: tutorial revived it to full and the turn is skipped");
                }
            }
            return true;
        }

        public void Dispose()
        {
            _gamePlayManager = null;
        }

        // Vanilla TutorialBoardGameManager.GenerateDicePoint rolls 6..10 whenever IsSelf
        // is true unless SpecifyDicePoint != 0. In authentic Practice mode (!TutorialBoost),
        // pre-seed an unbiased 1d6 (remote dice cards played during Idle still overwrite it).
        private static void SeedFairDiceIfNeeded(BattlePlayerData player)
        {
            try
            {
                if (player == null || player.characterType != CharacterType.Hero) return;
                if (PveManager.Current == null || PveManager.Current.PveConfig == null || PveManager.Current.PveConfig.TutorialBoost) return;
                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                if (gm != null && gm.SpecifyDicePoint == 0)
                {
                    gm.SpecifyDicePoint = UnityEngine.Random.Range(1, 7);
                }
            }
            catch { }
        }

        private List<BattlePlayerData> BuildOrder()
        {
            List<BattlePlayerData> all = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            List<BattlePlayerData> heroes = new List<BattlePlayerData>();
            List<BattlePlayerData> monsters = new List<BattlePlayerData>();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] == null) continue;
                if (all[i].characterType == CharacterType.Hero) heroes.Add(all[i]);
                else monsters.Add(all[i]);
            }
            heroes.Sort(delegate (BattlePlayerData a, BattlePlayerData b)
            {
                int c = a.player.ChangeSlot.CompareTo(b.player.ChangeSlot);
                if (c != 0) return c;
                return a.player.Slot.CompareTo(b.player.Slot);
            });
            // Stable sort for monsters: ascending ActionWeight, unknown (0) at the end.
            List<KeyValuePair<int, BattlePlayerData>> keyed = new List<KeyValuePair<int, BattlePlayerData>>();
            for (int i = 0; i < monsters.Count; i++)
            {
                int w = monsters[i].player != null && monsters[i].player.Hero != null
                    ? monsters[i].player.Hero.ActionWeight : 0;
                keyed.Add(new KeyValuePair<int, BattlePlayerData>(w, monsters[i]));
            }
            keyed.Sort(delegate (KeyValuePair<int, BattlePlayerData> a, KeyValuePair<int, BattlePlayerData> b)
            {
                int wa = a.Key > 0 ? a.Key : int.MaxValue;
                int wb = b.Key > 0 ? b.Key : int.MaxValue;
                if (wa != wb) return wa.CompareTo(wb);
                return monsters.IndexOf(a.Value).CompareTo(monsters.IndexOf(b.Value));
            });
            List<BattlePlayerData> ordered = new List<BattlePlayerData>();
            ordered.AddRange(heroes);
            for (int i = 0; i < keyed.Count; i++) ordered.Add(keyed[i].Value);
            List<string> names = new List<string>();
            for (int i = 0; i < ordered.Count; i++)
                names.Add((ordered[i].characterType == CharacterType.Hero ? "H" : "M")
                    + ordered[i].player.Hero.HeroId + "#" + ordered[i].player.Id);
            PveLog.W("[coop] turn order = " + string.Join(" > ", names));
            return ordered;
        }

        private async UniTask<bool> DoPlayerStartAction(BattlePlayerData player)
        {
            if (player.characterType == CharacterType.Monster)
            {
                int id = player.player.characterConfig.Id;
                TutorialBaseMonster monsterById = TutorialGame.GetSystem<TutorialBoardManager>().characterManager.GetMonsterById(id);
                if (monsterById != null && !monsterById.ActionStatus())
                {
                    return false;
                }
            }
            bool result = await TutorialGame.GetSystem<TutorialBoardManager>().characterManager.PlayerStartAction(player);
            if (PveCoop.Active && player.characterType == CharacterType.Hero)
                await PveRelics.RestoreBuffsFor(player.player.Id, "turn start");
            await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.ActionStart(player.player.Id);
            return result;
        }

        private async UniTask DoPlayerAction(BattlePlayerData player)
        {
            if (!_gamePlayManager.CancellationTokenSource.IsCancellationRequested)
            {
                await TutorialGame.GetSystem<TutorialPlayerActionFSM>().StartAction(PlayerActionType.Idle, player.player.Id);
            }
        }

        private async UniTask DoMoving(BattlePlayerData player)
        {
            if (!_gamePlayManager.CancellationTokenSource.IsCancellationRequested && player.Property.HP.Value > 0)
            {
                await TutorialGame.GetSystem<TutorialPlayerActionFSM>().StartAction(PlayerActionType.Moving, player.player.Id);
            }
        }

        private async UniTask DoStopEffect(BattlePlayerData player)
        {
            if (!_gamePlayManager.CancellationTokenSource.IsCancellationRequested
                && player.characterType != CharacterType.Monster && player.Property.HP.Value > 0)
            {
                await TutorialGame.GetSystem<TutorialBoardManager>().characterManager.PlayStopHandler(player);
            }
        }

        private async UniTask DoPlayerStopAction(BattlePlayerData player)
        {
            if (!_gamePlayManager.CancellationTokenSource.IsCancellationRequested
                && player.characterType != CharacterType.Monster)
            {
                await TutorialGame.GetSystem<TutorialBoardManager>().buffManager.ActionEnd(player.player.Id);
            }
        }
    }

    // ------------------------------------------------------------------
    // Round-start mission: runs before the loop (TutorialBoardGameManager.RoundStart
    // awaits missionManager.OnRoundStart). Owns progress/events/rewards/1004/reveal.
    // ------------------------------------------------------------------
    public class PveCoopRoundMission : BaseMapMission
    {
        public const int MissionKey = 820165;

        public override async UniTask TryActiveMapMission()
        {
            if (!PveCoop.Active) return;
            if (PveManager.Current == null) return;
            await PveManager.Current.CoopRoundStart();
        }
    }

    // ------------------------------------------------------------------
    // Reflection / RPC installs that do not need new IL in the original DLL.
    // ------------------------------------------------------------------
    public static class PveCoopInstall
    {
        private static bool _loopInstalled;
        private static bool _runtimeInstalled;

        private static Core.Net.BattleS2CRPC.OnBattleS2CServerDelegate _origBattle;
        private static Core.Net.MoveS2CRPC.OnMoveS2CServerDelegate _origMove;
        private static Core.Net.ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate _origThrow;
        private static PVEShopBuyC2SRPC _origShopBuy;
        [ThreadStatic] private static int _reentryBattle;
        [ThreadStatic] private static int _reentryMove;
        [ThreadStatic] private static int _reentryThrow;
        // PK packet state machine for 50099 (own challenge ended, including the fatal one):
        // an initiating battle starts with IsEnd=false/FightBack=false, its resolution with
        // IsEnd=true; a counter battle starts with IsEnd=false/FightBack=true and must NOT
        // count as "own challenge" for the counter-attacker.
        private static bool _pkCounterBattle;
        private static Action<HeroHpChangeS2C, bool> _hpListener;
        private static bool _hpInstalled;
        private static readonly HashSet<long> _deadMark = new HashSet<long>();

        public static bool LoopInstalled { get { return _loopInstalled; } }

        // True while the current BattleS2C sequence is the counter battle. Used by
        // PveSummons.OnBattlePre so a counter charge is never spent to chain another
        // counter in the same exchange.
        public static bool InCounterBattle { get { return _pkCounterBattle; } }

        public static bool InstallLoop()
        {
            if (_loopInstalled) return true;
            try
            {
                GamePlayManager gpm = TutorialGame.GetSystem<GamePlayManager>();
                if (gpm == null)
                {
                    PveLog.W("[coop] ERROR GamePlayManager missing, cannot install turn loop");
                    return false;
                }
                if (gpm.GameLoop is PveCoopTurnLoop)
                {
                    _loopInstalled = true;
                    return true;
                }
                PropertyInfo prop = typeof(GamePlayManager).GetProperty("GameLoop",
                    BindingFlags.Public | BindingFlags.Instance);
                if (prop == null)
                {
                    PveLog.W("[coop] ERROR GamePlayManager.GameLoop property not found");
                    return false;
                }
                MethodInfo setter = prop.GetSetMethod(true);
                if (setter == null)
                {
                    PveLog.W("[coop] ERROR GamePlayManager.GameLoop has no setter (private included)");
                    return false;
                }
                setter.Invoke(gpm, new object[] { new PveCoopTurnLoop(gpm) });
                _loopInstalled = true;
                PveLog.W("[coop] GamePlayManager.GameLoop <- PveCoopTurnLoop (heroes by ChangeSlot, monsters by ActionWeight)");
                return true;
            }
            catch (Exception e)
            {
                PveLog.W("[coop] ERROR GameLoop reflection failed " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        // Wraps the current PK callback so BattleRole.Cost/MaxCost become 3 + hero star
        // (current TutorialLogic.CreateBattleRole hardcodes 3; PveBattle is not touched).
        // Always binds directly to the canonical AstralParty.Runtime GameLogic.* handler
        // via PveRpcSafeBind so polling outer wrappers in XingShu.Runtime (MonsterTargetRuntime,
        // MatchProtocolObserver) can never close a 2-wrapper ping-pong recursion cycle.
        public static bool InstallRuntime()
        {
            if (_runtimeInstalled) return true;
            bool ok = true;
            _deadMark.Clear();
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && rpc.BattleS2C != null)
                {
                    _origBattle = PveRpcSafeBind.ResolveVanillaBattle();
                    if (_origBattle != null)
                    {
                        rpc.BattleS2C.OnBattleS2CServerCallBackAsync = WrappedBattle;
                        PveLog.W("[coop] BattleS2C callback wrapped (cycle-proof vanilla bind; battle points = 3 + star)");
                    }
                    else
                    {
                        PveLog.W("[coop] WARN vanilla BattleS2C handler unavailable; battle points not applied");
                        ok = false;
                    }
                }
                if (rpc != null && rpc.MoveS2C != null)
                {
                    _origMove = PveRpcSafeBind.ResolveVanillaMove();
                    if (_origMove != null)
                    {
                        rpc.MoveS2C.OnMoveS2CServerCallBackAsync = WrappedMove;
                        PveLog.W("[coop] MoveS2C callback wrapped (cycle-proof vanilla bind; Monster-tile landing spawn)");
                    }
                    else
                    {
                        PveLog.W("[coop] WARN vanilla MoveS2C handler unavailable; Monster-tile landing spawn disabled");
                        ok = false;
                    }
                }
                if (rpc != null && rpc.ThrowDiceS2C != null)
                {
                    _origThrow = PveRpcSafeBind.ResolveVanillaThrowDice();
                    if (_origThrow != null)
                    {
                        rpc.ThrowDiceS2C.OnThrowDiceS2CServerCallBackAsync = WrappedThrowDice;
                        PveLog.W("[coop] ThrowDiceS2C callback wrapped (cycle-proof vanilla bind; 50097/50098 move bonus -> MovePoint)");
                    }
                    else
                    {
                        PveLog.W("[coop] WARN vanilla ThrowDiceS2C handler unavailable; chip move bonus not applied");
                        ok = false;
                    }
                }
                if (rpc != null && rpc.PVEShopBuyC2S != null && !(rpc.PVEShopBuyC2S is PveLocalPveShopBuyRPC))
                {
                    _origShopBuy = rpc.PVEShopBuyC2S;
                    rpc.PVEShopBuyC2S = new PveLocalPveShopBuyRPC(_origShopBuy);
                    PveLog.W("[coop] PVEShopBuyC2S RPC wrapped (50093/50098 transfer hook; assist path stays local)");
                }
                PveChipHooks.Install();
                if (!_hpInstalled)
                {
                    _hpListener = OnHeroHpChanged;
                    SimpleSingletonProvider<GameLogicManager>.inst.battle.signal.playerHpChange.AddListener(_hpListener);
                    _hpInstalled = true;
                    PveLog.W("[coop] hero HP listener installed (death advances GameProgress)");
                }
                _runtimeInstalled = true;
            }
            catch (Exception e)
            {
                PveLog.W("[coop] runtime install EX " + e.GetType().Name + " " + e.Message);
                ok = false;
            }
            return ok;
        }

        public static void UninstallRuntime()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null)
                {
                    // Only restore RPC slot when our wrapper is still the outermost handler;
                    // if an outer XingShu.Runtime hook sits on top of us, leaving our now-inactive
                    // wrapper as a transparent pass-through to vanilla keeps both chains healthy.
                    if (rpc.BattleS2C != null && rpc.BattleS2C.OnBattleS2CServerCallBackAsync == (Core.Net.BattleS2CRPC.OnBattleS2CServerDelegate)WrappedBattle)
                        rpc.BattleS2C.OnBattleS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaBattle() ?? _origBattle;
                    if (rpc.MoveS2C != null && rpc.MoveS2C.OnMoveS2CServerCallBackAsync == (Core.Net.MoveS2CRPC.OnMoveS2CServerDelegate)WrappedMove)
                        rpc.MoveS2C.OnMoveS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaMove() ?? _origMove;
                    if (rpc.ThrowDiceS2C != null && rpc.ThrowDiceS2C.OnThrowDiceS2CServerCallBackAsync == (Core.Net.ThrowDiceS2CRPC.OnThrowDiceS2CServerDelegate)WrappedThrowDice)
                        rpc.ThrowDiceS2C.OnThrowDiceS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaThrowDice() ?? _origThrow;
                    if (rpc.PVEShopBuyC2S is PveLocalPveShopBuyRPC && _origShopBuy != null)
                        rpc.PVEShopBuyC2S = _origShopBuy;
                }
            }
            catch (Exception e) { PveLog.W("[coop] runtime uninstall EX " + e.Message); }
            PveChipHooks.Uninstall();
            try
            {
                if (_hpInstalled && SimpleSingletonProvider<GameLogicManager>.inst != null)
                    SimpleSingletonProvider<GameLogicManager>.inst.battle.signal.playerHpChange.RemoveListener(_hpListener);
            }
            catch { }
            _hpInstalled = false;
            _runtimeInstalled = false;
            _origShopBuy = null;
            _pkCounterBattle = false;
            // TutorialGame is disposed and re-created for every local session, so the new
            // GamePlayManager starts with a DefaultGameLoop: force a fresh re-install.
            _loopInstalled = false;
            _deadMark.Clear();
        }

        private static async UniTask WrappedBattle(BattleS2C model, int errId, bool isDispatch)
        {
            if (!PveCoop.Active || !_runtimeInstalled || _reentryBattle >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaBattle(model, errId, isDispatch);
                return;
            }
            _reentryBattle++;
            try
            {
                try { ApplyBattleCost(model); }
                catch (Exception e) { PveLog.W("[coop] battle cost EX " + e.Message); }
                try { PveRelics.OnBattleResolved(model); }
                catch (Exception e) { PveLog.W("[coop] chip battle hook EX " + e.Message); }
                try { PvePlayerSkills.OnBattleS2C(model); }
                catch (Exception e) { PveLog.W("[coop] hero battle hook EX " + e.Message); }
                try { TrackPkForChips(model); }
                catch (Exception e) { PveLog.W("[coop] pk chip tracking EX " + e.Message); }
                await PveRpcSafeBind.InvokeVanillaBattle(model, errId, isDispatch);
                try { PveSummons.OnBattleResolved(model); }
                catch (Exception e) { PveLog.W("[coop] summon battle hook EX " + e.Message); }
            }
            finally
            {
                _reentryBattle--;
            }
        }

        // 50099 counting hook: the client's own BuffData.OnPkAttackEnd early-returns when the
        // attacker is at HP 0, but official 82016 D3 f39 counts a fatal challenge. The final
        // BattleS2C (IsEnd=true) of the initiating battle is observable regardless of HP, so
        // it is the hook used here. Counter battles are skipped (they are not "self initiated").
        private static void TrackPkForChips(BattleS2C model)
        {
            if (model == null || model.Battle == null || !PveCoop.Active) return;
            BattleRole attacker = model.Battle.Attacker;
            BattleRole defender = model.Battle.Defender;
            if (attacker == null || defender == null) return;
            if (!model.Battle.IsEnd)
            {
                if (model.Battle.FightBack) _pkCounterBattle = true;
                else _pkCounterBattle = false;
                return;
            }
            if (_pkCounterBattle)
            {
                _pkCounterBattle = false;
                try { PvePlayerPassives.OnDodgeOrCounter(attacker.PlayerId, "counter"); }
                catch (Exception e) { PveLog.W("[coop] 12512 counter hook EX " + e.Message); }
                PveLog.W("[coop] PK resolved: counter battle attacker=" + attacker.PlayerId
                    + " -> not counted as an own challenge for 50099");
                return;
            }
            BattlePlayerData pd = PveData.PD(attacker.PlayerId);
            if (pd == null || pd.characterType != CharacterType.Hero) return;
            bool bird = PveRelicLedger.Has(attacker.PlayerId, PveRelics.WhiteBird);
            bool cannon = PveRelicLedger.Has(attacker.PlayerId, PveRelics.RailCannon);
            // 30612 / 12012 apply to every own challenge, independent of chips.
            try { PvePlayerPassives.OnOwnChallengeEnd(attacker.PlayerId, defender.PlayerId); }
            catch (Exception e) { PveLog.W("[coop] own-challenge passive EX " + e.Message); }
            if (!bird && !cannon) return;
            PveRelics.OnOwnChallengeEnd(attacker.PlayerId, defender.PlayerId).Forget();
            PveLog.W("[coop] PK resolved: hero " + attacker.PlayerId + " own challenge ended -> "
                + (bird ? "50099 +1 atk " : "") + (cannon ? "50091 post-challenge splash" : ""));
        }

        // Chip move bonus: official data shape is addition_attrs.move_point (50097=1,
        // 50098=2 + 1 per 2 transfers). The local tutorial movement consumes ThrowDiceS2C
        // .MovePoint, so the bonus is added there, once per throw (not a stale AddBunsPoint
        // that could leak into the next round). Death does not matter: the ledger holds it.
        private static async UniTask WrappedThrowDice(ThrowDiceS2C model, int errId, bool isDispatch)
        {
            if (!PveCoop.Active || !_runtimeInstalled || _reentryThrow >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaThrowDice(model, errId, isDispatch);
                return;
            }
            _reentryThrow++;
            try
            {
                try
                {
                    if (model != null)
                    {
                        int bonus = PveRelics.MoveBonusFor(model.PlayerId);
                        if (bonus != 0)
                        {
                            int old = model.MovePoint;
                            model.MovePoint = old + bonus;
                            PveLog.W("[coop] chip move bonus pid=" + model.PlayerId + " MovePoint " + old
                                + " -> " + model.MovePoint + " (+" + bonus + ": 50097/50098/50004)");
                        }
                        // 11902 无可阻挡: this round's move is 2d6 instead of 1d6.
                        PveSkillExtra.AdjustUnstoppableDice(model);
                        // 12902 魔渊区域: "next move speed -2" is consumed on this throw.
                        int penalty = PveSummons.ConsumeMovePenalty(model.PlayerId);
                        if (penalty > 0)
                        {
                            int oldPoint = model.MovePoint;
                            model.MovePoint = Mathf.Max(0, oldPoint - penalty);
                            try
                            {
                                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                                gm.UpdateMovePoint(Mathf.Max(0, gm.MovePoint - penalty));
                            }
                            catch (Exception e2) { PveLog.W("[coop] region slow movepoint EX " + e2.Message); }
                            PveLog.W("[coop] region slow pid=" + model.PlayerId + " MovePoint " + oldPoint
                                + " -> " + model.MovePoint + " (-" + penalty + ": 12902 魔渊区域)");
                        }
                        // 50036 “8面”骰子 sees the FINAL point (after all move bonuses);
                        // 50084/50085/50088 energy hooks run on the same final point.
                        await PveRelics.OnThrowFinal(model.PlayerId, model.MovePoint);
                    }
                }
                catch (Exception e) { PveLog.W("[coop] throw move bonus EX " + e.Message); }
                await PveRpcSafeBind.InvokeVanillaThrowDice(model, errId, isDispatch);
            }
            finally
            {
                _reentryThrow--;
            }
        }

        private static void ApplyBattleCost(BattleS2C model)
        {
            if (model == null || model.Battle == null) return;
            AdjustRole(model.Battle.Attacker, "attacker");
            AdjustRole(model.Battle.Defender, "defender");
        }

        private static void AdjustRole(BattleRole role, string side)
        {
            if (role == null) return;
            BattlePlayerData pd = PveData.PD(role.PlayerId);
            if (pd == null || pd.Property == null) return;
            if (pd.characterType != CharacterType.Hero) return;
            int star = pd.Property.level != null ? pd.Property.level.Value : 0;
            int cost = 3 + Mathf.Max(0, star);
            PveLog.W("[coop] battle points " + side + " pid=" + role.PlayerId + " = 3 + star " + star + " -> " + cost);
            role.MaxCost = cost;
            role.Cost = cost;
        }

        private static async UniTask WrappedMove(MoveS2C model, int errId, bool isDispatch)
        {
            if (!PveCoop.Active || !_runtimeInstalled || _reentryMove >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaMove(model, errId, isDispatch);
                return;
            }
            _reentryMove++;
            try
            {
                // 13002 gourd / 12902 region entry must run BEFORE the original MoveS2C handler:
                // the gourd hook may truncate NodeIds and end the move on its tile.
                if (model != null && isDispatch)
                {
                    try { PveSummons.BeforeMove(model); }
                    catch (Exception e) { PveLog.W("[coop] summon before-move EX " + e.Message); }
                }
                await PveRpcSafeBind.InvokeVanillaMove(model, errId, isDispatch);
                if (model == null || !isDispatch) return;
                try { PveSummons.AfterMove(model); }
                catch (Exception e) { PveLog.W("[coop] summon after-move EX " + e.Message); }
                // 11902 无可阻挡: no encounter while moving; damage monsters on the path.
                try { PveSkillExtra.OnUnstoppableMoved(model.PlayerId, model.NodeIds); }
                catch (Exception e) { PveLog.W("[coop] 11902 move hook EX " + e.Message); }
                // 30402 真正的我: passing an ally this round -> both atk +1.
                try { PveSkillExtra.OnHeroMoved(model.PlayerId, model.NodeIds); }
                catch (Exception e) { PveLog.W("[coop] 30402 move hook EX " + e.Message); }
                // 30412 / 30512 / 30513 pass-ally passives.
                try { PvePlayerPassives.OnHeroPassed(model.PlayerId, model.NodeIds); }
                catch (Exception e) { PveLog.W("[coop] pass passive EX " + e.Message); }
                try
                {
                    // Local movement updates Character.standLand only; remember the monster's
                    // position so a revive can re-instantiate the (disposed) entity.
                    BattlePlayerData moved = PveData.PD(model.PlayerId);
                    if (moved != null && moved.characterType == CharacterType.Monster
                        && moved.CharacterInst != null && moved.CharacterInst.standLand != null)
                    {
                        PveWorld.MonsterLand[moved.player.Id] = moved.CharacterInst.standLand.Id;
                    }
                }
                catch (Exception e) { PveLog.W("[coop] monster position EX " + e.Message); }
                if (!PveCoop.Active || PveManager.Current == null) return;
                try { await PveManager.Current.OnHeroLanded(model.PlayerId); }
                catch (Exception e) { PveLog.W("[coop] landing spawn EX " + e.GetType().Name + " " + e.Message); }
            }
            finally
            {
                _reentryMove--;
            }
        }

        private static void OnHeroHpChanged(HeroHpChangeS2C hp, bool isFight)
        {
            try
            {
                if (hp == null) return;
                BattlePlayerData pd = PveData.PD(hp.PlayerId);
                if (pd == null || pd.Property == null) return;
                if (pd.characterType != CharacterType.Hero) return;
                PveRelics.OnHeroHpChanged(hp.PlayerId).Forget();
                bool dead = pd.Property.HP.Value <= 0;
                if (!dead)
                {
                    if (_deadMark.Remove(hp.PlayerId))
                    {
                        PveLog.W("[coop] hero " + hp.PlayerId + " back at HP " + pd.Property.HP.Value + " (revived)");
                        // Carrier buffs were dropped by ClearBuff on death; the ledger keeps the
                        // chips and re-adds their buffs (OnCreate suppressed, effects already in
                        // Property). The turn-start restore repeats this defensively.
                        PveRelics.RestoreBuffsFor(hp.PlayerId, "hero revived").Forget();
                    }
                    return;
                }
                if (!_deadMark.Add(hp.PlayerId)) return;
                // A2: 10671302's four numeric bonuses must roll back with the hero's
                // death (ClearBuff only drops the icon).
                PveMonsterHooks.RollbackTrueCulpritOnHeroDeath(hp.PlayerId).Forget();
                PveRelics.OnHeroDown(hp.PlayerId);
                PveWorld.DeathProgress++;
                PveLog.W("[coop] hero " + hp.PlayerId + " HP=0 -> death progress +1 (deaths="
                    + PveWorld.DeathProgress + ", progress will be round - penalty + deaths)");
                if (PveManager.Current != null) PveManager.Current.PushProgressAfterDeath().Forget();
            }
            catch (Exception e) { PveLog.W("[coop] hp listener EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // ------------------------------------------------------------------
    // Four sequential official RoomHeroPanel picks. Requires >= 4 owned, distinct
    // heroes. Never auto-picks: panel countdown timers are cancelled every frame.
    // ------------------------------------------------------------------
    public static class PveCoopSelection
    {
        public static async UniTask<bool> Run(GameLogicManager glm, UIManager ui, List<PveSeat> seats)
        {
            List<HeroCardData> owned = OwnedHeroes();
            PveLog.W("[select] owned selectable heroes=" + owned.Count + " (need >= " + PveCoop.SeatCount + ")");
            if (owned.Count < PveCoop.SeatCount)
            {
                PveLog.W("[select] REFUSE: account owns " + owned.Count + " valid heroes, four seats need "
                    + PveCoop.SeatCount + " distinct owned heroes");
                return false;
            }
            long accountPid = glm.account.GetPlayerID();
            seats.Clear();
            for (int i = 0; i < PveCoop.SeatCount; i++)
            {
                seats.Add(new PveSeat
                {
                    Index = i,
                    PlayerId = i == 0 ? accountPid : (long)UIDGenerator.NextUID(),
                    HeroId = 0,
                    SkinId = 0,
                    Picked = false
                });
            }
            PveLog.W("[select] seat ids: " + PveCoop.DescribeSeats());

            if (!PveCoop.InstallAccount())
            {
                PveLog.W("[select] REFUSE: dynamic self install failed (cannot run four manual seats)");
                return false;
            }
            PveCoop.Begin(seats);

            for (int i = 0; i < PveCoop.SeatCount; i++)
            {
                seats[i].HeroId = 0;
                seats[i].Picked = false;
                List<PveSeat> partial = new List<PveSeat>();
                for (int j = 0; j <= i; j++) partial.Add(seats[j]);
                PveLog.W("[select] === seat " + (i + 1) + "/4 ===");
                glm.room.roomController?.ClearRoom();
                // The current seat must already be the only local self while the room is
                // built, because RoomInfo.UpdateRoomPlayer asks account.IsSelf per player.
                PveCoop.SetActiveSeat(i, "selection room build");
                Pve82016Config cfg = new Pve82016Config(partial, true, i);
                glm.room.CreateGuidanceRoom(cfg.info);
                await UniTask.DelayFrame(1);
                if (glm.room.curRoomInfo == null)
                {
                    PveLog.W("[select] selection room create failed for seat " + (i + 1));
                    return false;
                }
                glm.room.roomController.SwitchRoomState(null, RoomStateType.CHOICE);
                PveHeroSelect.LogAccountHeroes();
                PveHeroSelect.Install(glm.room.curRoomInfo, i);
                HeroPickResult pick;
                try
                {
                    IBasePanel opened = await ui.OpenPanel(UIPanelType.RoomHero);
                    if (opened == null)
                    {
                        PveLog.W("[select] ERROR RoomHeroPanel did not open for seat " + (i + 1));
                        return false;
                    }
                    PveLog.W("[select] RoomHeroPanel opened for P" + (i + 1)
                        + " room=" + glm.room.curRoomInfo.Id + " state=" + glm.room.curRoomInfo.State);
                    pick = await PveHeroSelect.Wait();
                }
                finally { PveHeroSelect.Uninstall(); }

                if (!pick.Ok)
                {
                    PveLog.W("[select] seat " + (i + 1) + " cancelled -> whole four-seat run cancelled");
                    try { await ui.ReturnHomePanelDirectly(); } catch { }
                    try { glm.room.roomController?.ClearRoom(); } catch { }
                    return false;
                }
                if (!ValidatePick(pick.HeroId, i, out string why))
                {
                    PveLog.W("[select] seat " + (i + 1) + " pick hero=" + pick.HeroId + " rejected: " + why);
                    try { await ui.ReturnHomePanelDirectly(); } catch { }
                    try { glm.room.roomController?.ClearRoom(); } catch { }
                    return false;
                }
                seats[i].HeroId = pick.HeroId;
                seats[i].SkinId = pick.SkinId;
                seats[i].Picked = true;
                PveLog.W("[select] seat " + (i + 1) + "/4 confirmed hero=" + pick.HeroId
                    + " skin=" + pick.SkinId + " -> " + PveCoop.DescribeSeats());
                try { await ui.ReturnHomePanelDirectly(); }
                catch (Exception e) { PveLog.W("[select] close panel EX " + e.Message); }
                try { glm.room.roomController?.ClearRoom(); } catch { }
                await UniTask.DelayFrame(2);
            }
            // Final defensive check: four picked, distinct, owned heroes.
            HashSet<int> used = new HashSet<int>();
            for (int i = 0; i < seats.Count; i++)
            {
                if (!seats[i].Picked || seats[i].HeroId == 0 || !used.Add(seats[i].HeroId))
                {
                    PveLog.W("[select] final seat validation failed at P" + (i + 1));
                    return false;
                }
                // Exclude this seat itself: HeroUsed must only reject a hero picked by
                // another seat.
                if (!ValidatePick(seats[i].HeroId, seats[i].Index, out string why))
                {
                    PveLog.W("[select] final hero validation failed at P" + (i + 1) + ": " + why);
                    return false;
                }
            }
            PveLog.W("[select] four-seat selection complete: " + PveCoop.DescribeSeats());
            return true;
        }

        public static List<HeroCardData> OwnedHeroes()
        {
            List<HeroCardData> list = new List<HeroCardData>();
            HashSet<int> seen = new HashSet<int>();
            try
            {
                List<HeroCardData> cards = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetHeroCards(true);
                for (int i = 0; i < cards.Count; i++)
                {
                    HeroCardData c = cards[i];
                    if (c == null || c.InfoConfig == null) continue;
                    if (!c.IsHas) continue;                       // never unowned / trial
                    if (c.heroStatus == HeroStatus.None) continue; // locked
                    if (!seen.Add(c.HeroId)) continue;
                    list.Add(c);
                }
            }
            catch (Exception e) { PveLog.W("[select] hero card list EX " + e.Message); }
            return list;
        }

        public static bool ValidatePick(int heroId, int seatIndex, out string why)
        {
            why = "";
            if (heroId == 0) { why = "no hero"; return false; }
            HeroCardData c = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetCardData(heroId);
            if (c == null) { why = "no HeroCardData"; return false; }
            if (!c.IsHas) { why = "not owned (IsHas=false)"; return false; }
            if (c.heroStatus == HeroStatus.None) { why = "locked (heroStatus=None)"; return false; }
            if (PveCoop.HeroUsed(heroId, seatIndex)) { why = "already picked by another seat"; return false; }
            return true;
        }
    }

    // Transfer hook for 50093 / 50098 / 50042 / 50041. Official transfer = PVEShopBuyC2S.AssistPlayer +
    // AssistGold (ATMWindow). The local battle uses MapType 10, where the vanilla shop hides the
    // transfer button and the tutorial shop ignores assistPlayer. B3 re-shows the official button
    // (PveB3Transfer.EnableTransferButton) and consumes the transfer here through a real local
    // gold move + chip hooks (PveRelics.LocalTransfer). Nothing is ever sent on the wire.
    public class PveLocalPveShopBuyRPC : PVEShopBuyC2SRPC
    {
        private readonly PVEShopBuyC2SRPC _orig;

        public PveLocalPveShopBuyRPC(PVEShopBuyC2SRPC orig) { _orig = orig; }

        public override RPCAsyncResult PVEShopBuyC2SCall(PVEShopBuyC2S req)
        {
            try
            {
                if (PveCoop.Active && req != null && PveB3Transfer.HandleLocalBuy(req))
                    return PveHeroSelect.PendingResult();
            }
            catch (Exception e) { PveLog.W("[relic] PVEShopBuy wrapper EX " + e.GetType().Name + " " + e.Message); }
            // Non-assist purchases outside four-seat local mode keep the original behaviour.
            return _orig != null ? _orig.PVEShopBuyC2SCall(req) : PveHeroSelect.PendingResult();
        }
    }
}
