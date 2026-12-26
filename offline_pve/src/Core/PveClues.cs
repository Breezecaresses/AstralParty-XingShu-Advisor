using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Net;
using Core.Tutorial;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UnityEngine;

namespace JxpdPve
{
    // Global clue missions 1001-1005 (PVEMission.ClueDict). This is the clue track:
    // one global counter (RoomInfo.ClueNum), NOT the per-hero crime buff 10013.
    // Config (work-gap/reverse-missions):
    //   1001 kill 1067 x3, 1002 kill 1068 x1, 1003 complete 3 map missions,
    //   1004 sum of ALL heroes' in-game Property.level >= 7,
    //   1005 any hero crime (buff 10013) >= 4 - scans every hero, including HP 0.
    public static class PveClues
    {
        public const int Total = 5;
        private const int ClueKill = 1;
        private const int ClueMission = 2;
        private const int ClueStar = 4;
        private const int ClueCrime = 5;

        private class State
        {
            public int Id;
            public int TargetType;   // PVEMissionTargetType key from config
            public int Count;
            public int Left;
            public int[] TargetIds;
            public bool Complete;
        }

        private static readonly List<State> _states = new List<State>();
        private static int _missionCompletions;
        private static bool _installed;
        private static bool _starWarned;
        private static bool _clue3DeferLogged;

        public static int Completed
        {
            get
            {
                int n = 0;
                foreach (State s in _states) if (s.Complete) n++;
                return n;
            }
        }

        public static bool AtLeast(int n) { return Completed >= n; }

        private static void EnsureStates()
        {
            if (_states.Count > 0) return;
            _states.Add(new State { Id = 1001, TargetType = ClueKill, Count = 3, TargetIds = new[] { 1067 } });
            _states.Add(new State { Id = 1002, TargetType = ClueKill, Count = 1, TargetIds = new[] { 1068 } });
            _states.Add(new State { Id = 1003, TargetType = 5, Count = 3, TargetIds = new int[0] });
            _states.Add(new State { Id = 1004, TargetType = 6, Count = 7, TargetIds = new int[0] });
            _states.Add(new State { Id = 1005, TargetType = 7, Count = 4, TargetIds = new int[0] });
            foreach (State s in _states) s.Left = s.Count;
        }

