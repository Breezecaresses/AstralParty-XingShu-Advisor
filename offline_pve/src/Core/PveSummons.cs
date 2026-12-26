using System;
using System.Collections.Generic;
using Core;
using Core.Tutorial;
using Core.Tutorial.Buff;
using Core.Tutorial.Tools;
using Core.Unit;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UnityEngine;

namespace JxpdPve
{
    // ------------------------------------------------------------------
    // Local land-summon layer for 82016.
    //
    // The client already contains the complete Summon pipeline:
    //   Room.LandBuffs{landId -> BuffArray} -> SummonLogic.UpdateSummonData ->
    //   Summon -> EffectManager / SummonInstance_*.
    // The old local room never wrote that table, so no summon could ever appear.
    // This module owns the missing "server side": it keeps one local metadata
    // record per land summon, mirrors it into Room.LandBuffs, and refreshes the
    // original SummonLogic whenever the set changes.
    //
    // PVE ids (verified in Summon.bytes / STRSummon / Skill.json):
    //   11111 shadow  (Pve active 11102 and passive 11111 query the alias 22222)
    //   12912 tentacle (PVP uses 12911; PVE passive/active are 12912)
    //   13012 gourd    (PVP 13011 has no attack buff; PVE 13002 grants 1301205)
    //   13013 wine     (gain used by 13012 after 金鲤化龙; grants 1301207)
    // ------------------------------------------------------------------
    public static class PveSummons
    {
        public const int ShadowSummonId = 22222;
        public const int ShadowConfigId = 11111;
        public const int ShadowBuffId = 1111103;
        public const int TentacleSummonId = 12912;
        public const int TentacleBuffId = 1291203;
        public const int MarkBuffId = 1291202;
        public const int GourdSummonId = 13012;
        public const int GourdBuffId = 1301204;
        public const int GourdAtkBuffId = 1301205;
        public const int WineSummonId = 13013;
        public const int WineBuffId = 1301206;
        public const int WineAtkBuffId = 1301207;
        public const int CounterBuffId = 10008;
        public const int GoldenScaleBuffId = 1301202;
        public const int GoldenDragonBuffId = 1301203;
        public const int AwakenBuffId = 1261201;

        private const string KindShadow = "shadow";
        private const string KindTentacle = "tentacle";
        private const string KindGourd = "gourd";

        private class Entry
        {
            public long Uid;
            public int LandId;
            public int SummonId;
            public int BuffId;
            public string Kind;
            public long Owner;
            public int ExpireRound; // 0 = permanent / removed by trigger
            public int KeepRound;
        }

        private class TimedBuff
        {
            public long Uid;
            public long PlayerId;
            public int BuffId;
            public int ExpireRound;
            public int Atk;
            public string Why;
        }

        private static readonly Dictionary<long, Entry> Entries = new Dictionary<long, Entry>();
        private static readonly Dictionary<long, List<int>> MarkExpiries = new Dictionary<long, List<int>>();
        private static readonly Dictionary<long, int> NextMovePenalty = new Dictionary<long, int>();
        private static readonly List<TimedBuff> Timed = new List<TimedBuff>();
        private static readonly HashSet<int> Region = new HashSet<int>();
        private static readonly Dictionary<long, int> GoldenStacks = new Dictionary<long, int>();
        private static readonly Dictionary<long, bool> GoldenDragon = new Dictionary<long, bool>();
        private static readonly Dictionary<long, int> ExtraMoves = new Dictionary<long, int>();
        private static readonly List<long> CardSourceStack = new List<long>();

        private static long _regionOwner;
        private static int _regionPlacedRound;
        private static bool _active;
        private static bool _refreshBusy;
        private static bool _refreshDirty;
        private static bool _inMarkBonus;

        public static bool Active { get { return _active; } }

        // ---------------- lifecycle ----------------

        public static void Reset()
        {
            Entries.Clear();
            MarkExpiries.Clear();
            NextMovePenalty.Clear();
            Timed.Clear();
            Region.Clear();
            GoldenStacks.Clear();
            GoldenDragon.Clear();
            ExtraMoves.Clear();
            CardSourceStack.Clear();
            _regionOwner = 0L;
            _regionPlacedRound = 0;
            _refreshBusy = false;
            _refreshDirty = false;
            _inMarkBonus = false;
            _active = true;
            EnsureShadowAlias();
        }

        private static void EnsureShadowAlias()
        {
            try
            {
                if (StaticConfigure.Summon == null || !StaticConfigure.Summon.InfoDict.ContainsKey(ShadowConfigId)) return;
                if (!StaticConfigure.Summon.InfoDict.ContainsKey(ShadowSummonId))
                {
                    SummonInfoConfigure clone = StaticConfigure.Summon.InfoDict[ShadowConfigId].Clone();
                    StaticConfigure.Summon.InfoDict.Add(ShadowSummonId, clone);
                    PveLog.W("[summon] alias " + ShadowSummonId + " -> " + ShadowConfigId + " installed");
                }
            }
            catch (Exception e) { PveLog.W("[summon] alias EX " + e.GetType().Name + " " + e.Message); }
        }

        private static RoomInfo RoomInfo() { return SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo; }
        private static Room Room() { RoomInfo ri = RoomInfo(); return ri == null ? null : ri.info; }
        private static int Round() { RoomInfo ri = RoomInfo(); return ri == null ? 0 : ri.Round; }

