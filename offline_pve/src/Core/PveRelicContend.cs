using System;
using System.Collections.Generic;
using Core.Tutorial;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UI;

namespace JxpdPve
{
    // 82016 clue-3 chip transform ("收集3个线索后，与友方竞争选择筹码【未解的形态】的转变方向").
    //
    // Official evidence (82016 D3 frame34/35, R7):
    //   * Action 5413 RelicContendC2S carries RelicIds = [50098,50099,50100,50101] for all
    //     four seats; 5415/5416/1124/1125 never enter the replay, so the real vote/dice/PK
    //     arbitration is NOT observable;
    //   * each of the four seats ends with a DIFFERENT variant (50100/50101/50098/50099);
    //   * 50097 stays in SelectRelics forever, only its buff 5009701 (move +1) is removed.
    //
    // B1 therefore does NOT fake an official vote. It performs a local sequential draft:
    // P1..P4 each pick one chip from the still-remaining variants in the OFFICIAL
    // RelicWindow (ShowRelicData + local SelectRelicC2S). Every step is logged explicitly as
    // "LOCAL DRAFT (not official 5413 vote/PK)". 50097's record is kept; only its effect is
    // deactivated (RemoveBuffKeepRecord).
    public static class PveRelicContend
    {
        public const int RoundEndHookId = 820162;

        public static bool Active;

        private static readonly HashSet<long> _transformed = new HashSet<long>();
        private static readonly HashSet<long> _noChipWarned = new HashSet<long>();

        public static void Install()
        {
            Active = true;
            PveLog.W("[relic-contend] clue-3 flow = LOCAL four-seat draft (NOT official 5413 vote/PK);"
                + " 50097 record kept, 5009701 effect removed at transform");
        }

        public static void Uninstall()
        {
            Active = false;
        }

        public static void Reset()
        {
            _transformed.Clear();
            _noChipWarned.Clear();
        }

        public static bool AlreadyTransformed(long playerId) { return _transformed.Contains(playerId); }

        // ---------------- round-end trigger (called from the injected mission) ----------------

        public static async UniTask OnRoundEnd(int round)
        {
            try
            {
                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                if (gm != null && gm.TutorialStatus != TutorialStatus.Running)
                {
                    PveLog.W("[relic-contend] skip round " + round + ": run finished (status=" + gm.TutorialStatus + ")");
                    return;
                }
                if (!PveClues.AtLeast(3)) return;

                // All four seats, including HP 0 seats (R6: never scan only the living).
                List<BattlePlayerData> heroes = PveBoard.AllHeroes();
                heroes.Sort(delegate (BattlePlayerData a, BattlePlayerData b)
                {
                    return a.player.ChangeSlot.CompareTo(b.player.ChangeSlot);
                });

                List<BattlePlayerData> participants = new List<BattlePlayerData>();
                for (int i = 0; i < heroes.Count; i++)
                {
                    long pid = heroes[i].player.Id;
                    if (_transformed.Contains(pid)) continue;
                    if (!PveRelics.Owns(pid, PveRelics.UnsolvedForm))
                    {
                        if (_noChipWarned.Add(pid))
                            PveLog.W("[relic-contend] " + PveRelics.PlayerTag(heroes[i])
                                + " does not own 50097 未解的形态 -> not part of this draft (clue-1 grant missing?)");
                        continue;
                    }
                    participants.Add(heroes[i]);
                }
                if (participants.Count == 0)
                {
                    PveLog.W("[relic-contend] round " + round + ": no seat pending transform (all done or no 50097)");
                    return;
                }

                PveLog.W("[relic-contend] round " + round + ": LOCAL DRAFT participants=" + participants.Count
                    + " (not official 5413 vote/PK; candidates=[50098,50099,50100,50101])");

                // Step 1: local sequential draft over the remaining variants. Never repeat
                // an already-owned variant across seats (all four seats in one run).
                List<int> remaining = new List<int>();
                for (int i = 0; i < PveRelics.TransformChoices.Length; i++)
                {
                    int id = PveRelics.TransformChoices[i];
                    bool owned = false;
                    for (int h = 0; h < heroes.Count; h++)
                        if (PveRelics.Owns(heroes[h].player.Id, id)) { owned = true; break; }
                    if (owned)
                    {
                        PveLog.W("[relic-contend] variant " + id + " already owned before the draft -> excluded");
                        continue;
                    }
                    remaining.Add(id);
                }
                PveLog.W("[relic-contend] draft pool=[" + string.Join(",", remaining) + "], per-seat choices follow");

                for (int i = 0; i < participants.Count; i++)
                {
                    long pid = participants[i].player.Id;
                    if (remaining.Count == 0)
                    {
                        PveLog.W("[relic-contend] WARN " + PveRelics.PlayerTag(participants[i])
                            + ": no variant left (fewer candidates than participants) -> no chip granted, not fabricated");
                        continue;
                    }
                    int pick = await PveRelicReward.Draft(pid, remaining, "clue-3 local draft round " + round);
                    if (pick == 0)
                    {
                        PveLog.W("[relic-contend] " + PveRelics.PlayerTag(participants[i])
                            + " made no selection (window closed) -> still pending, retry next round end");
                        continue;
                    }
                    if (!remaining.Contains(pick))
                    {
                        PveLog.W("[relic-contend] pick " + pick + " is not in the remaining pool -> ignored");
                        continue;
                    }
                    remaining.Remove(pick);
                    _transformed.Add(pid);
                    // Official f35: ownership record stays, only the 5009701 effect/buff goes.
                    // Done per seat right after the pick so an aborted draft cannot strip the
                    // effect from a seat that never transformed.
                    await PveRelics.RemoveBuffKeepRecord(pid, PveRelics.UnsolvedForm,
                        "clue-3 transform: remove 5009701 effect only, record kept");
                    PveLog.W("[relic-contend] DRAFT RESULT round " + round + " seat=P"
                        + (participants[i].player.ChangeSlot + 1) + " pid=" + pid + " chip=" + pick
                        + " " + PveRelics.Name(pick) + " (50097 record kept, 5009701 effect removed)");
                }

                PveRelicLedger.Dump("after clue-3 draft round " + round);
            }
            catch (Exception e)
            {
                PveLog.W("[relic-contend] round-end EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    // Fake round-end mission: TutorialBoardMissionManager.OnRoundEnd awaits GrantRewards of
    // every mission, so this runs at the end of each round inside GamePlayManager.RoundEnd.
    // It applies the round-end chip effects (50093 gold) and then the clue-3 draft.
    public class PveRelicContendMission : BaseMapMission
    {
        public override UniTask TryActiveMapMission() { return UniTask.CompletedTask; }

        public override async UniTask GrantRewards()
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room != null
                ? SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo : null;
            int round = room != null ? room.Round : -1;
            await PveRelics.OnRoundEndEffects(round);
            await PveSummons.OnRoundEnd(round);
            await PveRelicContend.OnRoundEnd(round);
        }
    }
}