        // Injects the five config objects into StaticConfigure.PVEMission.ClueDict when
        // the running config bundle does not provide them.
        public static void InstallConfig()
        {
            EnsureStates();
            if (_installed) return;
            _installed = true;
            foreach (State s in _states)
            {
                PVEMissionClueConfigure existing;
                if (StaticConfigure.PVEMission.ClueDict.TryGetValue(s.Id, out existing) && existing != null)
                {
                    PveLog.W("[clue] config " + s.Id + " present desc=" + existing.MissionDescID
                        + " targets=" + existing.MissionTargetConfigs.Count);
                    continue;
                }
                try
                {
                    PVEMissionClueConfigure cfg = new PVEMissionClueConfigure();
                    SetPrivate(cfg, "id_", s.Id);
                    SetPrivate(cfg, "pveMissionTriggerType_", (PVEMissionTriggerType)1);
                    SetPrivate(cfg, "missionDescID_", DescId(s.Id));
                    SetPrivate(cfg, "rewardConfigs_", 1);
                    PVEMissionClueConfigureMissionTargetConfigss t = new PVEMissionClueConfigureMissionTargetConfigss();
                    t.Values.Add(s.Count);
                    for (int i = 0; i < s.TargetIds.Length; i++) t.Values.Add(s.TargetIds[i]);
                    cfg.MissionTargetConfigs[s.TargetType] = t;
                    StaticConfigure.PVEMission.ClueDict[s.Id] = cfg;
                    PveLog.W("[clue] config injected " + s.Id + " type=" + s.TargetType + " count=" + s.Count
                        + " desc=" + DescId(s.Id) + " (runtime ClueDict was missing it)");
                }
                catch (Exception e)
                {
                    PveLog.W("[clue] config inject " + s.Id + " EX " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        private static int DescId(int id)
        {
            switch (id)
            {
                case 1001: case 1002: return 320210;
                case 1003: return 10030;
                case 1004: return 10040;
                case 1005: return 10050;
                default: return 0;
            }
        }

        private static void SetPrivate(object obj, string field, object value)
        {
            FieldInfo f = obj.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) throw new Exception("field " + field + " not found");
            f.SetValue(obj, value);
        }

        public static void Reset()
        {
            EnsureStates();
            foreach (State s in _states) { s.Left = s.Count; s.Complete = false; }
            _missionCompletions = 0;
            _installed = false;
            _starWarned = false;
            _clue3DeferLogged = false;
        }

        // Push all five clues in Accept state AFTER the room is RUNNING. BattleLogic's
        // OnClueNotifyS2C handler drops anything dispatched before that, so wait for the
        // state instead of losing the initial five notifications.
        public static async UniTask SendInitial()
        {
            EnsureStates();
            for (int i = 0; i < 240; i++)
            {
                RoomLogic room = SimpleSingletonProvider<GameLogicManager>.inst.room;
                if (room != null && room.roomController != null
                    && room.roomController.roomStateType == RoomStateType.RUNNING) break;
                if (i == 0) PveLog.W("[clue] waiting for room RUNNING before sending the five initial ClueNotifyS2C");
                await UniTask.DelayFrame(1);
            }
            PveLog.W("[clue] global clue missions installed total=" + Total
                + " (1004 star sum / 1005 includes HP0 heroes)");
            foreach (State s in _states) await Send(s, "initial");
            try { SimpleSingletonProvider<GameLogicManager>.inst.battle.signal.clueChange.Dispatch(); }
            catch (Exception e) { PveLog.W("[clue] initial UI dispatch EX " + e.GetType().Name + " " + e.Message); }
            PveLog.W("[clue] initial ClueNum=" + Completed + "/" + Total
                + " (UIBattleInfo_Com_Clue shows n/" + Total + ")");
        }

        public static async UniTask OnKillMonster(int monsterId)
        {
            EnsureStates();
            if (monsterId == 1067) await Advance(1001, 1, "killed 1067");
            else if (monsterId == 1068) await Advance(1002, 1, "killed 1068");
        }

        public static async UniTask OnMissionCompleted(int missionId)
        {
            EnsureStates();
            _missionCompletions++;
            PveLog.W("[clue] map mission " + missionId + " completed; count=" + _missionCompletions + "/3 for clue 1003");
            if (_missionCompletions >= 3) await Advance(1003, 1, "3 map missions completed");
        }

        // 1005: every hero is scanned, including HP 0 heroes. Dead heroes keep their crime
        // stacks and must not be skipped (user/R6 requirement).
        public static async UniTask OnCrimeChanged(string why)
        {
            EnsureStates();
            int max = 0;
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            for (int i = 0; i < heroes.Count; i++)
            {
                int c = PveData.Clue(heroes[i].player.Id);
                if (c > max) max = c;
            }
            PveLog.W("[clue] 1005 check max hero crime=" + max + "/4 (" + why + ")");
            if (max < 4) return;
            bool wasRevealed = PveWorld.Revealed;
            await Complete(Find(1005), "any hero crime>=4");
            await ApplyPostRevealPenalty(wasRevealed, "1005");
        }

        // 1004: sum of every hero's in-game Property.level (0..3 each, 4 seats => max 12).
        // Recompute at every star change and at round start.
        public static async UniTask RecomputeStarSum(string why)
        {
            EnsureStates();
            int sum = 0;
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            for (int i = 0; i < heroes.Count; i++)
            {
                BattlePlayerData h = heroes[i];
                if (h == null || h.Property == null || h.Property.level == null) continue;
                sum += h.Property.level.Value;
            }
            State s = Find(1004);
            if (s == null) return;
            if (s.Complete)
            {
                PveLog.W("[clue] 1004 already complete; star sum=" + sum + " (" + why + ")");
                return;
            }
            int left = Mathf.Max(0, s.Count - sum);
            bool changed = left != s.Left;
            s.Left = left;
            if (!_starWarned)
            {
                _starWarned = true;
                PveLog.W("[clue] 1004 role-star source = sum of BattlePlayerData.Property.level over all "
                    + heroes.Count + " heroes; single hero caps at 3 (official single-player cannot reach 7)");
            }
            PveLog.W("[clue] 1004 star sum=" + sum + "/7 left=" + left + " (" + why + ")");
            if (sum >= s.Count)
            {
                bool wasRevealed = PveWorld.Revealed;
                await Complete(s, "team star sum " + sum);
                await ApplyPostRevealPenalty(wasRevealed, "1004");
            }
            else if (changed)
            {
                await Send(s, why);
            }
        }

        private static State Find(int id)
        {
            foreach (State s in _states) if (s.Id == id) return s;
            return null;
        }

        // 1001/1002/1003: decrement remaining and complete at 0.
        private static async UniTask Advance(int clueId, int by, string why)
        {
            EnsureStates();
            State s = Find(clueId);
            if (s == null || s.Complete) return;
            bool wasRevealed = PveWorld.Revealed;
            s.Left = Mathf.Max(0, s.Left - by);
            PveLog.W("[clue] " + s.Id + " " + (s.Count - s.Left) + "/" + s.Count + " (" + why + ")");
            if (s.Left > 0)
            {
                await Send(s, why);
                return;
            }
            await Complete(s, why);
            // If the reveal happened while completing THIS clue, Reveal() already settled
            // all collected clues (including this one). Only a clue collected AFTER the
            // reveal applies the single-clue penalty. This removes the old double count on
            // the 4th clue (official D3: 5 clues = 100 damage, not 120).
            await ApplyPostRevealPenalty(wasRevealed, "clue " + s.Id);
        }

        private static async UniTask ApplyPostRevealPenalty(bool wasRevealed, string why)
        {
            if (!wasRevealed) return;
            if (!PveWorld.Revealed) return;
            await PveMonsterHooks.ApplyCluePenalty(1, why + " after reveal");
        }

        private static async UniTask Complete(State s, string why)
        {
            if (s == null || s.Complete) return;
            s.Left = 0;
            s.Complete = true;
            await Send(s, why);
            PveLog.W("[clue] " + s.Id + " COMPLETE, ClueNum=" + Completed + "/" + Total);

            // 12-08 update, STRPVEMission 10099: "收集1个线索后，获得筹码【未解的形态】".
            // All hero datas, including a hero temporarily at HP 0.
            if (Completed == 1)
            {
                PveLog.W("[clue] 1 clue -> grant 50097 to all four heroes");
                List<BattlePlayerData> all = PveBoard.AllHeroes();
                for (int i = 0; i < all.Count; i++)
                    await PveRelics.Grant(all[i].player.Id, PveRelics.UnsolvedForm, "clue 1: 未解的形态 (all heroes)");
            }

            // 10099: clue 3 relic transform. B1 runs a four-seat local draft at round end
            // (PveRelicContend): 50097 keeps its SelectRelics record, only its 5009701
            // effect is removed; the four seats each get a different 50098-50101 variant.
            if (Completed == 3 && !_clue3DeferLogged)
            {
                _clue3DeferLogged = true;
                PveLog.W("[clue] ClueNum=3 -> clue-3 transform pending; four-seat LOCAL DRAFT will run"
                    + " at round end (50097 record kept, effect removed; not an official 5413 vote)");
            }

            if (Completed == 2)
                PveLog.W("[clue] ClueNum=2 reached -> 1068 不死之躯 revive disabled from now on");

            // 106713: reveal at ClueNum>=4 (or round>=8 handled at round start).
            if (Completed >= 4) await PveMonsterAI.CheckReveal("ClueNum=" + Completed);
        }

        private static MapMissionTarget BuildTarget(State s)
        {
            MapMissionTarget t = new MapMissionTarget
            {
                // Config keys are PVEMissionTargetType; the proto enum has different
                // member names but the client UI reads title/count from the config, so the
                // raw numeric value is kept here (documented in the report).
                TargetType = (MapMissionTarget.Types.Type)s.TargetType
            };
            if (s.Id == 1005)
            {
                // type 7 has no GetTargetCountByMissionTargetConfigs branch -> the client
                // denominator is fixed at 1; encode 0/1 to avoid "-3/1".
                t.TargetNum = s.Complete ? 0 : 1;
            }
            else
            {
                t.TargetNum = s.Left;
            }
            for (int i = 0; i < s.TargetIds.Length; i++) t.TargetId.Add(s.TargetIds[i]);
            return t;
        }

        private static async UniTask Send(State s, string why)
        {
            try
            {
                Clue clue = new Clue { ClueId = s.Id, State = s.Complete ? Clue.Types.State.Complete : Clue.Types.State.Accept };
                clue.Targets.Add(BuildTarget(s));
                await MonoSingletonProvider<NetManager>.inst.RPC.ClueNotifyS2C
                    .OnClueNotifyS2CServerCallBackAsync(new ClueNotifyS2C { Clue = clue }, 0, isDispatch: true);
                PveLog.W("[clue] notify " + s.Id + " state=" + clue.State + " targetNum="
                    + clue.Targets[0].TargetNum + " (" + why + ")");
            }
            catch (Exception e)
            {
                PveLog.W("[clue] notify " + s.Id + " EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }
}