        private static void ScheduleRefresh()
        {
            if (!_active) return;
            if (_refreshBusy) { _refreshDirty = true; return; }
            RefreshLoop().Forget();
        }

        private static async UniTask RefreshLoop()
        {
            _refreshBusy = true;
            try
            {
                do
                {
                    _refreshDirty = false;
                    GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                    RoomInfo ri = glm == null || glm.room == null ? null : glm.room.curRoomInfo;
                    if (glm == null || glm.battle == null || glm.battle.summon == null || ri == null || ri.info == null) break;
                    await glm.battle.summon.UpdateSummonData(ri.info, false);
                } while (_refreshDirty);
            }
            catch (Exception e) { PveLog.W("[summon] refresh EX " + e.GetType().Name + " " + e.Message); }
            finally
            {
                _refreshBusy = false;
                if (_refreshDirty) ScheduleRefresh();
            }
        }

        // ---------------- land buff mirror ----------------

        private static void EnsureLandBuff(Entry e)
        {
            try
            {
                Room room = Room();
                if (room == null) return;
                BuffArray arr;
                if (!room.LandBuffs.TryGetValue(e.LandId, out arr) || arr == null)
                {
                    arr = new BuffArray();
                    room.LandBuffs[e.LandId] = arr;
                }
                arr.Buffs[e.Uid] = new Buff
                {
                    UniqueId = e.Uid,
                    BuffId = e.BuffId,
                    KeepRound = e.KeepRound,
                    NodeId = e.LandId,
                    PlayerId = e.Owner,
                    Source = new buff_source { S = buff_source.Types.source.Summon, Id = e.SummonId }
                };
            }
            catch (Exception e2) { PveLog.W("[summon] land buff mirror EX " + e2.GetType().Name + " " + e2.Message); }
        }

        private static void RemoveLandBuff(long uid, Entry e)
        {
            try
            {
                Room room = Room();
                if (room == null) return;
                BuffArray arr;
                if (room.LandBuffs.TryGetValue(e.LandId, out arr) && arr != null)
                {
                    arr.Buffs.Remove(uid);
                    if (arr.Buffs.Count == 0) room.LandBuffs.Remove(e.LandId);
                }
            }
            catch (Exception e2) { PveLog.W("[summon] land buff remove EX " + e2.GetType().Name + " " + e2.Message); }
        }

        private static long AddMeta(int landId, int summonId, int buffId, string kind, long owner, int expireRound, int keepRound)
        {
            long uid = UIDGenerator.NextUID();
            Entry e = new Entry
            {
                Uid = uid,
                LandId = landId,
                SummonId = summonId,
                BuffId = buffId,
                Kind = kind,
                Owner = owner,
                ExpireRound = expireRound,
                KeepRound = keepRound
            };
            Entries[uid] = e;
            EnsureLandBuff(e);
            PveLog.W("[summon] add " + kind + " land=" + landId + " summon=" + summonId
                + " buff=" + buffId + " uid=" + uid + " owner=" + owner + " expire=" + expireRound);
            return uid;
        }

        private static bool RemoveMeta(long uid, bool refresh)
        {
            Entry e;
            if (!Entries.TryGetValue(uid, out e)) return false;
            Entries.Remove(uid);
            RemoveLandBuff(uid, e);
            if (refresh) ScheduleRefresh();
            return true;
        }

        private static List<Entry> EntriesAt(int landId, string kind)
        {
            List<Entry> list = new List<Entry>();
            foreach (KeyValuePair<long, Entry> kv in Entries)
            {
                if (kv.Value.LandId == landId && (kind == null || kv.Value.Kind == kind)) list.Add(kv.Value);
            }
            return list;
        }

        private static List<Entry> EntriesOfKind(string kind)
        {
            List<Entry> list = new List<Entry>();
            foreach (KeyValuePair<long, Entry> kv in Entries)
            {
                if (kv.Value.Kind == kind) list.Add(kv.Value);
            }
            return list;
        }

        // ---------------- placement ----------------

