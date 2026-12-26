using System;
using System.Collections.Generic;
using Core;
using Core.Net;
using Core.Scene;
using Core.Tutorial;
using Core.Tutorial.Tools;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    // ------------------------------------------------------------------
    // Four-seat chip reward flow (B1).
    //
    // Official 82016 D3 evidence (R7):
    //   * task / star-up / shop are a per-player 3-choice offer (cmd 5211 shape:
    //     SelectRelicC2S{Relics=3, Lv=tier-or-star, SupLv=fixed-first-quality});
    //   * quality is rolled independently per candidate (28/36 mixed offers);
    //   * star/shop fix the FIRST candidate to the new/current star quality
    //     (1 blue / 2 purple / 3 gold, 15/15), task does not (SupLv=0);
    //   * four seats roll and choose independently, same offer never repeats an id and
    //     never contains an owned chip; different seats may get the same id;
    //   * double-system lock: once a seat owns 2 KeyWord types, a third type is filtered;
    //   * pool = MapLimit empty ∪ MapLimit contains 82016*2 (173? -> 164032), i.e. the 58
    //     common chips + 50092/50093; 50097-50101 never appear (they are clue-only).
    //
    // Implementation: the official UI.RelicWindow is used (ShowRelicData) and the click is
    // routed through the official RelicLogic.RequestSelectRelicC2S -> the SelectRelicC2S
    // RPC object is replaced by a local one (same trick as PveHeroSelect), so no packet is
    // built or sent. The player must click a chip and 选择; nothing is auto-picked.
    //
    // MapType note: the local battle room uses MapType 10 (tutorial move/no countdown).
    // RelicWindow.SelectRelic() takes the tutorial path when MapType==10, which would call
    // TutorialBoardRelicManager.AddRelic and NRE on the classless chips. While the window is
    // open we therefore expose MapType 4 so the official code takes the
    // RelicLogic.RequestSelectRelicC2S path; the original value is restored afterwards.
    // ShowRelicData is always called while MapType is 10 so OperationTimer never starts a
    // countdown (an OperationTimer timeout would auto-select the first candidate).
    // ------------------------------------------------------------------
    public static class PveRelicReward
    {
        public static bool Active;

        private static SelectRelicC2SRPC _origSelect;
        private static bool _busy;
        private static bool _clickReady;
        private static int _revealMapType = 4;

        private class Pending
        {
            public long Sn;
            public long PlayerId;
            public int Lv;
            public int SupLv;
            public int Star;
            public string Source;
            public bool AllowReroll;
            public List<int> Candidates = new List<int>();
            public int PickedId;
            public bool Done;
            public bool Aborted;
            public bool Selecting;
        }

        private static Pending _pending;

        public static bool IsInBattleScene()
        {
            try
            {
                if (!PveCoop.Active || PveManager.Current == null) return false;
                if (!SimpleSingletonProvider<SceneManager>.hasInstance) return false;
                SceneManager sm = SimpleSingletonProvider<SceneManager>.inst;
                if (sm == null || sm.currentType == null || sm.currentType.Value != SceneType.Battle) return false;
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance) return false;
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm == null || glm.battle == null || glm.battle.GetSelfPlayerData() == null) return false;
                return true;
            }
            catch { return false; }
        }

        public static bool IsReadyForClick
        {
            get
            {
                if (!Active || !_clickReady || _pending == null || _pending.Done || _pending.Aborted) return false;
                if (!IsInBattleScene()) return false;
                try
                {
                    RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
                    if (room == null || room.info == null || room.info.MapType == 10) return false;
                }
                catch { return false; }
                return IsWindowShowing();
            }
        }

        public static long PendingSn
        {
            get { return _pending != null ? _pending.Sn : 0L; }
        }

        public static long PendingPlayerId
        {
            get { return _pending != null ? _pending.PlayerId : 0L; }
        }

        public static int PendingCandidateCount
        {
            get { return _pending != null ? _pending.Candidates.Count : 0; }
        }

        public static int PendingCandidateAt(int index)
        {
            Pending p = _pending;
            if (p == null || p.Candidates == null || index < 0 || index >= p.Candidates.Count) return 0;
            return p.Candidates[index];
        }

        public static void CancelAndHide()
        {
            _clickReady = false;
            Pending p = _pending;
            if (p != null)
            {
                p.Aborted = true;
                p.Done = true;
                try { OperationTimer.CancelOperatTimer(p.Sn); } catch { }
            }
            _pending = null;
            _busy = false;
            try
            {
                if (SimpleSingletonProvider<UIManager>.hasInstance)
                {
                    RelicWindow w = SimpleSingletonProvider<UIManager>.inst.relic;
                    if (w != null && w.isShowing) w.Hide();
                }
            }
            catch { }
            try { RestoreMapType(); } catch { }
        }

        // ---------------- install / uninstall / reset ----------------

        public static void Install()
        {
            if (Active) return;
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                _origSelect = rpc.SelectRelicC2S;
                rpc.SelectRelicC2S = new PveLocalSelectRelicRPC();
                Active = true;
                PveRelicLedger.ValidateRegistry();
                PveLog.W("[relic-reward] local SelectRelicC2S RPC installed (no packet leaves the device);"
                    + " official RelicWindow used for every 3-choice offer");
            }
            catch (Exception e)
            {
                Active = false;
                PveLog.W("[relic-reward] install EX " + e.GetType().Name + " " + e.Message);
            }
        }

        public static void Uninstall()
        {
            Active = false;
            CancelAndHide();
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && _origSelect != null) rpc.SelectRelicC2S = _origSelect;
            }
            catch (Exception e) { PveLog.W("[relic-reward] uninstall EX " + e.GetType().Name + " " + e.Message); }
            _origSelect = null;
        }

        public static void Reset()
        {
            CancelAndHide();
        }

        // ---------------- weights / quality ----------------

        public static int UpgradePlan()
        {
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room != null
                    ? SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo : null;
                if (room != null && room.UpgradePlan > 0) return room.UpgradePlan;
            }
            catch (Exception e) { PveLog.W("[relic-reward] plan read EX " + e.Message); }
            // 82016 D0 = Upgrade[5]; difficulty 1+ = Upgrade[4] (R4/R7).
            int difficulty = 0;
            try
            {
                if (PveManager.Current != null && PveManager.Current.PveConfig != null)
                    difficulty = PveManager.Current.PveConfig.DifficultyIndex;
            }
            catch { }
            return difficulty <= 0 ? 5 : 4;
        }

        public static RepeatedField<int> WeightsFor(int plan, int star)
        {
            try
            {
                UpgradeDataConfigure up;
                if (StaticConfigure.Upgrade.DataDict.TryGetValue(plan, out up) && up != null)
                {
                    foreach (UpgradeDataConfigureItem item in up.UpgradeDataConfigureItems)
                    {
                        if (item.Star != star) continue;
                        if (item.RelicWeights != null && item.RelicWeights.Count > 0) return item.RelicWeights;
                    }
                }
            }
            catch (Exception e) { PveLog.W("[relic-reward] weights EX " + e.GetType().Name + " " + e.Message); }
            return null;
        }

        private static string JoinWeights(RepeatedField<int> w)
        {
            if (w == null) return "";
            List<string> s = new List<string>();
            for (int i = 0; i < w.Count; i++) s.Add(w[i].ToString());
            return string.Join("/", s);
        }

        private static int WeightedQuality(RepeatedField<int> weights, out int roll, out int total)
        {
            total = 0;
            for (int i = 0; i < weights.Count; i++) total += weights[i];
            roll = total > 0 ? UnityEngine.Random.Range(0, total) : 0;
            int acc = 0;
            for (int q = 0; q < weights.Count; q++)
            {
                acc += weights[q];
                if (roll < acc) return q + 1;      // index 0 = Blue(1), 1 = Purple(2), 2 = Gold(3)
            }
            return weights.Count;
        }

        // Independent quality per candidate slot (R7). The first slot is pinned to
        // SupLv when SupLv > 0 (star-up/shop); task offers pass SupLv = 0.
        public static List<int> RollCandidates(long playerId, int supLv, RepeatedField<int> weights, string source)
        {
            List<int> picked = new List<int>();
            if (weights == null || weights.Count == 0) return picked;
            for (int slot = 0; slot < 3; slot++)
            {
                int q;
                int roll, total;
                if (slot == 0 && supLv > 0)
                {
                    q = supLv;
                    PveLog.W("[relic-reward] " + source + " " + playerId + " slot0 fixed quality=" + q
                        + " (SupLv=" + supLv + ", new/current star, official 15/15)");
                }
                else
                {
                    q = WeightedQuality(weights, out roll, out total);
                }
                int id = PickOfQuality(playerId, q, picked, weights, out int chosenQuality);
                if (id != 0)
                {
                    if (chosenQuality != q)
                        PveLog.W("[relic-reward] " + source + " " + playerId + " slot" + slot
                            + " quality " + q + " empty -> relaxed to " + chosenQuality);
                    picked.Add(id);
                    PveLog.W("[relic-reward] " + source + " " + playerId + " slot" + slot
                        + " quality=" + chosenQuality + " chip=" + id + " " + PveRelics.Name(id)
                        + " weights=[" + JoinWeights(weights) + "]");
                }
                else
                {
                    PveLog.W("[relic-reward] " + source + " " + playerId + " slot" + slot
                        + " no unowned/legal chip of any quality left; offer has " + picked.Count + " candidate(s)");
                }
            }
            return picked;
        }

        private static int PickOfQuality(long playerId, int quality, List<int> exclude, RepeatedField<int> weights, out int chosenQuality)
        {
            chosenQuality = quality;
            List<int> pool = PveRelics.PoolOfQuality(playerId, quality, exclude);
            if (pool.Count > 0) return pool[UnityEngine.Random.Range(0, pool.Count)];
            // Relax: try every other quality (never fabricate an owned/illegal chip).
            for (int q = 1; q <= 3; q++)
            {
                if (q == quality) continue;
                pool = PveRelics.PoolOfQuality(playerId, q, exclude);
                if (pool.Count > 0)
                {
                    chosenQuality = q;
                    return pool[UnityEngine.Random.Range(0, pool.Count)];
                }
            }
            return 0;
        }

        // ---------------- public offer entry points ----------------

        public static async UniTask<int> OfferTask(long playerId, int tier, string source)
        {
            RepeatedField<int> weights = WeightsFor(UpgradePlan(), tier);
            if (weights == null)
            {
                PveLog.W("[relic-reward] " + source + " " + playerId + " no weights for plan=" + UpgradePlan()
                    + " tier=" + tier + " -> offer skipped (not fabricated)");
                return 0;
            }
            PveLog.W("[relic-reward] TASK offer " + playerId + " tier=" + tier + " plan=" + UpgradePlan()
                + " weights=[" + JoinWeights(weights) + "] SupLv=0 (task first slot NOT fixed, R7)"
                + " source=" + source);
            return await Offer(playerId, tier, 0, tier, source, true, null);
        }

        public static async UniTask<int> OfferStar(long playerId, int star, string source)
        {
            RepeatedField<int> weights = WeightsFor(UpgradePlan(), star);
            if (weights == null)
            {
                PveLog.W("[relic-reward] " + source + " " + playerId + " no weights for plan=" + UpgradePlan()
                    + " star=" + star + " -> offer skipped (not fabricated)");
                return 0;
            }
            PveLog.W("[relic-reward] STAR offer " + playerId + " star=" + star + " plan=" + UpgradePlan()
                + " weights=[" + JoinWeights(weights) + "] Lv=SupLv=" + star
                + " (first slot fixed = new star quality) source=" + source);
            return await Offer(playerId, star, star, star, source, true, null);
        }

        // Relic land (the local stand-in for the official shop shelf). The local engine has
        // no 5249 price confirmation / BuyRelicC2S flow in four-seat mode, so this is a free
        // local 3-choice from the SAME correct pool; the price/shelf part is marked missing.
        public static async UniTask<int> OfferLand(long playerId, string source)
        {
            int star = 0;
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd != null && pd.Property != null && pd.Property.level != null) star = pd.Property.level.Value;
            }
            catch { }
            int sup = star > 0 ? star : 0;
            int lv = star > 0 ? star : 1;
            RepeatedField<int> weights = WeightsFor(UpgradePlan(), lv);
            if (weights == null)
            {
                PveLog.W("[relic-reward] LAND " + playerId + " no weights plan=" + UpgradePlan() + " star=" + lv
                    + " -> skipped");
                return 0;
            }
            PveLog.W("[relic-reward] LAND relic offer " + playerId + " star=" + star + " Lv=" + lv
                + " SupLv=" + sup + " (local 3-choice; official 5249 price/shelf NOT implemented in B1;"
                + " pool identical to task/star) source=" + source);
            return await Offer(playerId, lv, sup, lv, source, true, null);
        }

        // 50083 循环往复: "3回合后选择并获得1个强化筹码". Official window, NOT a direct
        // grant. R7 has exactly one sample: Lv=2, SupLv=0 while the seat was at star 1, so
        // the tier semantics are unresolved; use Lv=2/SupLv=0 and log the uncertainty.
        public static async UniTask<int> OfferCycle(long playerId, string source)
        {
            RepeatedField<int> weights = WeightsFor(UpgradePlan(), 2);
            if (weights == null)
            {
                PveLog.W("[relic-reward] CYCLE " + source + " no weights for plan=" + UpgradePlan()
                    + " -> offer skipped (not fabricated)");
                return 0;
            }
            PveLog.W("[relic-reward] CYCLE offer " + playerId + " Lv=2 SupLv=0 plan=" + UpgradePlan()
                + " weights=[" + JoinWeights(weights) + "] (50083; R7 only sample Lv=2/SupLv=0,"
                + " semantics unresolved) source=" + source);
            return await Offer(playerId, 2, 0, 2, source, true, null);
        }

        // Clue-3 local draft: candidates are the remaining transform variants (50098-50101
        // minus the ones already taken by an earlier seat). Official 5413 voting/PK is NOT
        // reproduced and not claimed; this is a sequential local draft that guarantees the
        // four seats end with four different variants (official f35 result shape).
        public static async UniTask<int> Draft(long playerId, List<int> remaining, string source)
        {
            if (remaining == null || remaining.Count == 0) return 0;
            List<int> list = new List<int>(remaining);
            PveLog.W("[relic-contend] LOCAL DRAFT (not official 5413 vote/PK): seat " + playerId
                + " candidates=[" + string.Join(",", list) + "] source=" + source);
            return await Offer(playerId, 0, 0, 0, source, false, list);
        }

        // ---------------- core offer ----------------

        private static async UniTask<int> Offer(long playerId, int lv, int supLv, int star, string source,
            bool allowReroll, List<int> fixedCandidates)
        {
            while (_busy && Active && IsInBattleScene()) await UniTask.DelayFrame(1);
            if (!Active || !IsInBattleScene())
            {
                PveLog.W("[relic-reward] offer " + source + " ignored: not in active battle");
                return 0;
            }
            _busy = true;
            _clickReady = false;
            long prevFocus = PveCoop.ActivePlayerId;
            Pending p = null;
            try
            {
                if (!Active || !IsInBattleScene())
                {
                    PveLog.W("[relic-reward] offer " + source + " ignored: local SelectRelic RPC not installed or battle ended");
                    return 0;
                }
                if (PveData.PD(playerId) == null)
                {
                    PveLog.W("[relic-reward] offer " + source + " -> " + playerId + ": no BattlePlayerData");
                    return 0;
                }
                PveCoop.SetActivePlayer(playerId, "chip choice: " + source);
                List<int> cands = fixedCandidates != null
                    ? new List<int>(fixedCandidates)
                    : RollCandidates(playerId, supLv, WeightsFor(UpgradePlan(), Mathf.Max(1, star > 0 ? star : lv)), source);
                if (cands.Count == 0)
                {
                    PveLog.W("[relic-reward] " + source + " " + playerId + ": empty candidate pool -> nothing offered"
                        + " (not fabricated; no chip granted)");
                    return 0;
                }
                if (cands.Count < 3)
                    PveLog.W("[relic-reward] WARN " + source + " " + playerId + " only " + cands.Count
                        + " candidate(s) available (pool exhausted after owned/system filters)");
                p = new Pending
                {
                    Sn = UIDGenerator.NextUID(),
                    PlayerId = playerId,
                    Lv = lv,
                    SupLv = supLv,
                    Star = star,
                    Source = source,
                    AllowReroll = allowReroll,
                    Candidates = cands
                };
                _pending = p;
                bool shown = await ShowWindow(p, true);
                if (!shown)
                {
                    PveLog.W("[relic-reward] " + source + " " + playerId + ": RelicWindow did not show -> aborted");
                    return 0;
                }
                int reShow = 0;
                while (!p.Done)
                {
                    if (p.Aborted || !Active || !IsInBattleScene())
                    {
                        PveLog.W("[relic-reward] " + source + " " + playerId + ": battle exited -> cancelling chip offer");
                        return 0;
                    }
                    if (!IsWindowShowing())
                    {
                        if (p.Done || p.Aborted || !Active || !IsInBattleScene()) break;
                        if (p.Selecting)
                        {
                            await UniTask.DelayFrame(1);
                            continue;
                        }
                        reShow++;
                        if (reShow > 3)
                        {
                            PveLog.W("[relic-reward] " + source + " " + playerId
                                + ": window closed without a selection 3 times -> offer abandoned (no auto-pick)");
                            return 0;
                        }
                        PveLog.W("[relic-reward] " + source + " " + playerId
                            + ": window closed without a selection -> re-showing the same offer (" + reShow + "/3)");
                        p.Sn = UIDGenerator.NextUID();
                        if (!await ShowWindow(p, false)) return 0;
                    }
                    await UniTask.DelayFrame(1);
                }
                if (p.Aborted || p.PickedId == 0) return 0;
                PveLog.W("[relic-reward] " + source + " picked chip " + p.PickedId + " " + PveRelics.Name(p.PickedId)
                    + " for " + playerId);
                return p.PickedId;
            }
            catch (Exception e)
            {
                PveLog.W("[relic-reward] offer EX " + e.GetType().Name + " " + e.Message);
                return 0;
            }
            finally
            {
                _clickReady = false;
                try { if (IsWindowShowing()) SimpleSingletonProvider<UIManager>.inst.relic.Hide(); } catch { }
                try { RestoreMapType(); } catch { }
                if (ReferenceEquals(_pending, p)) _pending = null;
                _busy = false;
                if (prevFocus != 0 && prevFocus != playerId && IsInBattleScene())
                    PveCoop.SetActivePlayer(prevFocus, "restore after chip choice");
            }
        }

        private static bool IsWindowShowing()
        {
            try { return SimpleSingletonProvider<UIManager>.inst.relic.isShowing; } catch { return false; }
        }

        private static int _savedMapType = -1;

        private static void EnterShowMapType()
        {
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (room == null || room.info == null) return;
                if (_savedMapType < 0) _savedMapType = room.info.MapType;
                room.info.MapType = 10;   // no OperationTimer countdown for ShowRelicData
            }
            catch (Exception e) { PveLog.W("[relic-reward] mapType 10 EX " + e.Message); }
        }

        private static void EnterClickMapType()
        {
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (room == null || room.info == null) return;
                room.info.MapType = _revealMapType;  // official RelicLogic.RequestSelectRelicC2S path
            }
            catch (Exception e) { PveLog.W("[relic-reward] mapType 4 EX " + e.Message); }
        }

        private static void RestoreMapType()
        {
            try
            {
                RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (room == null || room.info == null) return;
                if (_savedMapType >= 0) room.info.MapType = _savedMapType;
                _savedMapType = -1;
            }
            catch (Exception e) { PveLog.W("[relic-reward] mapType restore EX " + e.Message); }
        }

        private static async UniTask<bool> ShowWindow(Pending p, bool firstShow)
        {
            _clickReady = false;
            if (p == null || p.Aborted || !Active || !IsInBattleScene()) return false;
            EnterShowMapType();
            try
            {
                RelicWindow window = SimpleSingletonProvider<UIManager>.inst.relic;
                SelectRelicC2S data = new SelectRelicC2S
                {
                    Lv = p.Lv,
                    SupLv = p.SupLv,
                    EvolveFromRelicId = 0
                };
                data.Relics.Add(p.Candidates);
                party.model.Action action = new party.model.Action
                {
                    Sn = p.Sn,
                    PlayerId = p.PlayerId,
                    Data = ByteString.CopyFrom(BuildOfferView(p))
                };
                PveLog.W("[relic-reward] show " + p.Source + " for " + p.PlayerId + " sn=" + p.Sn
                    + " Lv=" + p.Lv + " SupLv=" + p.SupLv + " candidates=["
                    + string.Join(",", p.Candidates) + "] (Action 5211 shape, local only)");
                window.ShowRelicData(action, data);
                for (int i = 0; i < 600; i++)
                {
                    if (p.Aborted || !Active || !IsInBattleScene()) return false;
                    if (window.isShowing) break;
                    await UniTask.DelayFrame(1);
                }
                if (!window.isShowing || p.Aborted || !Active || !IsInBattleScene()) return false;
                // ShowRelicData is async void: its remainder (probability, list, and the
                // OperationTimer call) runs after the window finishes initializing. Wait for
                // that before flipping MapType, then cancel any timer that may have started
                // (an OperationTimer timeout would auto-select the first candidate).
                for (int i = 0; i < 600; i++)
                {
                    if (p.Aborted || !Active || !IsInBattleScene()) return false;
                    if (window.initialized) break;
                    await UniTask.DelayFrame(1);
                }
                await UniTask.DelayFrame(2);
                if (!window.isShowing || p.Aborted || !Active || !IsInBattleScene()) return false;
                // Click dispatch now routes through RelicLogic.RequestSelectRelicC2S -> local RPC.
                EnterClickMapType();
                await UniTask.DelayFrame(1);
                if (!window.isShowing || p.Aborted || !Active || !IsInBattleScene()) return false;
                OperationTimer.CancelOperatTimer(p.Sn);
                EnableRerollButton(p);
                UIRelicWindow ui = window.contentPane as UIRelicWindow;
                if (ui == null || ui.isDisposed || ui.list_Relic == null || ui.list_Relic.numChildren <= 0)
                {
                    PveLog.W("[relic-reward] WARN window contentPane empty after ShowRelicData -> aborting show");
                    return false;
                }
                try { ui.btn_Select.onClick.Release(); } catch { }
                _clickReady = true;
                PveLog.W("[relic-reward] window ready " + (firstShow ? "(first show)" : "(re-shown)")
                    + "; MapType=" + _revealMapType + " items=" + ui.list_Relic.numChildren
                    + " waiting for chip click + 选择");
                return true;
            }
            catch (Exception e)
            {
                _clickReady = false;
                PveLog.W("[relic-reward] show EX " + e.GetType().Name + " " + e.Message);
                return false;
            }
            finally
            {
                // Even a failed show must not leave MapType flipped; Offer's finally also
                // restores it defensively.
                if (!_clickReady || !IsWindowShowing()) RestoreMapType();
            }
        }

        private static byte[] BuildOfferView(Pending p)
        {
            // The Action.Data of cmd 5211 is the SelectRelicC2S template (R7 §1.1). The
            // client only reads `Data` in the online DealRelic path; the local flow passes
            // the SelectRelicC2S object directly to ShowRelicData, but building the same
            // shape keeps the Action faithful and the log checkable.
            SelectRelicC2S view = new SelectRelicC2S { Lv = p.Lv, SupLv = p.SupLv };
            view.Relics.Add(p.Candidates);
            return view.ToByteArray();
        }

        private static void EnableRerollButton(Pending p)
        {
            try
            {
                RelicWindow w = SimpleSingletonProvider<UIManager>.inst.relic;
                UIRelicWindow ui0 = w != null ? w.contentPane as UIRelicWindow : null;
                if (!p.AllowReroll)
                {
                    // Clue-3 draft / fixed-candidate offers must not expose reroll: the
                    // official ResetRelic retains the buttons before requesting, which would
                    // otherwise leave 选择 unclickable.
                    if (ui0 != null && ui0.btn_Reset != null) ui0.btn_Reset.visible = false;
                    return;
                }
                BattlePlayerData pd = PveData.PD(p.PlayerId);
                int count = pd != null && pd.Property != null ? pd.Property.reRelicCount.Value : 0;
                RelicWindow window = SimpleSingletonProvider<UIManager>.inst.relic;
                UIRelicWindow ui = window.contentPane as UIRelicWindow;
                if (ui == null || ui.btn_Reset == null) return;
                ui.btn_Reset.visible = count > 0;
                if (ui.btn_Reset.txt_Count != null)
                {
                    ui.btn_Reset.txt_Count.SetVar("count", count.ToString());
                    ui.btn_Reset.txt_Count.FlushVars();
                }
                PveLog.W("[relic-reward] reroll button visible=" + (count > 0) + " reRelicCount=" + count
                    + " (task reroll consumes 1 per R7; star reroll consumption unverified, logged)");
            }
            catch (Exception e) { PveLog.W("[relic-reward] reroll button EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- local RPC handlers ----------------

        internal static void HandleSelect(long sn, int index)
        {
            if (!Active) { PveLog.W("[relic-reward] stale local SelectRelic call ignored"); return; }
            _clickReady = false;
            HandleSelectAsync(sn, index).Forget();
        }

        private static async UniTaskVoid HandleSelectAsync(long sn, int index)
        {
            try
            {
                Pending p = _pending;
                if (p == null || p.Sn != sn)
                {
                    PveLog.W("[relic-reward] local SelectRelic sn=" + sn + " does not match a pending offer"
                        + " (pending=" + (p != null ? p.Sn.ToString() : "none") + ") -> ignored");
                    return;
                }
                if (index < 0 || index >= p.Candidates.Count)
                {
                    PveLog.W("[relic-reward] local SelectRelic idx=" + index + " out of range 0.."
                        + (p.Candidates.Count - 1) + " -> ignored");
                    return;
                }
                int relicId = p.Candidates[index];
                p.Selecting = true;
                PveLog.W("[relic-reward] local RPC: SelectRelicC2S{Sn=" + sn + ", Idx=" + index + "}"
                    + " -> chip " + relicId + " " + PveRelics.Name(relicId) + " for " + p.PlayerId
                    + " (never sent)");
                bool ok = await PveRelics.Grant(p.PlayerId, relicId, p.Source);
                if (!ok)
                {
                    // Keep the offer open. Re-show with a new Sn so the official window's
                    // retained 选择 button is released and the player can pick again.
                    p.Selecting = false;
                    PveLog.W("[relic-reward] grant of " + relicId + " failed; re-showing the same offer for another pick");
                    p.Sn = UIDGenerator.NextUID();
                    await ShowWindow(p, false);
                    return;
                }
                await MonoSingletonProvider<NetManager>.inst.RPC.SelectRelicS2C
                    .OnSelectRelicS2CServerCallBackAsync(new SelectRelicS2C
                    {
                        PlayerId = p.PlayerId,
                        RelicId = relicId,
                        IsReroll = false
                    }, 0, isDispatch: true);
                p.PickedId = relicId;
                p.Done = true;
                PveLog.W("[relic-reward] local SelectRelicS2C{PlayerId=" + p.PlayerId + ", RelicId=" + relicId
                    + "} dispatched; offer done");
            }
            catch (Exception e)
            {
                PveLog.W("[relic-reward] select EX " + e.GetType().Name + " " + e.Message);
            }
        }

        internal static void HandleReroll(long sn)
        {
            if (!Active) { PveLog.W("[relic-reward] stale local reroll ignored"); return; }
            _clickReady = false;
            HandleRerollAsync(sn).Forget();
        }

        private static async UniTaskVoid HandleRerollAsync(long sn)
        {
            try
            {
                Pending p = _pending;
                if (!_busy || p == null || p.Sn != sn)
                {
                    PveLog.W("[relic-reward] local reroll sn=" + sn + " has no pending offer -> ignored");
                    return;
                }
                if (!p.AllowReroll)
                {
                    PveLog.W("[relic-reward] reroll refused: source " + p.Source + " does not allow reroll"
                        + " (clue-3 draft candidates are fixed); re-showing to release the retained buttons");
                    p.Sn = UIDGenerator.NextUID();
                    await ShowWindow(p, false);
                    return;
                }
                BattlePlayerData pd = PveData.PD(p.PlayerId);
                int count = pd != null && pd.Property != null ? pd.Property.reRelicCount.Value : 0;
                if (count <= 0)
                {
                    PveLog.W("[relic-reward] reroll refused: reRelicCount=0 for " + p.PlayerId
                        + "; re-showing to release the retained buttons");
                    p.Sn = UIDGenerator.NextUID();
                    await ShowWindow(p, false);
                    return;
                }
                p.Selecting = true;
                await PveNurture.AddReroll(p.PlayerId, -1, "chip reroll (" + p.Source + ")");
                List<int> cands = RollCandidates(p.PlayerId, p.SupLv, WeightsFor(UpgradePlan(), Mathf.Max(1, p.Star > 0 ? p.Star : p.Lv)),
                    p.Source + " reroll");
                if (cands.Count == 0)
                {
                    p.Selecting = false;
                    PveLog.W("[relic-reward] reroll produced no candidate; keeping the current offer");
                    return;
                }
                p.Candidates = cands;
                p.Sn = UIDGenerator.NextUID();
                PveLog.W("[relic-reward] reroll accepted (R7: task reroll consumes re_roll_num; star reroll"
                    + " consumption unverified -> consumed 1 and logged) newSn=" + p.Sn
                    + " candidates=[" + string.Join(",", cands) + "]");
                await ShowWindow(p, false);
                p.Selecting = false;
            }
            catch (Exception e)
            {
                PveLog.W("[relic-reward] reroll EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    public class PveLocalSelectRelicRPC : SelectRelicC2SRPC
    {
        public override RPCAsyncResult SelectRelicC2SCall(SelectRelicC2S req)
        {
            if (!PveRelicReward.Active)
            {
                PveLog.W("[relic-reward] stale local SelectRelicC2S call ignored (reward flow not active)");
                return PveHeroSelect.PendingResult();
            }
            long sn = req.Info != null ? req.Info.Sn : 0L;
            if (req.IsReroll)
            {
                PveLog.W("[relic-reward] local RPC: SelectRelicC2S reroll sn=" + sn + " (no packet sent)");
                PveRelicReward.HandleReroll(sn);
            }
            else
            {
                PveLog.W("[relic-reward] local RPC: SelectRelicC2S sn=" + sn + " idx=" + req.Idx
                    + " (no packet sent)");
                PveRelicReward.HandleSelect(sn, req.Idx);
            }
            return PveHeroSelect.PendingResult();
        }
    }
}