        public static void PlaceShadow(int landId, long owner, string why)
        {
            try
            {
                EnsureShadowAlias();
                int r = Round();
                AddMeta(landId, ShadowSummonId, ShadowBuffId, KindShadow, owner, r + 1, 2);
                PveLog.W("[summon] shadow placed at " + landId + " for " + owner + " (" + why + ")");
                ScheduleRefresh();
            }
            catch (Exception e) { PveLog.W("[summon] shadow EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void PlaceTentacle(int landId, long owner, string why)
        {
            try
            {
                if (EntriesAt(landId, KindTentacle).Count > 0)
                {
                    PveLog.W("[summon] tentacle already at " + landId + " (" + why + ")");
                    return;
                }
                AddMeta(landId, TentacleSummonId, TentacleBuffId, KindTentacle, owner, 0, 0);
                PveLog.W("[summon] tentacle placed at " + landId + " for " + owner + " (" + why + ")");
                ScheduleRefresh();
            }
            catch (Exception e) { PveLog.W("[summon] tentacle EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void PlaceGourd(int landId, bool wine, long owner, string why)
        {
            try
            {
                List<Entry> old = EntriesAt(landId, KindGourd);
                for (int i = 0; i < old.Count; i++) RemoveMeta(old[i].Uid, false);
                AddMeta(landId, wine ? WineSummonId : GourdSummonId,
                    wine ? WineBuffId : GourdBuffId, KindGourd, owner, 0, 0);
                PveLog.W("[summon] " + (wine ? "wine" : "gourd") + " placed at " + landId
                    + " by " + owner + " (" + why + ")");
                ScheduleRefresh();
            }
            catch (Exception e) { PveLog.W("[summon] gourd EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- hero active integration ----------------

        public static void Do13002(BattlePlayerData self, int landId)
        {
            try
            {
                long me = self.player.Id;
                bool wine = HasGoldenDragon(me);
                PlaceGourd(landId, wine, me, "13002 把酒言欢");
                AddCounter(me, 1, 13002, "13002 自身获得1层反击");
                PvePlayerSkills.Tip("把酒言欢：在" + landId + "放置" + (wine ? "仙酿" : "葫芦饮") + "，自身获得1层反击");
            }
            catch (Exception e) { PveLog.W("[summon] 13002 EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Do12902(BattlePlayerData self, int landId)
        {
            try
            {
                long me = self.player.Id;
                int r = Round();
                PlaceTentacle(landId, me, "12902 魔域转化");
                Region.Clear();
                for (int land = 0; land < PveBoard82016.LandCount; land++)
                {
                    if (PveBoard.Distance(landId, land) <= 2) Region.Add(land);
                }
                _regionOwner = me;
                _regionPlacedRound = r;
                PveLog.W("[summon] 12902 region center=" + landId + " lands=" + Region.Count + " expireRound=" + (r + 1));
                ActivateTentaclesInRegion("12902 魔域转化");
                PvePlayerSkills.Tip("魔域转化：生成魔渊触须并转化" + Region.Count + "个地块为魔渊区域");
            }
            catch (Exception e) { PveLog.W("[summon] 12902 EX " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask Do11102(BattlePlayerData self, List<long> targets)
        {
            try
            {
                long me = self.player.Id;
                long targetUid = targets != null && targets.Count > 0 ? targets[0] : 0L;
                int landId = -1;
                try
                {
                    LandBuffData lb;
                    if (targetUid != 0 && SimpleSingletonProvider<GameLogicManager>.inst.battle.summon.TryGetLandBuff(targetUid, out lb) && lb != null)
                        landId = lb.LandId;
                }
                catch { }
                Entry targetEntry;
                if (landId < 0 && Entries.TryGetValue(targetUid, out targetEntry)) landId = targetEntry.LandId;
                if (landId < 0)
                {
                    PveLog.W("[summon] 11102 target shadow missing " + targetUid);
                    return;
                }

                List<Entry> shadows = EntriesOfKind(KindShadow);
                int count = shadows.Count;
                for (int i = 0; i < shadows.Count; i++) RemoveMeta(shadows[i].Uid, false);
                ScheduleRefresh();

                if (self.CharacterInst != null && self.CharacterInst.standLand != null)
                {
                    int from = self.CharacterInst.standLand.Id;
                    RepeatedField<int> fronts = new RepeatedField<int>();
                    UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
                    if (land != null)
                        foreach (int id in land.AdjacencyLandIds) fronts.Add(id);
                    if (fronts.Count == 0 && from != 0) fronts.Add(from);
                    self.CharacterInst.SendCharacter(landId, fronts);
                    SimpleSingletonProvider<GameLogicManager>.inst.battle.DeployPlayers(self.CharacterInst, false);
                    PveLog.W("[summon] 11102 teleported " + me + " " + from + " -> " + landId);
                }

                if (count > 0)
                {
                    await PveData.AddAttr(me, count, 0, "11102 吸收" + count + "个影子");
                    PvePlayerSkills.ArmTempAttr(me, count, 0);
                    PveBuff.Insert(me, 1110201, count, 11102, 1).Forget();
                    PveLog.W("[summon] 11102 absorbed " + count + " shadow(s) -> atk +" + count + " this round");
                    PvePlayerSkills.Tip("暗影融合：传送并吸收" + count + "个影子，攻击+" + count + "（本回合）");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[summon] 11102 EX " + e.GetType().Name + " " + e.Message);
                PveLog.W(e.StackTrace);
            }
        }

        // ---------------- movement hooks ----------------

        public static void BeforeMove(MoveS2C model)
        {
            if (!_active || model == null || model.NodeIds == null || model.NodeIds.Count == 0) return;
            try
            {
                BattlePlayerData pd = PveData.PD(model.PlayerId);
                if (pd == null) return;

                // 13002 gourd: passing over it forces the move to end there.
                int cut = -1;
                for (int i = 0; i < model.NodeIds.Count; i++)
                {
                    if (EntriesAt(model.NodeIds[i], KindGourd).Count > 0) { cut = i; break; }
                }
                if (cut >= 0)
                {
                    while (model.NodeIds.Count > cut + 1) model.NodeIds.RemoveAt(model.NodeIds.Count - 1);
                    model.End = true;
                    TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                    gm.UpdateMovePoint(0);
                    PveLog.W("[summon] gourd forces stop: pid=" + model.PlayerId + " path truncated at "
                        + model.NodeIds[model.NodeIds.Count - 1] + " (cut index " + cut + ")");
                }

                // 12902 魔渊区域: monsters that enter the region get next-move -2.
                if (pd.characterType == CharacterType.Monster)
                {
                    int from = pd.CharacterInst != null && pd.CharacterInst.standLand != null
                        ? pd.CharacterInst.standLand.Id : -1;
                    CheckRegionEntry(pd, from, model.NodeIds, "MoveS2C");
                }
            }
            catch (Exception e) { PveLog.W("[summon] before move EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void AfterMove(MoveS2C model)
        {
            if (!_active || model == null || model.NodeIds == null || model.NodeIds.Count == 0) return;
            try
            {
                BattlePlayerData pd = PveData.PD(model.PlayerId);
                if (pd == null) return;
                int landId = model.NodeIds[model.NodeIds.Count - 1];

                // 13002 / 13012 gourd or wine: trigger on the tile where the move ended.
                List<Entry> gourds = EntriesAt(landId, KindGourd);
                for (int i = 0; i < gourds.Count; i++) TriggerGourd(gourds[i], pd, "MoveS2C");

                // 11111 shadow: monsters that end their move on a shadow take 1 damage
                // per shadow placed there.
                if (pd.characterType == CharacterType.Monster)
                {
                    List<Entry> shadows = EntriesAt(landId, KindShadow);
                    if (shadows.Count > 0 && pd.Property != null && pd.Property.HP.Value > 0)
                    {
                        PveLog.W("[summon] shadow stop: monster " + pd.player.Id + " land=" + landId
                            + " shadows=" + shadows.Count + " -> damage " + shadows.Count);
                        PveData.Damage(pd.player.Id, shadows.Count, "11111 影子停留伤害").Forget();
                    }
                }
            }
            catch (Exception e) { PveLog.W("[summon] after move EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void CheckRegionEntry(BattlePlayerData pd, int fromLand, RepeatedField<int> path, string why)
        {
            if (pd == null || pd.characterType != CharacterType.Monster || Region.Count == 0 || path == null) return;
            int prev = fromLand;
            int hits = 0;
            for (int i = 0; i < path.Count; i++)
            {
                int n = path[i];
                if (Region.Contains(n) && !Region.Contains(prev)) hits++;
                prev = n;
            }
            if (hits > 0)
            {
                int old;
                NextMovePenalty.TryGetValue(pd.player.Id, out old);
                NextMovePenalty[pd.player.Id] = old + 2 * hits;
                PveLog.W("[summon] region entered by monster " + pd.player.Id + " path from " + fromLand
                    + " hits=" + hits + " -> next move -" + (2 * hits) + " (" + why + ")");
            }
        }

        public static void CheckRegionEntry(long pid, int fromLand, int toLand, string why)
        {
            if (!_active) return;
            BattlePlayerData pd = PveData.PD(pid);
            if (pd == null) return;
            RepeatedField<int> path = new RepeatedField<int>();
            path.Add(toLand);
            CheckRegionEntry(pd, fromLand, path, why);
        }

        public static int ConsumeMovePenalty(long pid)
        {
            int v;
            if (!NextMovePenalty.TryGetValue(pid, out v)) return 0;
            NextMovePenalty.Remove(pid);
            if (v > 0) PveLog.W("[summon] monster " + pid + " consumes next-move penalty -" + v);
            return v;
        }

        public static void OnTurnStart(long pid)
        {
            if (!_active) return;
            try
            {
                if (_regionOwner != 0 && _regionOwner == pid && Round() > _regionPlacedRound)
                {
                    PveLog.W("[summon] 12902 region expires at owner " + pid + " turn start (round=" + Round()
                        + ", placed=" + _regionPlacedRound + ")");
                    Region.Clear();
                    _regionOwner = 0;
                    _regionPlacedRound = 0;
                }
            }
            catch (Exception e) { PveLog.W("[summon] turn start EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- round hooks ----------------

        public static void OnRoundStart(int round)
        {
            if (!_active) return;
            try
            {
                // 11111 双生之影: round start, one shadow at 墨影's current land.
                foreach (BattlePlayerData h in PveBoard.Heroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 111) continue;
                    if (!PvePlayerPassives.Has(h, 11111)) continue;
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    PlaceShadow(h.CharacterInst.standLand.Id, h.player.Id, "11111 回合开始");
                }

                // 13012 golden state re-attach after death/ClearBuff.
                foreach (BattlePlayerData h in PveBoard.AllHeroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 130) continue;
                    EnsureGoldenState(h.player.Id);
                }
            }
            catch (Exception e) { PveLog.W("[summon] round start EX " + e.GetType().Name + " " + e.Message); }
        }

        public static async UniTask OnRoundEnd(int round)
        {
            if (!_active) return;
            try
            {
                ExpireMarks(round);
                ExpireTimedBuffs(round);
                int shadowsRemoved = ExpireShadows(round);
                if (shadowsRemoved > 0) ScheduleRefresh();

                // 12912 触须深渊: at round end, create a tentacle at 赛克斯's land and
                // activate every tentacle within 3 lands.
                foreach (BattlePlayerData h in PveBoard.Heroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 129) continue;
                    if (!PvePlayerPassives.Has(h, 12912)) continue;
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    int land = h.CharacterInst.standLand.Id;
                    PveLog.W("[summon] 12912 round end: spawn/activate for " + h.player.Id + " land=" + land);

                    // The spawn itself needs the client to create the summon; activate by
                    // geometry afterwards (the new tentacle is in the dictionary immediately).
                    PlaceTentacle(land, h.player.Id, "12912 回合结束");
                    await UniTask.Delay(50);
                    ActivateTentaclesWithin(land, 3, "12912 触须深渊");
                }
            }
            catch (Exception e)
            {
                PveLog.W("[summon] round end EX " + e.GetType().Name + " " + e.Message);
                PveLog.W(e.StackTrace);
            }
        }

        private static int ExpireShadows(int round)
        {
            List<long> remove = new List<long>();
            foreach (KeyValuePair<long, Entry> kv in Entries)
            {
                if (kv.Value.Kind == KindShadow && kv.Value.ExpireRound > 0 && round >= kv.Value.ExpireRound)
                    remove.Add(kv.Key);
            }
            for (int i = 0; i < remove.Count; i++)
            {
                Entry e = Entries[remove[i]];
                PveLog.W("[summon] shadow expires land=" + e.LandId + " uid=" + e.Uid + " round=" + round);
                RemoveMeta(remove[i], false);
            }
            return remove.Count;
        }

        private static void ExpireTimedBuffs(int round)
        {
            List<TimedBuff> due = new List<TimedBuff>();
            for (int i = 0; i < Timed.Count; i++) if (round >= Timed[i].ExpireRound) due.Add(Timed[i]);
            for (int i = 0; i < due.Count; i++)
            {
                TimedBuff t = due[i];
                PveLog.W("[summon] timed buff expires uid=" + t.Uid + " buff=" + t.BuffId + " player=" + t.PlayerId
                    + " round=" + round);
                PveBuff.RemoveByUid(t.PlayerId, t.Uid, "timed buff expired").Forget();
            }
        }

        // ---------------- gourd ----------------

        private static void TriggerGourd(Entry e, BattlePlayerData triggerer, string why)
        {
            try
            {
                if (e == null || triggerer == null) return;
                bool wine = e.SummonId == WineSummonId;
                long pid = triggerer.player.Id;
                PveLog.W("[summon] gourd trigger: " + (wine ? "wine" : "gourd") + " land=" + e.LandId
                    + " by " + pid + " (" + why + ")");
                RemoveMeta(e.Uid, true);

                PveData.Heal(pid, wine ? 3 : 2, "13002 " + (wine ? "仙酿" : "葫芦饮") + "回血").Forget();

                int atk = wine ? 4 : 3;
                ApplyTimedAtk(pid, wine ? WineAtkBuffId : GourdAtkBuffId, atk,
                    wine ? "13002 仙酿攻击+" + atk : "13002 葫芦饮攻击+" + atk).Forget();

                // 13012: any character triggering gourd/wine gives 天川苍鲤 one counter.
                foreach (BattlePlayerData h in PveBoard.Heroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 130) continue;
                    if (!PvePlayerPassives.Has(h, 13012)) continue;
                    AddCounter(h.player.Id, 1, 13012, "13012 任意角色触发葫芦饮/仙酿");
                }

                // 13013: if 真梦梓 triggered it and 苍鲤 has this passive, 真梦梓 gains
                // 1 Awakening (1261201); reaching 8 also grants 1261204.
                if (triggerer.player.Hero.HeroId == 126)
                {
                    bool has13013 = false;
                    foreach (BattlePlayerData h in PveBoard.Heroes())
                    {
                        if (h == null || h.player == null || h.player.Hero.HeroId != 130) continue;
                        if (PvePlayerPassives.Has(h, 13013)) { has13013 = true; break; }
                    }
                    if (has13013) GiveAwakening(pid, 1, "13013 真梦梓触发" + (wine ? "仙酿" : "葫芦饮"));
                }

                if (wine)
                {
                    // 仙酿 "停留结算后触发1次疾行". The actual extra move is executed by
                    // PveCoopTurnLoop after the current stop resolves.
                    int old;
                    ExtraMoves.TryGetValue(pid, out old);
                    ExtraMoves[pid] = old + 1;
                    PveLog.W("[summon] wine grants one extra move to " + pid);
                }
            }
            catch (Exception ex) { PveLog.W("[summon] gourd trigger EX " + ex.GetType().Name + " " + ex.Message); }
        }

        private static void GiveAwakening(long pid, int n, string why)
        {
            try
            {
                int cur = PveSkillExtra.BuffProgress(pid, AwakenBuffId);
                int now = cur + n;
                PveSkillExtra.AddBuffStack(pid, AwakenBuffId, n, 13013, 0).Forget();
                PveLog.W("[summon] " + why + " -> " + AwakenBuffId + " " + cur + " -> " + now);
                BattlePlayerData pd = PveData.PD(pid);
                if (now >= 8 && pd != null && (pd.buffContainer == null || !pd.buffContainer.Contain(1261204)))
                {
                    PveBuff.Insert(pid, 1261204, 1, 13013, 0).Forget();
                    PvePlayerPassives.ConvertAwakenedCards(pid, "13013 觉醒8层");
                    PveLog.W("[summon] " + AwakenBuffId + " reached 8 -> 1261204 for " + pid);
                }
            }
            catch (Exception e) { PveLog.W("[summon] awakening EX " + e.GetType().Name + " " + e.Message); }
        }

        private static async UniTask ApplyTimedAtk(long pid, int buffId, int atk, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return;
                int round = Round();
                SummonAtkBuffRemoveModule mod = new SummonAtkBuffRemoveModule { Atk = atk, Why = why };
                Buff b = await PveBuff.InsertGet(pid, buffId, 1, 13002, 0, mod);
                if (b == null)
                {
                    PveLog.W("[summon] timed buff " + buffId + " failed to insert; atk bonus skipped for " + pid);
                    return;
                }
                Timed.Add(new TimedBuff { Uid = b.UniqueId, PlayerId = pid, BuffId = buffId,
                    ExpireRound = round + 1, Atk = atk, Why = why });
                await PveData.AddAttr(pid, atk, 0, why);
                PveLog.W("[summon] timed buff " + buffId + " uid=" + b.UniqueId + " applied to " + pid
                    + " atk+" + atk + " expireRound=" + (round + 1));
            }
            catch (Exception e) { PveLog.W("[summon] timed atk EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void ForgetTimedBuff(long uid)
        {
            for (int i = Timed.Count - 1; i >= 0; i--)
                if (Timed[i].Uid == uid) Timed.RemoveAt(i);
        }

        // ---------------- tentacles ----------------

        private static void ActivateTentaclesInRegion(string why)
        {
            List<Entry> all = EntriesOfKind(KindTentacle);
            for (int i = 0; i < all.Count; i++)
            {
                if (!Region.Contains(all[i].LandId)) continue;
                ActivateTentacle(all[i], why);
            }
        }

        private static void ActivateTentaclesWithin(int centerLand, int range, string why)
        {
            List<Entry> all = EntriesOfKind(KindTentacle);
            for (int i = 0; i < all.Count; i++)
            {
                if (PveBoard.Distance(centerLand, all[i].LandId) > range) continue;
                ActivateTentacle(all[i], why);
            }
        }

        private static void ActivateTentacle(Entry e, string why)
        {
            try
            {
                PveLog.W("[summon] tentacle at land " + e.LandId + " activates (" + why + ")");
                foreach (BattlePlayerData m in PveBoard.Monsters())
                {
                    if (m == null || m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                    if (PveBoard.Distance(e.LandId, m.CharacterInst.standLand.Id) > 2) continue;
                    int marks = MarkStacks(m.player.Id);
                    int dmg = 1 + marks;
                    PveData.Damage(m.player.Id, dmg, "12912 魔渊触须 1+" + marks + "层渊蚀").Forget();
                    if (IsSlowed(m.player.Id) && m.Property.HP.Value > 0)
                    {
                        ApplyMark(m.player.Id, 1, "12912 触须对减速目标施加印记");
                    }
                }
            }
            catch (Exception ex) { PveLog.W("[summon] activate tentacle EX " + ex.GetType().Name + " " + ex.Message); }
        }

        private static void ApplyMark(long pid, int count, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return;
                int cur = MarkStacks(pid);
                int now = cur + count;
                PveSkillExtra.AddBuffStack(pid, MarkBuffId, count, 12912, 0).Forget();
                List<int> list;
                if (!MarkExpiries.TryGetValue(pid, out list))
                {
                    list = new List<int>();
                    MarkExpiries[pid] = list;
                }
                int exp = Round() + 1;
                for (int i = 0; i < count; i++) list.Add(exp);
                PveLog.W("[summon] 12912 mark " + MarkBuffId + " on " + pid + " " + cur + " -> " + now
                    + " expireRound=" + exp + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[summon] apply mark EX " + e.GetType().Name + " " + e.Message); }
        }

        private static int MarkStacks(long pid) { return PveSkillExtra.BuffProgress(pid, MarkBuffId); }

        private static void ExpireMarks(int round)
        {
            List<long> targets = new List<long>(MarkExpiries.Keys);
            for (int i = 0; i < targets.Count; i++)
            {
                long pid = targets[i];
                List<int> list = MarkExpiries[pid];
                int expired = 0;
                for (int j = list.Count - 1; j >= 0; j--)
                {
                    if (list[j] <= round) { list.RemoveAt(j); expired++; }
                }
                if (expired <= 0) continue;
                int cur = MarkStacks(pid);
                int now = Mathf.Max(0, cur - expired);
                PveLog.W("[summon] mark expires on " + pid + " x" + expired + " " + cur + " -> " + now
                    + " round=" + round);
                if (now <= 0) PveBuff.Remove(pid, MarkBuffId, "12912 印记到期").Forget();
                else PveBuff.UpdateProgress(pid, MarkBuffId, now).Forget();
                if (list.Count == 0) MarkExpiries.Remove(pid);
            }
        }

        public static bool IsSlowed(long pid)
        {
            int v;
            return NextMovePenalty.TryGetValue(pid, out v) && v > 0;
        }

        // ---------------- golden scale / counter ----------------

        public static int CounterStacks(long pid) { return PveSkillExtra.BuffProgress(pid, CounterBuffId); }

        public static void AddCounter(long pid, int count, int sourceId, string why)
        {
            try
            {
                if (count <= 0) return;
                int cur = CounterStacks(pid);
                PveSkillExtra.AddBuffStack(pid, CounterBuffId, count, sourceId, 0).Forget();
                PveLog.W("[summon] counter " + CounterBuffId + " on " + pid + " " + cur + " -> " + (cur + count)
                    + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[summon] add counter EX " + e.GetType().Name + " " + e.Message); }
        }

        private static void ConsumeCounter(long pid, string why)
        {
            try
            {
                int cur = CounterStacks(pid);
                if (cur <= 0) return;
                if (cur <= 1) PveBuff.Remove(pid, CounterBuffId, why).Forget();
                else PveBuff.UpdateProgress(pid, CounterBuffId, cur - 1).Forget();
                PveLog.W("[summon] counter " + CounterBuffId + " consumed on " + pid + " " + cur + " -> "
                    + Mathf.Max(0, cur - 1) + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[summon] consume counter EX " + e.GetType().Name + " " + e.Message); }
        }

        public static bool HasGoldenDragon(long pid)
        {
            bool v;
            if (GoldenDragon.TryGetValue(pid, out v) && v) return true;
            BattlePlayerData pd = PveData.PD(pid);
            return pd != null && pd.buffContainer != null && pd.buffContainer.Contain(GoldenDragonBuffId);
        }

        private static int GoldenStackCount(long pid)
        {
            int v;
            return GoldenStacks.TryGetValue(pid, out v) ? v : 0;
        }

        public static void GrantGoldenScale(long pid, string why)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.player == null || pd.player.Hero.HeroId != 130) return;
                if (!PvePlayerPassives.Has(pd, 13012)) return;
                int cur = GoldenStackCount(pid);
                if (cur >= 4)
                {
                    PveLog.W("[summon] 13012 golden scale already at max 4 (" + why + ")");
                    return;
                }
                int now = cur + 1;
                GoldenStacks[pid] = now;
                bool dragon = HasGoldenDragon(pid);
                if (pd.buffContainer == null || !pd.buffContainer.Contain(GoldenScaleBuffId))
                    PveBuff.Insert(pid, GoldenScaleBuffId, now, 13012, 0).Forget();
                else
                    PveBuff.UpdateProgress(pid, GoldenScaleBuffId, now).Forget();

                // 1301202: every 金鳞 layer grants +1 DEF (max 4).
                PveData.AddAttr(pid, 0, 1, "13012 金鳞每层防御+1").Forget();

                if (dragon)
                {
                    PveData.AddAttr(pid, 1, 0, "13012 金鳞每层攻击+1").Forget();
                }
                else if (now >= 4)
                {
                    GoldenDragon[pid] = true;
                    PveBuff.Insert(pid, GoldenDragonBuffId, 1, 13012, 0).Forget();
                    PveData.AddAttr(pid, now, 0, "13012 金鲤化龙：金鳞攻击+" + now).Forget();
                    PvePlayerSkills.Tip("金鲤化龙：攻击+" + now + "，葫芦饮改为仙酿");
                }
                PveLog.W("[summon] 13012 golden scale " + cur + " -> " + now + " dragon=" + dragon
                    + " def+1" + (now >= 4 || dragon ? ", atk+" + (now >= 4 && !dragon ? now : 1) : "")
                    + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[summon] golden scale EX " + e.GetType().Name + " " + e.Message); }
        }

        private static void EnsureGoldenState(long pid)
        {
            try
            {
                int stacks = GoldenStackCount(pid);
                if (stacks <= 0) return;
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.Property == null || pd.Property.HP.Value <= 0) return;
                if (pd.buffContainer == null || !pd.buffContainer.Contain(GoldenScaleBuffId))
                    PveBuff.Insert(pid, GoldenScaleBuffId, stacks, 13012, 0).Forget();
                else if (PveSkillExtra.BuffProgress(pid, GoldenScaleBuffId) != stacks)
                    PveBuff.UpdateProgress(pid, GoldenScaleBuffId, stacks).Forget();
                bool dragon = HasGoldenDragon(pid);
                if (dragon && (pd.buffContainer == null || !pd.buffContainer.Contain(GoldenDragonBuffId)))
                    PveBuff.Insert(pid, GoldenDragonBuffId, 1, 13012, 0).Forget();
            }
            catch (Exception e) { PveLog.W("[summon] ensure golden EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void OnCounterResolved(long pid, string why)
        {
            try
            {
                GrantGoldenScale(pid, "反击后 (" + why + ")");
                ConsumeCounter(pid, "反击消耗 (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[summon] counter resolved EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- battle hooks ----------------

        public static void OnBattlePre(BattleS2C model)
        {
            if (!_active || model == null || model.Battle == null || !model.Battle.IsEnd) return;
            try
            {
                if (PveCoopInstall.InCounterBattle) return; // do not chain counter battles
                BattleRole atk = model.Battle.Attacker;
                BattleRole def = model.Battle.Defender;
                if (atk == null || def == null) return;
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (d == null || d.characterType != CharacterType.Hero || d.Property == null || d.Property.HP.Value <= 0)
                    return;
                if (!model.Battle.FightBack && CounterStacks(d.player.Id) > 0)
                {
                    model.Battle.FightBack = true;
                    PveLog.W("[summon] defender " + d.player.Id + " has counter stack -> FightBack armed");
                }
            }
            catch (Exception e) { PveLog.W("[summon] battle pre EX " + e.GetType().Name + " " + e.Message); }
        }

        private static bool IsAttackHit(BattleRole atk, BattleRole def)
        {
            if (atk == null || def == null) return false;
            if (!def.Dodge) return true;
            return atk.Point >= def.Point && def.Point != 6;
        }

        public static void OnBattleResolved(BattleS2C model)
        {
            if (!_active || model == null || model.Battle == null || !model.Battle.IsEnd) return;
            try
            {
                BattleRole atk = model.Battle.Attacker;
                BattleRole def = model.Battle.Defender;
                if (atk == null || def == null) return;
                BattlePlayerData a = PveData.PD(atk.PlayerId);
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (a == null || d == null) return;
                bool hit = IsAttackHit(atk, def);

                // 11511 剑气: a real hit by 115 or a successful dodge by 115. Replaces the
                // old "using an attack card" approximation (which could add stacks on a
                // miss and never added them on a dodge).
                if (a.characterType == CharacterType.Hero && a.player.Hero.HeroId == 115
                    && PvePlayerPassives.Has(a, 11511) && hit)
                {
                    PvePlayerSkills.AddSlashFromCombat(a.player.Id, "攻击命中");
                }
                if (!hit && d.characterType == CharacterType.Hero && d.player.Hero.HeroId == 115
                    && PvePlayerPassives.Has(d, 11511))
                {
                    PvePlayerSkills.AddSlashFromCombat(d.player.Id, "闪避成功");
                }

                if (hit && a.characterType == CharacterType.Hero && PvePlayerPassives.Has(a, 11111)
                    && a.player.Hero.HeroId == 111 && a.CharacterInst != null && a.CharacterInst.standLand != null)
                {
                    PlaceShadow(a.CharacterInst.standLand.Id, a.player.Id, "11111 攻击命中");
                }

                if (hit && a.characterType == CharacterType.Hero && a.player.Hero.HeroId == 129
                    && d.characterType == CharacterType.Monster && PvePlayerPassives.Has(a, 12912))
                {
                    ApplyMark(d.player.Id, 1, "12912 自身造成伤害");
                }
            }
            catch (Exception e) { PveLog.W("[summon] battle resolved EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- extra move / card context ----------------

        public static void AddExtraMove(long pid, int count = 1)
        {
            if (count <= 0) return;
            int cur;
            ExtraMoves.TryGetValue(pid, out cur);
            ExtraMoves[pid] = cur + count;
        }

        public static int ConsumeExtraMoves(long pid)
        {
            int v;
            if (!ExtraMoves.TryGetValue(pid, out v)) return 0;
            ExtraMoves.Remove(pid);
            return v;
        }

        public static void BeginCardUse(long pid)
        {
            CardSourceStack.Add(pid);
        }

        public static void EndCardUse()
        {
            if (CardSourceStack.Count > 0) CardSourceStack.RemoveAt(CardSourceStack.Count - 1);
        }

        public static long CurrentCardSource
        {
            get { return CardSourceStack.Count > 0 ? CardSourceStack[CardSourceStack.Count - 1] : 0L; }
        }

        public static void OnMonsterHpLoss(long pid, int loss)
        {
            if (!_active || loss <= 0 || _inMarkBonus) return;
            try
            {
                long src = CurrentCardSource;
                if (src == 0L) return;
                BattlePlayerData sp = PveData.PD(src);
                if (sp == null || sp.player == null || sp.player.Hero.HeroId != 129) return;
                if (!PvePlayerPassives.Has(sp, 12912)) return;
                BattlePlayerData target = PveData.PD(pid);
                if (target == null || target.characterType != CharacterType.Monster || target.Property.HP.Value <= 0) return;
                ApplyMark(pid, 1, "12912 自身造成伤害(卡牌)");
            }
            catch (Exception e) { PveLog.W("[summon] card damage mark EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 12912 渊蚀印记: each stack makes 赛克斯's own PK damage hit +1. The carrier
    // (buff 1291201) sits on hero 129 and has this module on OnPKAttackStart.
    public class SkillTentacleAtkModule : BaseBuffModule
    {
        public override UniTask Apply(Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null) return UniTask.CompletedTask;
                BattlePlayerData ap = PveData.PD(atk.PlayerId);
                BattlePlayerData dp = PveData.PD(def.PlayerId);
                if (ap == null || ap.player == null || ap.player.Hero.HeroId != 129) return UniTask.CompletedTask;
                if (dp == null || dp.characterType != CharacterType.Monster) return UniTask.CompletedTask;
                int marks = PveSkillExtra.BuffProgress(def.PlayerId, PveSummons.MarkBuffId);
                if (marks > 0)
                {
                    atk.Atk += marks;
                    PveLog.W("[passive] 12912 PK attack " + atk.PlayerId + " vs " + def.PlayerId
                        + " -> Atk +" + marks + " (渊蚀印记)");
                }
            }
            catch (Exception e) { PveLog.W("[passive] 12912 PK module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // Rollback of the temporary attack granted by 13002/13012's gourd.
    public class SummonAtkBuffRemoveModule : BaseBuffModule
    {
        public int Atk;
        public string Why;

        public override UniTask Apply(Buff buff)
        {
            try
            {
                PveLog.W("[summon] timed buff remove " + buff.BuffId + " uid=" + buff.UniqueId
                    + " -> atk -" + Atk + " for " + buff.PlayerId);
                PveSummons.ForgetTimedBuff(buff.UniqueId);
                return PveData.AddAttr(buff.PlayerId, -Atk, 0, Why + " 到期");
            }
            catch (Exception e)
            {
                PveLog.W("[summon] timed buff remove EX " + e.GetType().Name + " " + e.Message);
                return UniTask.CompletedTask;
            }
        }
    }
}
