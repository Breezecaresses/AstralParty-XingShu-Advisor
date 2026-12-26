using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Core;
using Core.Camera;
using Core.Net;
using Core.Scene;
using Core.Tutorial;
using Core.Tutorial.SceneConfig;
using Core.Unit;
using Cysharp.Threading.Tasks;
using GameLogic;
using Google.Protobuf.Collections;
using party.model;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace JxpdPve
{
    public static class PveLog
    {
        private static string _baseDir;
        private static string _path;

        public static string Path
        {
            get
            {
                if (string.IsNullOrEmpty(_path))
                {
                    _path = ResolvePath();
                }
                return _path;
            }
        }

        public static void SetBaseDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            _baseDir = dir;
            _path = System.IO.Path.Combine(dir, "pve.log");
        }

        private static string ResolvePath()
        {
            try
            {
                if (!string.IsNullOrEmpty(_baseDir))
                    return System.IO.Path.Combine(_baseDir, "pve.log");
                string pd = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(pd))
                    return System.IO.Path.Combine(pd, "XingShuOfflinePve", "pve.log");
            }
            catch { }
            return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xingshu_offline_pve.log");
        }

        public static void W(string s)
        {
            try
            {
                string p = Path;
                string dir = System.IO.Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\n");
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Room / scene config for map 82016 "异变图书馆" running the local engine
    // ------------------------------------------------------------------
    public class Pve82016Config : TutorialSceneConfig
    {
        public int ProgressLimit = 18;
        public int DifficultyIndex = 0;
        public bool AutoPlay = false; // player input only: no auto dice/card/direction/skill
        public bool PracticeMode;
        public bool TutorialBoost;
        public readonly List<PveSeat> Seats = new List<PveSeat>();

        // Tutorial-entry-only opening-panel test values. The 666/666 and move +26 must
        // never apply to practice mode. These are written into Hero before BattleProperty
        // is built; move +26 is displayed through the official HeroAddMoveChange path and
        // is also queued into moveAdditionAttribute for each hero's dice roll.
        public const int InitialPanelAttack = 666;
        public const int InitialPanelDefense = 666;
        public const int InitialPanelMove = 26;
        public const long InitialPanelMoveMarker = -82016026L;

        // seats: four PveSeat. In a selection room only the already-picked seats plus the
        // current one are passed; the current seat's HeroId is 0 until the player confirms.
        public Pve82016Config(List<PveSeat> seats, bool selectionRoom = false, int currentSeat = -1)
            : base(seats != null && seats.Count > 0 ? seats[0].HeroId : 0)
        {
            if (seats != null) Seats.AddRange(seats);
            DifficultyIndex = Mathf.Clamp(Bootstrap.ConfiguredDifficulty, 0, 3);
            PracticeMode = Bootstrap.PracticeEntry;
            TutorialBoost = Bootstrap.ConfiguredTutorialBoost;
            _roomId = PracticeMode ? 82016002 : 82016001;
            _MapId = 82016;
            info = BuildRoom();
            info.Name = PracticeMode ? "PVE82016-Practice" : "PVE82016-Tutorial";
            PveLog.W("[entry] cfg mode=" + (PracticeMode ? "practice" : "tutorial")
                + " roomId=" + _roomId + " roomName=" + info.Name + " tutorialBoost=" + TutorialBoost);
            info.MapId = 82016;
            info.MapDifficultyId = 82016;
            info.Difficulty = DifficultyIndex;
            // Battle room keeps MapType 10 (local tutorial engine). Selection keeps the
            // official lobby layout (MapType 9) which is what RoomHeroPanel expects for
            // multiple podiums; the x-shift is only applied for MapType 10.
            info.MapType = selectionRoom ? 9 : 10;
            info.UpgradePlan = UpgradePlanFor(DifficultyIndex);
            if (!selectionRoom) PveNurture.Reset();

            HeroBarBox box = new HeroBarBox();
            for (int i = 0; i < Seats.Count; i++)
            {
                PveSeat seat = Seats[i];
                if (seat == null) continue;
                Player p = BuildSeatPlayer(seat, !selectionRoom);
                info.Players.Add(p);
                if (seat.Picked || !selectionRoom)
                {
                    box.Box.Add(p.Hero.PlayerId, new HeroBar
                    {
                        PlayerId = p.Hero.PlayerId,
                        HeroId = p.Hero.HeroId,
                        Affirm = true,
                        PveLevel = p.Hero.PveHeroStrengthen != null ? p.Hero.PveHeroStrengthen.Level : 0,
                        PveTalentId = p.Hero.PveHeroStrengthen != null && p.Hero.PveHeroStrengthen.Talent.Count > 0
                            ? p.Hero.PveHeroStrengthen.Talent[0] : 0
                    });
                }
                else
                {
                    PveLog.W("[select] seat P" + (seat.Index + 1) + " is the current self (no HeroBar yet)");
                }
            }
            info.Box = box;
            info.MasterId = Seats.Count > 0 ? Seats[0].PlayerId : 0;
            info.State = selectionRoom ? Room.Types.State.ChoiceHero : Room.Types.State.Running;

            PveLog.W("[seat] " + (selectionRoom ? "selection" : "battle") + " room MapType=" + info.MapType
                + " players=" + info.Players.Count + " box=" + box.Box.Count
                + " master=P1(" + info.MasterId + ") upgradePlan=" + info.UpgradePlan
                + " difficulty=" + DifficultyIndex + " currentSeat=" + (currentSeat + 1));
            for (int i = 0; i < Seats.Count; i++)
            {
                PveSeat s = Seats[i];
                PveLog.W("[seat] P" + (s.Index + 1) + " pid=" + s.PlayerId + " hero=" + s.HeroId
                    + " skin=" + s.SkinId + " picked=" + s.Picked
                    + " born=" + PveBoard82016.BornLandBySlot[s.Index]
                    + " front=[" + PveBoard82016.FrontBySlot[s.Index] + "]"
                    + " initDir=" + PveBoard82016.InitDirBySlot[s.Index]);
            }
            try
            {
                var items = 82016.GetMapGameDifficultyItems();
                if (items != null && items.Count > DifficultyIndex) ProgressLimit = items[DifficultyIndex].ProgressLimit;
            }
            catch (Exception e) { PveLog.W("progress limit read fail: " + e.Message); }
        }

        // D0/1 -> plan 5 (60/30/10, 40/40/20, 20/50/30); D1-4 -> plan 4. Read from the
        // official GameMode difficulty table (mode 4 = PVE), fall back to the known values.
        private static int UpgradePlanFor(int difficulty)
        {
            try
            {
                GameModeDifficultyDataConfigure dd;
                if (StaticConfigure.GameMode.DifficultyDataDict.TryGetValue(4, out dd) && dd != null)
                {
                    var items = dd.GameModeDifficultyDataConfigureItems;
                    if (items != null && items.Count > difficulty)
                    {
                        int up = items[difficulty].UpgradeId;
                        if (up > 0)
                        {
                            PveLog.W("[cfg] upgrade plan difficulty " + difficulty + " -> " + up + " (GameMode mode4)");
                            return up;
                        }
                    }
                }
            }
            catch (Exception e) { PveLog.W("[cfg] upgrade plan read fail " + e.Message); }
            return difficulty <= 0 ? 5 : 4;
        }

        // Talent may replace the PVE active skill (PVENurturance.Break.ReplaceActiveSkill);
        // the room-state based helper returns the PvP skill outside a room, so mirror the
        // PVE branch here.
        public int AccountActiveSkill(int heroId, int talentId)
        {
            CharacterInfoConfigure cfg = PveData.HeroCfg(heroId);
            if (cfg == null) return 0;
            int active = cfg.PveActiveSkill;
            if (talentId > 0)
            {
                PVENurturanceBreakConfigure br;
                if (StaticConfigure.PVENurturance.BreakDict.TryGetValue(talentId, out br) && br.ReplaceActiveSkill != 0)
                {
                    PveLog.W("[acct] talent " + talentId + " replaces active skill " + active + " -> " + br.ReplaceActiveSkill);
                    active = br.ReplaceActiveSkill;
                }
            }
            return active;
        }

        // One room player for one seat. P1's id is the account player id; P2-P4 use the
        // local synthetic ids created before selection. Nothing is written to the account.
        public Player BuildSeatPlayer(PveSeat seat, bool battle)
        {
            int heroId = seat.HeroId != 0 ? seat.HeroId : PveCoop.PlaceholderHeroId(seat.Index);
            if (heroId == 0) heroId = 102; // never reached: >=4 owned heroes are validated first
            Player p = BuildServerPlayer(heroId, seat.SkinId);
            p.Id = seat.PlayerId;
            p.Hero.PlayerId = seat.PlayerId;
            p.Slot = seat.Index;
            p.ChangeSlot = seat.Index;
            p.Nick = PveCoop.SeatNick(seat.Index);
            p.Progress = 100;
            p.Hero.TeamId = 1;
            p.Hero.NodeId = PveBoard82016.BornLandBySlot[seat.Index];
            p.Hero.BeBornNodeId = p.Hero.NodeId;
            p.Hero.FrontNodeIds.Clear();
            p.Hero.FrontNodeIds.Add(PveBoard82016.FrontBySlot[seat.Index]);

            CharacterHandle ch = new CharacterHandle(heroId);
            p.Hero.Hp = ch.Blood;
            p.Hero.MaxHp = ch.Blood;
            p.Hero.Attack = ch.Attack;
            p.Hero.Defense = ch.Defense;
            p.Hero.Gold = ch.Gold > 0 ? ch.Gold : PveNurture.BattleBaseGold(heroId);
            p.Level = PveCoop.AccountLevel();

            if (!battle)
            {
                p.Hero.Gold = 6;
                return p;
            }

            int accountTalent = 0;
            try
            {
                HeroCardData card = SimpleSingletonProvider<GameLogicManager>.inst.heroCard.GetCardData(heroId);
                if (card != null)
                {
                    int lv = card.PveData != null ? card.PveData.Level : card.LV;
                    accountTalent = card.PveData != null ? card.PveData.GetLastLockTalentId() : 0;
                    p.Hero.PveHeroStrengthen = new PveHeroStrengthen
                    {
                        Level = lv,
                        Exp = card.PveData != null ? card.PveData.Exp : card.Exp
                    };
                    if (card.PveData != null)
                        foreach (int t in card.PveData.Talent) p.Hero.PveHeroStrengthen.Talent.Add(t);
                    if (seat.SkinId == 0 && card.standingPainting != null && card.standingPainting.ItemID != 0)
                        p.Hero.StandingPainting = card.standingPainting.ItemID;
                    PveLog.W("[acct] seat=P" + (seat.Index + 1) + " hero=" + heroId + " pveLv=" + lv
                        + " exp=" + p.Hero.PveHeroStrengthen.Exp
                        + " talent=[" + (card.PveData != null ? string.Join(",", card.PveData.Talent) : "") + "]"
                        + " status=" + card.heroStatus + " has=" + card.IsHas + " skin=" + p.Hero.StandingPainting);
                }
                else
                {
                    PveLog.W("[acct] seat=P" + (seat.Index + 1) + " no HeroCardData for hero=" + heroId);
                }
            }
            catch (Exception e) { PveLog.W("[acct] read fail " + e.GetType().Name + " " + e.Message); }
            int battleActive = AccountActiveSkill(heroId, accountTalent);
            if (battleActive != 0) p.Hero.SkillCds[battleActive] = 0;
            PveLog.W("[acct] seat=P" + (seat.Index + 1) + " battle active skill=" + battleActive + " (talent=" + accountTalent + ")");

            // Official nurture (PVENurturance Enhancement 1-6) reads Hero before the
            // BattleProperty is constructed; per-seat profile keyed by player id.
            PveNurture.ApplyBattleStart(p);
            // Tutorial entry keeps the 666/666 test values; practice keeps the real
            // account hero base stats. Applied before the battle room's BattleProperty is
            // built so the opening character panel reads them.
            if (TutorialBoost)
            {
                p.Hero.Attack = InitialPanelAttack;
                p.Hero.Defense = InitialPanelDefense;
                PveLog.W("[panel] tutorial entry P" + (seat.Index + 1) + " atk/def=" + p.Hero.Attack + "/"
                    + p.Hero.Defense + " moveBonus=" + InitialPanelMove + " hero=" + heroId);
            }
            else
            {
                PveLog.W("[panel] practice entry P" + (seat.Index + 1) + " baseline atk/def=" + p.Hero.Attack + "/"
                    + p.Hero.Defense + " moveBonus=0 hero=" + heroId);
            }

            p.Hero.Cards.Clear();
            List<int> hand = BuildStartHand(seat.Index);
            for (int i = 0; i < hand.Count; i++)
                p.Hero.Cards.Add(HandCardData.GetTutorialCardInfo(hand[i]));
            PveLog.W("[hand] seat=P" + (seat.Index + 1) + " difficulty=" + DifficultyIndex
                + " start hand (" + hand.Count + ") = [" + string.Join(",", hand) + "]"
                + " (official pool 82016 mode4; no dedicated cards; 21025 never in deck)");
            PveLog.W("[seat] P" + (seat.Index + 1) + " built pid=" + p.Id + " hero=" + heroId
                + " hp=" + p.Hero.Hp + " atk=" + p.Hero.Attack + " def=" + p.Hero.Defense
                + " gold=" + p.Hero.Gold + " pveLv=" + (p.Hero.PveHeroStrengthen != null ? p.Hero.PveHeroStrengthen.Level : 0));
            return p;
        }

        // Official replay: difficulty 0 = 3 effect + 3 combat = 6; difficulty 3 = 2 + 2 = 4.
        // Difficulty index 2 was never observed; it is treated as the high boundary (4)
        // and explicitly logged as uncertain (see report).
        private List<int> BuildStartHand(int seatIndex)
        {
            int n = DifficultyIndex <= 1 ? 3 : 2;
            if (DifficultyIndex == 2)
                PveLog.W("[hand] difficulty index 2 start-hand size unobserved; using 2 effect + 2 combat (marked inference)");
            List<int> battlePool = CardPool(true);
            List<int> effectPool = CardPool(false);
            List<int> hand = new List<int>();
            DrawFrom(battlePool, n, hand, "combat");
            DrawFrom(effectPool, n, hand, "effect");
            return hand;
        }

        private static void DrawFrom(List<int> pool, int n, List<int> hand, string kind)
        {
            if (pool.Count == 0)
            {
                PveLog.W("[hand] ERROR official " + kind + " pool empty; no card drawn (not fabricated)");
                return;
            }
            for (int i = 0; i < n; i++) hand.Add(pool[UnityEngine.Random.Range(0, pool.Count)]);
        }

        // Map pool = Map.MapPoolDict[mapId*1000 + mode4]; card pools 0 keys. Dedup/filter:
        // no dedicated cards, never 21025 (only granted by 1067's 1067010).
        private static List<int> CardPool(bool battle)
        {
            List<int> ids = new List<int>();
            try
            {
                MapMapPoolConfigure pool;
                MapField<int, int> dict = null;
                if (StaticConfigure.Map.MapPoolDict.TryGetValue(PveBoard82016.MapId * 1000 + 4, out pool) && pool != null)
                    dict = battle ? pool.BattleCardPool : pool.EffectCardPool;
                else
                    PveLog.W("[hand] WARN MapPoolDict has no 82016004 entry; trying the generic PVE pool 10000");
                int poolId = 0;
                if (dict != null && dict.ContainsKey(0)) poolId = dict[0];
                if (poolId == 0)
                {
                    // Same generic PVE pool ids used by the map pool (json/Card.json
                    // BattlePools/EffectPools 10000). Fallback is logged, not silent.
                    poolId = 10000;
                    PveLog.W("[hand] WARN card pool id 0 missing; using fallback pool 10000 (generic PVE card pool)");
                }
                if (battle)
                {
                    CardBattlePoolConfigure bp;
                    if (StaticConfigure.Card.BattlePoolDict.TryGetValue(poolId, out bp) && bp != null)
                        foreach (CardBattlePoolConfigureItem it in bp.CardBattlePoolConfigureItems)
                            AddCardId(ids, it.CardId);
                }
                else
                {
                    CardEffectPoolConfigure ep;
                    if (StaticConfigure.Card.EffectPoolDict.TryGetValue(poolId, out ep) && ep != null)
                        foreach (CardEffectPoolConfigureItem it in ep.CardEffectPoolConfigureItems)
                            AddCardId(ids, it.CardId);
                }
                PveLog.W("[hand] " + (battle ? "combat" : "effect") + " pool id=" + poolId + " size=" + ids.Count);
            }
            catch (Exception e) { PveLog.W("[hand] pool read EX " + e.GetType().Name + " " + e.Message); }
            return ids;
        }

        private static void AddCardId(List<int> ids, int cardId)
        {
            if (cardId == 0 || cardId == 21025) return;
            CardInfoConfigure cfg;
            if (!StaticConfigure.Card.InfoDict.TryGetValue(cardId, out cfg) || cfg == null) return;
            if (cfg.IsDedicated) return;
            ids.Add(cardId);
        }

        public Player BuildMonster(int monsterId, int monsterIndex, int nodeId, int frontNodeId)
        {
            Player p = BuildServerPlayer(monsterId, 0);
            p.Slot = 0;
            p.ChangeSlot = 0;
            p.Hero.NodeId = nodeId;
            p.Hero.BeBornNodeId = nodeId;
            // FrontNodeIds = facing / walking direction (official server value). The fixed
            // event table writes the official front for every fixed spawn.
            p.Hero.FrontNodeIds.Clear();
            p.Hero.FrontNodeIds.Add(frontNodeId);
            p.Hero.Hp = 0;
            p.Hero.MaxHp = 0;
            p.Hero.Attack = 0;
            p.Hero.Defense = 0;
            p.Hero.TeamId = 2;
            p.Hero.MonsterIndex = monsterIndex;
            p.Hero.ActionWeight = PveCoop.MonsterWeight(monsterId);
            try
            {
                MonsterInfoConfigure cfg = StaticConfigure.Monster.InfoDict[monsterId];
                MonsterAttributeConfigureItem attr = PveData.MonsterAttr(monsterId, DifficultyIndex);
                p.Hero.Hp = attr != null ? attr.Blood : cfg.Blood;
                p.Hero.MaxHp = p.Hero.Hp;
                p.Hero.Attack = attr != null ? attr.Attack : cfg.Attack;
                p.Hero.Defense = attr != null ? attr.Defense : cfg.Defense;
                p.Hero.Gold = cfg.Gold;
                p.Hero.CanCounter = cfg.CanCounter;
                // 106911 starts with 1 clue stack
                if (attr != null && attr.PvePassiveSkills.Contains(106911)) p.Hero.CrimeNum = 1;
            }
            catch (Exception e) { PveLog.W("monster cfg fail " + monsterId + " " + e.Message); }
            p.Progress = 100;
            PveLog.W("build monster " + monsterId + " idx=" + monsterIndex + " node=" + nodeId
                + " front=" + frontNodeId + " weight=" + p.Hero.ActionWeight
                + " hp=" + p.Hero.Hp + " atk=" + p.Hero.Attack + " def=" + p.Hero.Defense);
            return p;
        }
    }

        // ------------------------------------------------------------------
    // Local PVE manager: replaces MapGimmickManager_Tutorial1002 (no 3-round script)
    // ------------------------------------------------------------------
    public class PveManager : MapGimmickManager_Tutorial
    {
        public Pve82016Config PveConfig;
        public static PveManager Current;
        private int _lastRound = -1;
        private long _skillUsedRound = -1;
        private PlayerActionType _lastFsmState = PlayerActionType.None;
        private DateTime _fsmStateSince = DateTime.Now;
        private int _monsterIndex;
        private int _spawned;
        private long _lastSpawnedId;

        public long LastSpawnedId { get { return _lastSpawnedId; } }
        private bool _ended;
        private readonly List<int> _missionMonsterQueue = new List<int> { 1068, 1069, 1070 };

        public override void Initialize() { PveLog.W("PveManager.Initialize"); }

        public override async UniTask InitScene(TutorialSceneConfig config)
        {
            PveLog.W("PveManager.InitScene");
            // A previous local run may have ended on Home without destroying this manager
            // (it is DontDestroyOnLoad), so clear the tutorial container before base
            // re-registers it. Also drop any leftover hook listeners.
            PveMonsterHooks.Uninstall();
            PveCoopInstall.UninstallRuntime();
            PveRelicContend.Uninstall();
            PveRelicContend.Reset();
            PveRelicReward.Uninstall();
            PveRelicReward.Reset();
            PveRelicShop.Uninstall();
            PveRelicShop.Reset();
            PveRelicLedger.Reset();
            try { TutorialGame.Dispose(); }
            catch (Exception e) { PveLog.W("tutorial cleanup fail " + e.GetType().Name + " " + e.Message); }
            await base.InitScene(config);
            Current = this;
            PveWorld.Reset();
            PveRelicLedger.Reset();
            PveRelicLedger.ValidateRegistry();
            PveConfig = config as Pve82016Config;
            PveData.DumpRuntime();
            // Authoritative 42-land check against the live Map_023 scene. Verification
            // only: a mismatch is logged and never rebuilt/fabricated.
            int boardDiff = PveBoard82016.Validate();
            TutorialBoardManager bm = TutorialGame.GetSystem<TutorialBoardManager>();
            InjectManagers(bm);
            // Nurture land hooks (Pveshop/FillingStation) are installed after the scene is
            // loaded and after the map missions/events/monsters are injected; they only
            // replace the two land-type handlers and wrap the PVEShopBuyS2C callback, so
            // they do not touch PveClues/PveRelics/PveRelicContend state.
            PveNurtureInstall.Install(bm);
            // Global clue missions (1001-1005) need their config before any notify is
            // dispatched; UI shows ClueNum/5 and the signal refreshes it.
            PveClues.Reset();
            PveClues.InstallConfig();
            await PveClues.SendInitial();
            PveHeroSetup.Apply();
            await ApplyInitialPanel();
            PveMonsterHooks.Install();
            // B1: clue-3 no longer uses the old VoteRelic C2S simulation; it runs a
            // four-seat local draft through the official RelicWindow (see PveRelicContend).
            PveRelicContend.Install();
            // Local SelectRelicC2S RPC: every task/star/land 3-choice uses the official
            // RelicWindow and still never builds a packet (B1).
            PveRelicReward.Install();
            // B3: local BuyRelicC2S RPC so the relic-land shop can run the official 5249
            // price confirmation without sending a packet.
            PveRelicShop.Install();
            PveRelicLedger.Dump("session start");
            try
            {
                await UIManagerTips("当地民风淳朴，异变图书馆已加载（本地PVE 82016）");
            }
            catch (Exception e) { PveLog.W("tips fail " + e.Message); }

            // ---- four-seat architecture install (reflection only, no original IL) ----
            if (!PveCoop.Active)
            {
                PveLog.W("[coop] ERROR session not active in InitScene: refusing to run (no 3AI+1manual fallback)");
                await FinishGame(false);
                return;
            }
            if (!PveCoopInstall.InstallLoop())
            {
                PveLog.W("[coop] FATAL: GameLoop reflection failed; four manual seats are impossible, aborting the local game");
                await FinishGame(false);
                return;
            }
            if (!PveCoop.ProbeHandCard())
            {
                PveLog.W("[coop] FATAL: HandCardPanel._SelfPlayer reflection failed; hand cards cannot follow the active seat, aborting");
                await FinishGame(false);
                return;
            }
            PveCoopInstall.InstallRuntime();
            if (!PveCoop.SetActiveSeat(0, "battle start"))
            {
                PveLog.W("[coop] FATAL: could not bind P1 to the hand-card panel, aborting");
                await FinishGame(false);
                return;
            }
            PveLog.W("[coop] four-seat runtime installed; seats=" + PveCoop.DescribeSeats());

            // Official opening = event 32121 at progress 1 (five fixed monsters). There is
            // deliberately no weighted "initial spawn" and no 1024 here.
            SimpleSingletonProvider<CameraManager>.inst.HostFreeCamera(state: false);
            TutorialGame.GetSystem<GamePlayManager>().Run().Forget();
            Watchdog().Forget();
            PveLog.W("[pve] initial monsters=" + PveBoard.Monsters().Count
                + " (expected 0 before event 32121 fires at progress 1)");
            PveLog.W("[map-restore] InitScene done boardDiff=" + boardDiff
                + " progressLimit=" + PveConfig.ProgressLimit + " scene=" + PveBoard82016.SceneKey);
        }

        // Tutorial-only opening movement stat +26. The opening panel reads
        // BattleProperty.ExtraMovePoint, so use the official HeroAddMoveChange path;
        // actual movement also gets +26 queued into moveAdditionAttribute per hero turn
        // in StartRound. Practice mode never calls AddMove and never queues the marker.
        private async UniTask ApplyInitialPanel()
        {
            if (PveConfig == null || !PveConfig.TutorialBoost)
            {
                PveLog.W("[panel] initial move +26 disabled (practice entry or no config)");
                return;
            }
            try
            {
                List<BattlePlayerData> players = PveBoard.AllHeroes();
                for (int i = 0; i < players.Count; i++)
                {
                    BattlePlayerData pd = players[i];
                    if (pd == null || pd.CharacterInst == null) continue;
                    await PveNurture.AddMove(pd.player.Id, Pve82016Config.InitialPanelMove,
                        "tutorial initial panel move +26");
                    PveLog.W("[panel] tutorial move stat +" + Pve82016Config.InitialPanelMove + " pid=" + pd.player.Id);
                }
            }
            catch (Exception e) { PveLog.W("[panel] initial move EX " + e.GetType().Name + " " + e.Message); }
        }

        private async UniTask UIManagerTips(string text)
        {
            // no custom string table entry; use existing tip id only for logging
            PveLog.W("TIP " + text);
            await UniTask.Yield(PlayerLoopTiming.Update);
        }

        private void InjectManagers(TutorialBoardManager bm)
        {
            try
            {
                FieldInfo evField = typeof(TutorialBoardMissionManager).GetField("_mapEvents", BindingFlags.NonPublic | BindingFlags.Instance);
                IDictionary evDict = (IDictionary)evField.GetValue(bm.missionManager);
                int[] evIds = new int[] { 32121, 32122, 32123, 32124 };
                foreach (int id in evIds) evDict[id] = new PveMapEvent(id);
                PveLog.W("inject events " + evDict.Count);

                FieldInfo misField = typeof(TutorialBoardMissionManager).GetField("_mapMissions", BindingFlags.NonPublic | BindingFlags.Instance);
                IDictionary misDict = (IDictionary)misField.GetValue(bm.missionManager);
                int[] misIds = new int[] { 321100, 321110, 321120, 321130 };
                foreach (int id in misIds)
                {
                    try { misDict[id] = new PveMission(id); }
                    catch (Exception e) { PveLog.W("mission " + id + " fail " + e.Message); }
                }
                PveLog.W("inject missions " + misDict.Count);

                // Death hook without touching the original DLL: TutorialBoardMissionManager
                // .DealDeadEvent loops every IKillMonsterMission in _mapMissions, so this
                // fake mission receives HP<=0 dispatches (see PveMonsterHooks.OnDeadSignal).
                misDict[PveMonsterHooks.DeadHookId] = new PveDeadHookMission();
                PveLog.W("inject dead hook mission " + PveMonsterHooks.DeadHookId);

                // Round-end hook (awaited inside TutorialBoardMissionManager.OnRoundEnd):
                // clue-3 relic contend must run at "轮次结束时" and block the round loop
                // until the player answers the official window.
                misDict[PveRelicContend.RoundEndHookId] = new PveRelicContendMission();
                PveLog.W("inject round-end hook mission " + PveRelicContend.RoundEndHookId + " (relic contend)");

                // Four-seat round-start hook: progress/events/awards/1004/reveal run once
                // per round before the turn loop, independent of any single player's action.
                misDict[PveCoopRoundMission.MissionKey] = new PveCoopRoundMission();
                PveLog.W("inject cooperative round-start mission " + PveCoopRoundMission.MissionKey);

                FieldInfo monField = typeof(TutorialBoardCharacterManager).GetField("_monsters", BindingFlags.NonPublic | BindingFlags.Instance);
                IDictionary monDict = (IDictionary)monField.GetValue(bm.characterManager);
                monDict[1001] = new PveMonster_1001();
                monDict[1022] = new PveMonster_1022();
                monDict[1023] = new PveMonster_1023();
                monDict[1024] = new PveMonster_1024();
                monDict[1067] = new PveMonster_1067();
                monDict[1068] = new PveMonster_1068();
                monDict[1069] = new PveMonster_1069();
                monDict[1070] = new PveMonster_1070();
                monDict[1076] = new PveMonster_1076();
                PveLog.W("inject monsters " + monDict.Count);

                TutorialPlayerActionFSM fsm = TutorialGame.GetSystem<TutorialPlayerActionFSM>();
                FieldInfo stField = typeof(TutorialPlayerActionFSM).GetField("_states", BindingFlags.NonPublic | BindingFlags.Instance);
                IDictionary stDict = (IDictionary)stField.GetValue(fsm);
                PveLog.W("inject encounter state");
            }
            catch (Exception e)
            {
                PveLog.W("inject EX " + e.GetType().Name + " " + e.Message);
                PveLog.W(e.StackTrace);
            }
        }

        // ---------------- monster spawning (official fixed coordinates) ----------------

        private BattlePlayerData MonsterAtLand(int landId)
        {
            List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            for (int i = 0; i < pds.Count; i++)
            {
                BattlePlayerData pd = pds[i];
                if (pd == null || pd.characterType != CharacterType.Monster) continue;
                if (pd.Property == null || pd.Property.HP.Value <= 0) continue;
                if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) continue;
                if (pd.CharacterInst.standLand.Id == landId) return pd;
            }
            return null;
        }

        private int WeightedMonsterId()
        {
            try
            {
                var items = 82016.GetMapGameDifficultyItems();
                MapField<int, int> weights = items[PveConfig.DifficultyIndex].MonsterIds;
                int total = 0;
                foreach (KeyValuePair<int, int> kv in weights) total += kv.Value;
                if (total <= 0) return 1001;
                int roll = UnityEngine.Random.Range(0, total);
                int acc = 0;
                foreach (KeyValuePair<int, int> kv in weights)
                {
                    acc += kv.Value;
                    if (roll < acc) return kv.Key;
                }
            }
            catch (Exception e) { PveLog.W("weight fail " + e.Message); }
            return 1001;
        }

        // Exact-coordinate spawn: no Born check, no occupancy check, no relocation.
        // Official event spawns are written to fixed land ids (reverse-spawn handoff).
        public async UniTask SpawnMonsterAt(int monsterId, int landId, int frontNodeId, string source)
        {
            UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
            if (land == null)
            {
                PveLog.W("[spawn] ERROR land " + landId + " missing for " + monsterId + " (" + source + ")");
                return;
            }
            Player monster = PveConfig.BuildMonster(monsterId, ++_monsterIndex, landId, frontNodeId);
            await MonoSingletonProvider<NetManager>.inst.RPC.MonsterRefreshS2C.OnMonsterRefreshS2CServerCallBackAsync(new MonsterRefreshS2C
            {
                Monster = monster
            }, 0, isDispatch: true);
            _spawned++;
            _lastSpawnedId = monster.Id;
            PveWorld.MonsterLand[monster.Id] = landId;
            PveWorld.MonsterFront[monster.Id] = frontNodeId;
            await PveMonsterHooks.OnMonsterSpawned(monster.Id, monsterId);
            if (monsterId == 1067)
            {
                BattlePlayerData bossPd = SimpleSingletonProvider<GameLogicManager>.inst.battle.GetPlayerDataById(monster.Id);
                PveWorld.BossId = bossPd != null ? bossPd.player.Id : monster.Id;
                PveLog.W("[event] ActiveBoss 1067 BossId=" + PveWorld.BossId);
            }
            PveLog.W("[spawn] " + monsterId + " idx=" + _monsterIndex + " at land " + landId
                + " front=" + frontNodeId + " (" + PveBoard82016.TypeName((int)land.LandType) + ")"
                + " source=" + source + " total=" + _spawned
                + " [fixed coordinate, no occupancy check]");
        }

        // Kept for callers that only know a land: exact land, local facing if unknown.
        public async UniTask SpawnMonster(int monsterId, int preferLand = -1, string source = "event")
        {
            if (preferLand < 0)
            {
                PveLog.W("[spawn] ERROR " + monsterId + " (" + source + ") has no fixed land; not inventing one");
                return;
            }
            UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(preferLand);
            int front = land != null && land.AdjacencyLandIds.Count > 0 ? land.AdjacencyLandIds[0] : preferLand;
            await SpawnMonsterAt(monsterId, preferLand, front, source);
        }

        // A hero stopped on a LandType.Monster tile with no monster: spawn one weighted
        // monster on that same tile (difficulty MonsterIds), then let the original
        // encounter chain run. Occupied tile -> no spawn, never relocate.
        public async UniTask OnHeroLanded(long playerId)
        {
            if (_ended) return;
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null || pd.characterType != CharacterType.Hero) return;
            if (pd.Property == null || pd.Property.HP.Value <= 0) return;
            if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) return;
            UnitLand land = pd.CharacterInst.standLand;
            // 50088 跃迁引擎: stopping on 怪物突击门 / 疾行 (MonsterPursuit / MoveAgain).
            await PveRelics.OnHeroStopLand(playerId);
            if (land.LandType != LandType.Monster) return;
            if (MonsterAtLand(land.Id) != null)
            {
                RefreshPkTargets(pd);
                return;
            }
            int mid = WeightedMonsterId();
            int front = land.AdjacencyLandIds.Count > 0 ? land.AdjacencyLandIds[0] : land.Id;
            await SpawnMonsterAt(mid, land.Id, front, "Monster-tile landing");
            PveLog.W("[spawn] Monster-tile landing front=" + front + " at land " + land.Id
                + " is a LOCAL choice (official random-spawn facing unobserved)");
            RefreshPkTargets(pd);
        }

        private void RefreshPkTargets(BattlePlayerData hero)
        {
            try
            {
                if (hero == null || hero.CharacterInst == null || hero.CharacterInst.standLand == null) return;
                int land = hero.CharacterInst.standLand.Id;
                List<long> ids = new List<long>();
                List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
                for (int i = 0; i < pds.Count; i++)
                {
                    BattlePlayerData other = pds[i];
                    if (other == null || other.player == null) continue;
                    if (other.player.Id == hero.player.Id) continue;
                    if (other.player.TeamId == hero.player.TeamId) continue;
                    if (other.Property == null || other.Property.HP.Value <= 0) continue;
                    if (other.CharacterInst == null || other.CharacterInst.standLand == null) continue;
                    if (other.CharacterInst.standLand.Id != land) continue;
                    ids.Add(other.player.Id);
                }
                TutorialGame.GetSystem<TutorialBoardManager>().gameManager.PKTargetIds = ids;
                PveLog.W("[spawn] landing PK targets at land " + land + " = [" + string.Join(",", ids) + "]");
            }
            catch (Exception e) { PveLog.W("[spawn] refresh PK targets EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- progress ----------------

        private async UniTask PushProgress(int progress, int maxProgress)
        {
            try
            {
                await MonoSingletonProvider<NetManager>.inst.RPC.GameProgressChangeS2C.OnGameProgressChangeS2CServerCallBackAsync(new GameProgressChangeS2C
                {
                    Progress = progress,
                    MaxProgress = maxProgress
                }, 0, isDispatch: true);
            }
            catch (Exception e) { PveLog.W("[coop] progress s2c fail " + e.Message); }
        }

        public async UniTaskVoid PushProgressAfterDeath()
        {
            await UniTask.DelayFrame(1);
            if (_ended) return;
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
            if (room == null) return;
            int round = room.Round;
            int progress = Mathf.Max(0, round - PveWorld.ProgressPenalty + PveWorld.DeathProgress);
            int high = Mathf.Max(PveWorld.ProgressHighWater, progress);
            PveWorld.ProgressHighWater = high;
            await PushProgress(progress, high);
            PveLog.W("[coop] progress after death = " + progress + " (round " + round
                + " - penalty " + PveWorld.ProgressPenalty + " + deaths " + PveWorld.DeathProgress
                + ") highWater=" + high);
        }

        // ---------------- round hooks ----------------

        // 106712 / 106812 "+1 attack per clue stack on the target": the original
        // attack roll goes through MapGimmickManager_Tutorial.GetPKAttackPoint, so we
        // add the bonus to the PK-scoped BattleRole here (once per battle) instead of
        // touching the board Property. The dice face stays 1-6.
        public override int GetPKAttackPoint(long attackerId, long defenderId)
        {
            PveMonsterHooks.BeforePKAttackPoint(attackerId, defenderId);
            int v = base.GetPKAttackPoint(attackerId, defenderId);
            return PvePlayerSkills.AdjustPKBuffDice(attackerId, defenderId, true, v);
        }

        // 12502 破绽: 拥有破绽的怪物与摩西交战时，防御骰点也变为0（反击战里怪物作为防守方）。
        public override int GetPKDefendPoint(long attackerId, long defenderId)
        {
            int v = base.GetPKDefendPoint(attackerId, defenderId);
            return PvePlayerSkills.AdjustPKBuffDice(attackerId, defenderId, false, v);
        }

        public override async UniTask StartRound(long playerId)
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
            if (room == null) return;
            // Progress/events/awards are owned by PveCoopRoundMission (round start, before
            // the loop). StartRound only drives the monster whose turn begins here.
            try
            {
                BattlePlayerData actor = PveData.PD(playerId);
                if (actor != null && actor.characterType == CharacterType.Hero
                    && PveConfig != null && PveConfig.TutorialBoost)
                {
                    // Tutorial-only +26 to this hero's next dice movement. The tutorial
                    // throw state consumes this list once per roll; Idle is re-entered
                    // after every effect card, so queue the marker only once.
                    TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                    bool queued = false;
                    for (int i = 0; i < gm.moveAdditionAttribute.Count; i++)
                    {
                        if (gm.moveAdditionAttribute[i].UniqueId == Pve82016Config.InitialPanelMoveMarker)
                        {
                            queued = true;
                            break;
                        }
                    }
                    if (!queued)
                    {
                        gm.moveAdditionAttribute.Add(new AdditionAttribute
                        {
                            MovePoint = Pve82016Config.InitialPanelMove,
                            UniqueId = Pve82016Config.InitialPanelMoveMarker
                        });
                        PveLog.W("[panel] queued tutorial move +" + Pve82016Config.InitialPanelMove
                            + " pid=" + playerId);
                    }
                }
                if (actor != null && actor.characterType == CharacterType.Monster)
                {
                    await PveMonsterAI.OnTurnStart(playerId);
                }
            }
            catch (Exception e) { PveLog.W("[ai] EX " + e.GetType().Name + " " + e.Message); }
            // Player turns wait for real input; only monsters are driven by AI (above).
        }

        private int _lastFightStep = -1;
        private int _fightClicks;
        private readonly HashSet<string> _autoBranchWarned = new HashSet<string>();
        private bool _selfLostWarned;
        private bool _loopLostWarned;

        // Deliberately no automation here: the player's dice / card / direction / skill
        // choices are made only by real touch input. This keeper only re-enables the
        // active skill button (MapType 10 hides it) and logs FSM transitions.
        private async UniTaskVoid Watchdog()
        {
            while (!_ended)
            {
                await UniTask.Delay(800);
                try
                {
                    RestoreSkillButton();
                    // MapType 10 permanently disables the official 放过 button; re-enable it
                    // for ANY local hero (50078/50079 not required). Skill_307's
                    // CheckChallengeLeave is still enforced inside TryEnableForgiveButton, and
                    // the Leave RPC stays local.
                    PveRelics.TryEnableForgiveButton();
                    TutorialPlayerActionFSM fsm = TutorialGame.GetSystem<TutorialPlayerActionFSM>();
                    RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                    if (fsm.CurrentState != _lastFsmState)
                    {
                        _lastFsmState = fsm.CurrentState;
                        PveLog.W("[state] round=" + (room == null ? -1 : room.Round) + " fsm=" + fsm.CurrentState + " pid=" + fsm.PlayerId);
                    }
                    // Dynamic self / turn loop must stay installed for the whole game. If
                    // an official reconnect or another patch replaces them, say so loudly
                    // (never pretend the four seats are still manual).
                    if (PveCoop.Active && !_selfLostWarned && !PveCoop.VerifyInstalled())
                    {
                        _selfLostWarned = true;
                        PveLog.W("[coop] FATAL dynamic self lost: AccountLogic.accountData is no longer PveCoopAccount");
                    }
                    if (PveCoop.Active && !_loopLostWarned && !PveCoop.VerifyLoopInstalled())
                    {
                        _loopLostWarned = true;
                        PveLog.W("[coop] FATAL turn loop lost: GamePlayManager.GameLoop is no longer PveCoopTurnLoop");
                    }
                    // Four-seat manual guard: a seat hero must be the local self while it
                    // is the acting player. If this ever fires, the turn focus was lost and
                    // the tutorial state machine would auto-play that hero (forbidden).
                    if (PveCoop.Active && fsm.PlayerId != 0
                        && PveCoop.IsSeatPlayer(fsm.PlayerId)
                        && !SimpleSingletonProvider<GameLogicManager>.inst.account.IsSelf(fsm.PlayerId)
                        && fsm.CurrentState != PlayerActionType.None)
                    {
                        string key = fsm.PlayerId + ":" + fsm.CurrentState;
                        if (_autoBranchWarned.Add(key))
                            PveLog.W("[coop] AUTO-BRANCH WARNING seat hero pid=" + fsm.PlayerId
                                + " is not self in fsm state " + fsm.CurrentState
                                + " (manual focus lost)");
                    }
                }
                catch (Exception e) { PveLog.W("[keep] EX " + e.Message); }
            }
        }


        private UIHandCardPanel SkillUi()
        {
            try
            {
                HandCardPanel panel = SimpleSingletonProvider<GameLogicManager>.inst.battle.handCard;
                return panel == null ? null : panel.UIObject;
            }
            catch { return null; }
        }

        // The tutorial UI hides the active skill button for MapType==10. Local PVE keeps it.
        private void RestoreSkillButton()
        {
            try
            {
                UIHandCardPanel ui = SkillUi();
                if (ui == null || ui.com_Skill == null || ui.com_Skill.btn_Skill == null) return;
                if (!ui.com_Skill.btn_Skill.visible)
                {
                    ui.com_Skill.btn_Skill.visible = true;
                    PveLog.W("[ui] active skill button restored (MapType10 hides it)");
                }
                BattlePlayerData self = PveData.Self();
                if (self == null) return;
                bool usable = false;
                try
                {
                    usable = self.CharacterInst != null && self.CharacterInst.skill != null
                        && self.CharacterInst.skill.SkillUsable(self.player.Id);
                }
                catch (Exception e) { PveLog.W("[ui] SkillUsable EX " + e.Message); }
                bool can = usable
                    && SimpleSingletonProvider<GameLogicManager>.inst.action.CardSN != 0L
                    && TutorialGame.GetSystem<TutorialPlayerActionFSM>().CurrentState == PlayerActionType.Idle;
                ui.com_Skill.btn_Skill.touchable = can;
                ui.com_Skill.btn_Skill.grayed = !can;
            }
            catch (Exception e) { PveLog.W("[ui] skill restore EX " + e.Message); }
        }

        public override async UniTask StopRound(long playerId)
        {
            BattlePlayerData pd = SimpleSingletonProvider<GameLogicManager>.inst.battle.GetPlayerDataById(playerId);
            if (pd == null || pd.CharacterInst == null || pd.CharacterInst.standLand == null) return;
            UnitLand land = pd.CharacterInst.standLand;
            // PVE: only heroes trigger land effects; monsters just stand there
            if (pd.characterType == CharacterType.Monster) return;
            if (land.LandType == LandType.Monster) return; // original TutorialEncounterState -> StartPK handles it
            if (land.LandType == LandType.Event)
            {
                BaseTutorialLand handler = TutorialGame.GetSystem<TutorialBoardManager>().landManager.GetLandByType(LandType.Event);
                int times = 1;
                bool extra;
                if (PveWorld.ExtraEvent.TryGetValue(playerId, out extra) && extra)
                {
                    PveWorld.ExtraEvent[playerId] = false;
                    times = 2;
                    PveLog.W("[hero-skill] 10201 额外触发1次事件 at land " + land.Id);
                }
                if (handler != null)
                {
                    for (int i = 0; i < times; i++)
                    {
                        await handler.Stay(land.Id, playerId);
                        await PveHeroSetup.OnEventTriggered(playerId);
                    }
                }
                return;
            }
            if (land.LandType == LandType.Relic)
            {
                await GrantRelic(playerId);
                return;
            }
            BaseTutorialLand baseHandler = TutorialGame.GetSystem<TutorialBoardManager>().landManager.GetLandByType(land.LandType);
            if (baseHandler != null) await baseHandler.Stay(land.Id, playerId);
            else PveLog.W("land type " + land.LandType + " has no local handler (node " + land.Id + ")");
        }

        // Relic land. The stock TutorialBoardRelicManager.AddRelic only adds the buff and
        // leaves Hero.SelectRelics untouched (the chip never shows up in RelicWindow); for
        // 50092..50101 it also has no BuffData class, which makes AddBuff NRE. Route it
        // through PveRelics.Grant, which keeps buff + GetRelicIds/UI in sync.
        private async UniTask GrantRelic(long playerId)
        {
            // B3: the relic land is the official shop. 5249 price confirm (official
            // LandRelicWindow) -> 5211 shelf 3-choice (Lv=SupLv=current star, first slot fixed
            // to the current star quality, pool = common ∪ {50092,50093}) -> pick -> deduct the
            // seat's per-purchase price (10/15/20) and bump its purchase count. A legal cancel
            // (or an uncompleted shelf) deducts nothing and never bumps the count.
            await PveRelicShop.Purchase(playerId, "land type Relic");
        }

        public delegate int PveAiDirectionPicker(long playerId, int standLandId, List<int> options);
        public delegate void PveMatchFinishedCallback(bool win, int finalRound, int clues, int deaths, int bossHp);

        public static PveAiDirectionPicker AiDirectionPicker;
        public static PveMatchFinishedCallback OnMatchFinished;

        public override async UniTask DealChooseDir(long playerId)
        {
            BattlePlayerData pd = SimpleSingletonProvider<GameLogicManager>.inst.battle.GetPlayerDataById(playerId);
            if (pd == null || pd.CharacterInst == null) return;
            UnitLand stand = pd.CharacterInst.standLand;
            if (stand == null) return;
            List<int> opts = new List<int>(stand.AdjacencyLandIds);
            opts.Remove(pd.CharacterInst.fromLandId);
            if (opts.Count == 0)
            {
                TutorialGame.GetSystem<TutorialPlayerActionFSM>().SwitchState(PlayerActionType.MoveStop).Forget();
                return;
            }
            if (SimpleSingletonProvider<GameLogicManager>.inst.account.IsSelf(playerId))
            {
                if (AiDirectionPicker != null)
                {
                    int aiPick = -1;
                    try { aiPick = AiDirectionPicker(playerId, stand.Id, opts); } catch { aiPick = -1; }
                    if (aiPick >= 0 && opts.Contains(aiPick))
                    {
                        PveLog.W("[ai-dir] local offline AI picked dir land " + stand.Id + " -> " + aiPick);
                        await UniTask.DelayFrame(1);
                        SimpleSingletonProvider<GameLogicManager>.inst.tutorial.RequestMove(aiPick);
                        return;
                    }
                }
                // Never auto-pick a direction for the player: the arrow UI handles it.
                PveLog.W("self dir choice at " + stand.Id + " opts=" + opts.Count);
                await MoveArrowManager.inst.DealMove(playerId, 0L, false);
                return;
            }
            int pick = ChooseTowardHero(stand.Id, opts, pd.player.Hero.HeroId);
            PveLog.W("auto choose dir player=" + playerId + " land " + stand.Id + " -> " + pick);
            SimpleSingletonProvider<GameLogicManager>.inst.tutorial.RequestMove(pick);
        }

        private int ChooseTowardHero(int fromLand, List<int> options, int monsterId)
        {
            List<BattlePlayerData> candidates = new List<BattlePlayerData>();
            bool restrict = PveMonsterAI.RestrictToClueHolders(monsterId);
            foreach (BattlePlayerData h in PveBoard.Heroes())
            {
                if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                if (restrict && PveData.Clue(h.player.Id) <= 0) continue;
                candidates.Add(h);
            }
            if (candidates.Count == 0) return options[UnityEngine.Random.Range(0, options.Count)];
            int best = options[0];
            int bestDist = int.MaxValue;
            for (int i = 0; i < options.Count; i++)
            {
                for (int c = 0; c < candidates.Count; c++)
                {
                    BattlePlayerData h = candidates[c];
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    int d = Distance(options[i], h.CharacterInst.standLand.Id);
                    if (d < bestDist) { bestDist = d; best = options[i]; }
                }
            }
            return best;
        }

        private int ChooseTowardMonster(int fromLand, List<int> options)
        {
            List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            int best = options[UnityEngine.Random.Range(0, options.Count)];
            int bestDist = int.MaxValue;
            for (int i = 0; i < options.Count; i++)
            {
                for (int j = 0; j < pds.Count; j++)
                {
                    if (pds[j].characterType != CharacterType.Monster || pds[j].CharacterInst == null || pds[j].CharacterInst.standLand == null) continue;
                    int d = Distance(options[i], pds[j].CharacterInst.standLand.Id);
                    if (d < bestDist) { bestDist = d; best = options[i]; }
                }
            }
            return best;
        }

        private int Distance(int from, int to)
        {
            if (from == to) return 0;
            Dictionary<int, int> dist = new Dictionary<int, int>();
            Queue<int> q = new Queue<int>();
            dist[from] = 0;
            q.Enqueue(from);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(cur);
                if (land == null) continue;
                for (int i = 0; i < land.AdjacencyLandIds.Count; i++)
                {
                    int n = land.AdjacencyLandIds[i];
                    if (dist.ContainsKey(n)) continue;
                    dist[n] = dist[cur] + 1;
                    if (n == to) return dist[n];
                    q.Enqueue(n);
                }
            }
            return 9999;
        }

        // ---------------- progress / PVE events (four-seat round start) ----------------

        private int _coopRoundDone = -1;

        public async UniTask CoopRoundStart()
        {
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
            if (room == null) return;
            int round = room.Round;
            if (_coopRoundDone == round) return;
            _coopRoundDone = round;
            _skillUsedRound = -1;
            _lastRound = round;
            try { PveSummons.OnRoundStart(round); }
            catch (Exception e) { PveLog.W("[coop] summon round-start EX " + e.Message); }

            int penalty = PveWorld.ProgressPenalty;
            int deaths = PveWorld.DeathProgress;
            int progress = Mathf.Max(0, round - penalty + deaths);
            int high = Mathf.Max(PveWorld.ProgressHighWater, progress);
            PveWorld.ProgressHighWater = high;
            PveLog.W("[coop] === round " + round + " progress=" + progress
                + " (round " + round + " - penalty " + penalty + " + deaths " + deaths + ")"
                + " highWater=" + high + " limit=" + PveConfig.ProgressLimit);
            await PushProgress(progress, high);

            // Progress limit = FAILURE (not victory). The tutorial status alone does not end
            // the run, so FinishGame(false) performs the explicit GamePlayManager.GameEnd().
            if (progress >= PveConfig.ProgressLimit)
            {
                PveLog.W("[coop] progress limit reached (progress=" + progress + " >= limit="
                    + PveConfig.ProgressLimit + ") -> FAILURE + explicit GameEnd");
                // FinishGame sets the status and cancels the loop synchronously; the await
                // of GameEnd happens one frame later so this RoundStart stack can unwind.
                FinishGame(false).Forget();
                return;
            }

            // Chip carrier buffs were dropped by ClearBuff on death; restore them from the
            // independent ledger BEFORE buffManager.OnRoundStart runs (GamePlayManager calls
            // it right after missionManager.OnRoundStart). Then 50092 mirror / 50101 card.
            await PveRelics.RestoreBuffsAll("round start");
            await PveRelics.OnRoundStartEffects(round);
            // 50083 循环往复: +3 rounds after the grant, one official 3-choice chip offer.
            await PveRelics.ProcessDelayedChipOffers(round);

            await FireDueEvents(progress);
            await ConsumeClueCards(round);
            PveWorld.TickCd();
            PveHeroSetup.TickRound();

            if (round > 0 && round % 3 == 0) await RoundAward(round);

            await PveClues.RecomputeStarSum("round start");
            await PveMonsterAI.CheckReveal("round start");
            await PveMonsterAI.ProcessRevives(round);
            await ActivateMissions();

            PveLog.W("[coop] round " + round + " ready: heroes=" + PveBoard.AllHeroes().Count
                + " alive=" + PveBoard.Heroes().Count + " monsters=" + PveBoard.Monsters().Count
                + " monstersTotal=" + SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas.Count);
        }

        // Events fire on GameProgress, once, when progress reaches their Triggerparams[0].
        // Using >= instead of == means a jump (deaths) can never skip an event.
        private async UniTask FireDueEvents(int progress)
        {
            int[] evIds = new int[] { 32121, 32122, 32123, 32124 };
            for (int i = 0; i < evIds.Length; i++)
            {
                int id = evIds[i];
                MapEventInfoConfigure cfg;
                if (!StaticConfigure.MapEvent.InfoDict.TryGetValue(id, out cfg) || cfg == null)
                {
                    PveLog.W("[event] ERROR config " + id + " missing");
                    continue;
                }
                int trigger = cfg.Triggerparams.GetSafeByIndex(0);
                if (PveWorld.EventsFired.Contains(id))
                {
                    PveLog.W("[event] " + id + " already fired (trigger progress " + trigger + ")");
                    continue;
                }
                if (progress < trigger)
                {
                    PveLog.W("[event] " + id + " pending: progress " + progress + " < trigger " + trigger);
                    continue;
                }
                PveWorld.EventsFired.Add(id);
                PveLog.W("[event] " + id + " fires at progress " + progress + " (Triggerparams=["
                    + string.Join(",", cfg.Triggerparams) + "])");
                await FireProgressEvent(cfg);
            }
        }

        // Every 3 rounds, at round start, EACH hero gets +6 (D0/1) or +5 (D3/4) star coins
        // and one random card. Dead heroes are included (official sample has no dead-hero
        // counter-case; requirement says every hero).
        private async UniTask RoundAward(int round)
        {
            int gold = PveConfig.DifficultyIndex <= 1 ? 6 : 5;
            if (PveConfig.DifficultyIndex == 2)
                PveLog.W("[award] difficulty index 2 gold amount unobserved; using +5 (marked inference)");
            // 50017 银行卡-用不完: any owner adds +3 to EVERY seat's round award (all-character).
            int goldBonus = PveRelics.RoundRewardGoldBonus();
            if (goldBonus != 0)
            {
                gold += goldBonus;
                PveLog.W("[award] 50017 银行卡-用不完: all-seat round award star coins +" + goldBonus
                    + " -> " + gold);
            }
            List<BattlePlayerData> heroes = PveBoard.AllHeroes();
            int cards = 0;
            for (int i = 0; i < heroes.Count; i++)
            {
                long pid = heroes[i].player.Id;
                await PveData.AddGold(pid, gold, "round " + round + " every-3-round award");
                int card = RandomAwardCard();
                if (card != 0)
                {
                    await PveData.GiveCard(pid, card, "round " + round + " award card");
                    cards++;
                }
                // 50026 会员推荐信: owner gets one extra round-award card.
                if (PveRelics.RoundRewardCardBonus(pid))
                {
                    int extra = RandomAwardCard();
                    if (extra != 0)
                    {
                        await PveData.GiveCard(pid, extra, "round " + round + " award card +1 (50026)");
                        cards++;
                        PveLog.W("[award] 50026 会员推荐信: " + PveRelics.PlayerTag(heroes[i])
                            + " extra round-award card " + extra);
                    }
                }
            }
            try { await SimpleSingletonProvider<UIManager>.inst.tips.ShowRoundRewardTip("+" + gold, "+1"); }
            catch (Exception e) { PveLog.W("[award] tip EX " + e.Message); }
            PveLog.W("[award] round " + round + " (round%3==0): +" + gold + " star coins to "
                + heroes.Count + " heroes, " + cards + " random cards (difficulty "
                + PveConfig.DifficultyIndex + ")");
        }

        private int RandomAwardCard()
        {
            List<int> pool = new List<int>();
            pool.AddRange(StartHandPool(true));
            pool.AddRange(StartHandPool(false));
            if (pool.Count == 0) return 0;
            return pool[UnityEngine.Random.Range(0, pool.Count)];
        }

        // Local wrapper: reuse the config's official pool logic without instantiating a room.
        private List<int> StartHandPool(bool battle)
        {
            List<int> ids = new List<int>();
            try
            {
                MapMapPoolConfigure pool;
                if (!StaticConfigure.Map.MapPoolDict.TryGetValue(PveBoard82016.MapId * 1000 + 4, out pool) || pool == null)
                    return ids;
                MapField<int, int> dict = battle ? pool.BattleCardPool : pool.EffectCardPool;
                int poolId = 0;
                if (dict != null && dict.ContainsKey(0)) poolId = dict[0];
                if (poolId == 0) return ids;
                if (battle)
                {
                    CardBattlePoolConfigure bp;
                    if (StaticConfigure.Card.BattlePoolDict.TryGetValue(poolId, out bp) && bp != null)
                        foreach (CardBattlePoolConfigureItem it in bp.CardBattlePoolConfigureItems)
                            AddAwardCard(ids, it.CardId);
                }
                else
                {
                    CardEffectPoolConfigure ep;
                    if (StaticConfigure.Card.EffectPoolDict.TryGetValue(poolId, out ep) && ep != null)
                        foreach (CardEffectPoolConfigureItem it in ep.CardEffectPoolConfigureItems)
                            AddAwardCard(ids, it.CardId);
                }
            }
            catch (Exception e) { PveLog.W("[award] pool EX " + e.Message); }
            return ids;
        }

        private static void AddAwardCard(List<int> ids, int cardId)
        {
            if (cardId == 0 || cardId == 21025) return;
            CardInfoConfigure cfg;
            if (!StaticConfigure.Card.InfoDict.TryGetValue(cardId, out cfg) || cfg == null) return;
            if (cfg.IsDedicated) return;
            ids.Add(cardId);
        }

        // Card 21025 罪证嫌疑: at end of a round, every copy still in hand is consumed
        // and its holder gains 1 clue (buff 10013). Processed at the next round start.
        private async UniTask ConsumeClueCards(int round)
        {
            if (PveWorld.LastClueCardRound == round) return;
            PveWorld.LastClueCardRound = round;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            foreach (BattlePlayerData h in PveBoard.Heroes())
            {
                int n = 0;
                List<HandCardData> consumed = new List<HandCardData>();
                foreach (HandCardData c in h.cardContainer._HandCards)
                    if (c.CardId == 21025) consumed.Add(c);
                foreach (HandCardData c in consumed)
                    if (h.cardContainer._HandCards.Remove(c)) n++;
                if (n > 0)
                {
                    await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                    {
                        Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = 21025 },
                        PlayerId = h.player.Id,
                        EffectDatas = { cm.GetCardUpdate(h.player.Id, h.cardContainer._CardInfos) }
                    });
                    await PveData.AddClue(h.player.Id, n, "21025 罪证嫌疑 consumed at round end");
                }
            }
        }

        private RepeatedField<int> EffectValues(MapEventInfoConfigure cfg, int type)
        {
            MapEventInfoConfigureMapEventEffectConfigss eff;
            if (cfg.MapEventEffectConfigs.TryGetValue(type, out eff) && eff != null) return eff.Values;
            return new RepeatedField<int>();
        }

        private async UniTask FireProgressEvent(MapEventInfoConfigure cfg)
        {
            PveLog.W("[event] === map event " + cfg.Id + " trigger at progress "
                + SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.GameProgress);
            foreach (KeyValuePair<int, MapEventInfoConfigureMapEventEffectConfigss> eff in cfg.MapEventEffectConfigs)
                PveLog.W("[event] cfg effect type=" + eff.Key + " vals=" + string.Join(",", eff.Value.Values));

            try
            {
                await MonoSingletonProvider<NetManager>.inst.RPC.MapEventS2C.OnMapEventS2CServerCallBackAsync(new MapEventS2C
                {
                    EventId = cfg.Id
                }, 0, isDispatch: true);
            }
            catch (Exception e) { PveLog.W("[event] MapEventS2C fail " + e.Message); }

            // Official fixed spawn table (work-gap/reverse-spawn/coordinates.json, from the
            // 2026-12-14 official 82016 replay). No occupancy check, no relocation, exact
            // land/front for every fixed monster. Attribute changes are applied after all
            // spawns so the new monsters receive them too.
            int spawnedForEvent = 0;
            for (int i = 0; i < PveBoard82016.EventSpawns.Length; i++)
            {
                PveBoard82016.EventSpawn sp = PveBoard82016.EventSpawns[i];
                if (sp.EventId != cfg.Id) continue;
                await SpawnMonsterAt(sp.MonsterId, sp.LandId, sp.FrontId, "event" + cfg.Id);
                spawnedForEvent++;
            }
            if (spawnedForEvent == 0)
            {
                PveLog.W("[event] " + cfg.Id + " has no local spawn plan; only MapEventS2C dispatched");
                return;
            }
            PveLog.W("[event] " + cfg.Id + " spawned " + spawnedForEvent + " fixed monsters");
            // 32122 / 32124 apply "all monsters atk+1/def+1" AFTER the spawns.
            if (cfg.Id == 32122 || cfg.Id == 32124)
                await ChangeMonsterAttr(EffectValues(cfg, 3), cfg.Id);
        }

        private async UniTask ChangeMonsterAttr(RepeatedField<int> vals, int eventId = 0)
        {
            int atk = vals.Count > 0 ? vals[0] : 0;
            int def = vals.Count > 1 ? vals[1] : 0;
            // Room.MonsterAtkAdd/MonsterDefAdd are the official global increments the
            // client adds in BattleProperty.UpdateBattleData: every monster created AFTER
            // this event (later events, 1068 new-entity revive, lost-instance respawn)
            // must inherit them. Existing monsters are updated directly below (their
            // BattleProperty was built before the field changed).
            try
            {
                RoomInfo ri = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (ri != null && ri.info != null)
                {
                    ri.info.MonsterAtkAdd += atk;
                    ri.info.MonsterDefAdd += def;
                    PveLog.W("[event] global monster attr add -> atk+" + ri.info.MonsterAtkAdd
                        + " def+" + ri.info.MonsterDefAdd + " (Room.MonsterAtkAdd/DefAdd)");
                }
            }
            catch (Exception e) { PveLog.W("[event] global monster attr EX " + e.Message); }
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            for (int i = 0; i < pds.Count; i++)
            {
                if (pds[i].characterType != CharacterType.Monster) continue;
                UpdateHeroAttrS2C msg = new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Event, Id = eventId }
                };
                msg.EffectDatas.Add(cm.GetAtkUpdate(pds[i].player.Id, atk));
                msg.EffectDatas.Add(cm.GetDefUpdate(pds[i].player.Id, def));
                await cm.CreateUpdateAttrData(msg);
            }
            PveLog.W("monster attr +" + atk + "/+" + def);
        }

        private async UniTask GrantCardToHeroes(RepeatedField<int> vals)
        {
            int cardId = vals.Count > 0 ? vals[0] : 21002;
            List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            for (int i = 0; i < pds.Count; i++)
            {
                if (pds[i].characterType != CharacterType.Hero || pds[i].CharacterInst == null) continue;
                pds[i].cardContainer._HandCards.Add(HandCardData.GetTutorialHandCardData(cardId));
                HeroAttrEffect cu = cm.GetCardUpdate(pds[i].player.Id, pds[i].cardContainer._CardInfos);
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Event },
                    PlayerId = pds[i].player.Id,
                    EffectDatas = { cu }
                });
            }
        }

        private async UniTask ActivateMissions()
        {
            TutorialBoardMissionManager mm = TutorialGame.GetSystem<TutorialBoardManager>().missionManager;
            FieldInfo misField = typeof(TutorialBoardMissionManager).GetField("_mapMissions", BindingFlags.NonPublic | BindingFlags.Instance);
            IDictionary dict = (IDictionary)misField.GetValue(mm);
            foreach (DictionaryEntry de in dict)
            {
                PveMission m = de.Value as PveMission;
                if (m != null) await m.TryActiveMapMission();
            }
        }

        // ---------------- end of game ----------------

        public async UniTask FinishGame(bool win)
        {
            if (_ended) return;
            _ended = true;
            try { PveRelicReward.CancelAndHide(); PveRelicShop.Reset(); } catch { }
            TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
            PveLog.W("FinishGame win=" + win);
            if (win)
            {
                // SetTutorialStatus(Success) already calls GamePlayManager.GameEnd().
                gm.SetTutorialStatus(TutorialStatus.Success);
                await UniTask.CompletedTask;
                return;
            }
            // FAILURE: SetTutorialStatus(Failure) does NOT end the run (only Success calls
            // GameEnd). Perform the explicit end chain so the settlement/Home transition
            // actually happens; never only cancel the CTS (Run would return silently).
            gm.SetTutorialStatus(TutorialStatus.Failure);
            GamePlayManager gpm = null;
            try { gpm = TutorialGame.GetSystem<GamePlayManager>(); } catch (Exception e) { PveLog.W("gameplay manager missing " + e.Message); }
            if (gpm == null)
            {
                PveLog.W("[coop] ERROR GamePlayManager missing for failure end chain");
                await UniTask.CompletedTask;
                return;
            }
            // Cancel first so the loop cannot start another player turn, then let the
            // current RoundStart stack unwind for one frame before GameEnd/TutorialEnd
            // unloads the scene (avoids re-entering GameEnd inside the mission await).
            try { gpm.CancellationTokenSource.Cancel(); } catch (Exception e) { PveLog.W("[coop] cancel EX " + e.Message); }
            await UniTask.DelayFrame(1);
            PveLog.W("[coop] explicit failure end chain: GamePlayManager.GameEnd()");
            await gpm.GameEnd();
        }

        public override async UniTask TutorialEnd()
        {
            TutorialStatus st = TutorialStatus.Failure;
            try { st = TutorialGame.GetSystem<TutorialBoardManager>().gameManager.TutorialStatus; } catch { }
            bool win = st == TutorialStatus.Success;
            int finalRound = 0;
            try { finalRound = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.Round; } catch { }
            int cluesCollected = 0;
            try
            {
                RoomInfo ri = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo;
                if (ri != null && ri.info != null) cluesCollected = ri.info.ClueNum;
            }
            catch { }
            int deaths = PveWorld.DeathProgress;
            int bossHp = 0;
            try
            {
                if (PveWorld.BossId != 0L)
                {
                    BattlePlayerData bossPd = PveData.PD(PveWorld.BossId);
                    if (bossPd != null && bossPd.Property != null) bossHp = Mathf.Max(0, bossPd.Property.HP.Value);
                }
            }
            catch { }

            PveLog.W("PVE END win=" + win + " round=" + finalRound + " clues=" + cluesCollected + " deaths=" + deaths + " bossHp=" + bossHp);
            try { OnMatchFinished?.Invoke(win, finalRound, cluesCollected, deaths, bossHp); } catch (Exception e) { PveLog.W("OnMatchFinished EX " + e.Message); }

            UninstallAllOfflineHooks();
            PveRelicLedger.Dump("session end");
            PveRelicLedger.Reset();
            PveRelicContend.Reset();
            PveCoop.RestoreAccount();
            PveCoop.ResetSession();
            Time.timeScale = 1f;

            try { await SimpleSingletonProvider<UIManager>.inst.upgradeWindow.ShowPVETip(win); } catch (Exception e) { PveLog.W("pvetip fail " + e.Message); }
            try { SimpleSingletonProvider<GameLogicManager>.inst.room.roomController.SwitchRoomState(null, RoomStateType.SETTLEMENT); } catch (Exception e) { PveLog.W("state fail " + e.Message); }
            try { await SimpleSingletonProvider<SceneManager>.inst.LoadSceneAsync(SceneType.Home, "Home"); } catch (Exception e) { PveLog.W("home fail " + e.Message); }
        }

        public static void UninstallAllOfflineHooks()
        {
            try { PveRelicReward.CancelAndHide(); } catch { }
            try { PveMonsterHooks.Uninstall(); } catch { }
            try { PveRelicReward.Uninstall(); } catch { }
            try { PveRelicShop.Uninstall(); } catch { }
            try { PveRelicContend.Uninstall(); } catch { }
            try { PveCoopInstall.UninstallRuntime(); } catch { }
            try { PveNurtureShopHook.Uninstall(); } catch { }
            try { PveSkillRpc.Uninstall(); } catch { }
            try { PveSelectCardRpc.Uninstall(); } catch { }
            try { PveShopRpc.Uninstall(); } catch { }
            try { PveCardHook.Uninstall(); } catch { }
            try { PveHeroSelect.Uninstall(); } catch { }
            HideOfflineBattlePopups();
        }

        public static void HideOfflineBattlePopups()
        {
            try
            {
                if (!SimpleSingletonProvider<UIManager>.hasInstance) return;
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                if (ui == null) return;
                FieldInfo f = typeof(UIManager).GetField("propUpWindows", BindingFlags.Instance | BindingFlags.Public);
                if (f != null && f.GetValue(ui) is IEnumerable list)
                {
                    List<BaseWindow> toHide = new List<BaseWindow>();
                    foreach (object o in list)
                    {
                        BaseWindow bw = o as BaseWindow;
                        if (bw == null || bw.isDisposed || !bw.isShowing) continue;
                        if (bw is RelicWindow || bw is LandRelicWindow || bw is LandShopWindow
                            || bw is FightWindow || bw is LandFillingStationWindow
                            || bw is BattleSelectMonsterWindow || bw is LoseCardWindow || bw is CardWindow)
                        {
                            toHide.Add(bw);
                        }
                    }
                    for (int i = 0; i < toHide.Count; i++)
                    {
                        try { toHide[i].Hide(); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // 82016 progress events (32121..32124)
    // ------------------------------------------------------------------
    public class PveMapEvent : BaseMapEvent
    {
        private readonly MapEventInfoConfigure _cfg;
        public PveMapEvent(int id)
        {
            if (!StaticConfigure.MapEvent.InfoDict.TryGetValue(id, out _cfg))
                PveLog.W("map event cfg missing " + id);
        }
        public override UniTask TryActiveEvent() { return UniTask.CompletedTask; }
    }

    // ------------------------------------------------------------------
    // 82016 PVE missions (321100..321130) - kill monster counters
    // ------------------------------------------------------------------
    public class PveMission : BaseMapMission, IKillMonsterMission
    {
        private readonly int _id;
        private readonly List<int> _targetMonsters = new List<int>();

        public PveMission(int id)
        {
            _id = id;
            if (!StaticConfigure.PVEMission.InfoDict.TryGetValue(id, out _missionInfo))
            {
                PveLog.W("mission cfg missing " + id);
                return;
            }
            int num = 0;
            List<int> ids = new List<int>();
            // MissionTargetConfigs maps target type -> values; type 1 = KillMonster, Values[0]=count, Values[1..]=monster ids
            foreach (KeyValuePair<int, PVEMissionInfoConfigureMissionTargetConfigss> kv in _missionInfo.MissionTargetConfigs)
            {
                if (kv.Key != 1) continue;
                var vals = kv.Value.Values;
                if (vals.Count >= 2)
                {
                    num = vals[0];
                    for (int i = 1; i < vals.Count; i++) ids.Add(vals[i]);
                }
            }
            _targetMonsters.AddRange(ids);
            MapMission mm = new MapMission
            {
                MissionState = MapMission.Types.State.None,
                MissionId = id
            };
            MapMissionTarget target = new MapMissionTarget
            {
                TargetNum = num,
                TargetType = MapMissionTarget.Types.Type.KillMonster
            };
            for (int i = 0; i < ids.Count; i++) target.TargetId.Add(ids[i]);
            mm.Targets.Add(target);
            _mapMissionNotifyS2C = new MapMissionNotifyS2C { Mission = mm };
            PveLog.W("mission " + id + " kill " + num + "x[" + string.Join(",", ids) + "]");
        }

        public override async UniTask TryActiveMapMission()
        {
            if (_missionInfo == null || _mapMissionNotifyS2C == null) return;
            RoomInfo room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
            if (room == null) return;
            int trigger = _missionInfo.Triggerparams.GetSafeByIndex(0);
            if (room.GameProgress < trigger) return;
            if (_mapMissionNotifyS2C.Mission.MissionState == MapMission.Types.State.Accept) return;
            _mapMissionNotifyS2C.Mission.MissionState = MapMission.Types.State.Accept;
            PveLog.W("mission " + _id + " accepted at progress " + room.GameProgress);
            await SendMapMissionData();
        }

        public async UniTask TryUpdateKillMonsterProgress(long playerId)
        {
            if (_mapMissionNotifyS2C == null) return;
            if (_mapMissionNotifyS2C.Mission.MissionState != MapMission.Types.State.Accept) return;
            BattlePlayerData pd = SimpleSingletonProvider<GameLogicManager>.inst.battle.GetPlayerDataById(playerId);
            if (pd == null) return;
            int monsterId = pd.player.Hero.HeroId;
            if (!_targetMonsters.Contains(monsterId)) return;
            foreach (MapMissionTarget target in _mapMissionNotifyS2C.Mission.Targets)
            {
                // Official replay: target_num is NOT clamped (it can go negative; only
                // the display differs). Completion still tests <= 0.
                if (target.TargetId.Contains(monsterId)) target.TargetNum = target.TargetNum - 1;
            }
            PveLog.W("mission " + _id + " kill " + monsterId + " left=" + _mapMissionNotifyS2C.Mission.Targets[0].TargetNum);
            await SendMapMissionData();
        }

        public override async UniTask GrantRewards()
        {
            if (_mapMissionNotifyS2C == null) return;
            var st = _mapMissionNotifyS2C.Mission.MissionState;
            if (st == MapMission.Types.State.None || st == MapMission.Types.State.Complete) return;
            foreach (MapMissionTarget target in _mapMissionNotifyS2C.Mission.Targets)
            {
                if (target.TargetNum > 0) return;
            }
            _mapMissionNotifyS2C.Mission.MissionState = MapMission.Types.State.Complete;
            PveLog.W("[mission] " + _id + " complete -> reward");
            await SendMapMissionData();
            await PveClues.OnMissionCompleted(_id);
            await GrantEnhancementChips();
            ApplyProgressDelta();
        }

        // Reward text is authoritative: "所有角色获得 强化筹码*1" (all characters get one
        // enhancement chip). RewardConfigs[1] is PVEMissionRewardType.GainRelic and its
        // Values[0] is the PROBABILITY LEVEL (1/2/3), NOT a fixed quality:
        //   321100 [1] -> 60/37/3, 321110 [2] -> 40/45/15, 321120 [2] -> 40/45/15,
        //   321130 [3] -> 25/50/25   (wiki.biligame 筹码 page, 异变图书馆 map page)
        // Those three tables are exactly Upgrade[4] Star1/2/3 RelicWeights
        // (60000/37000/3000, 40000/45000/15000, 25000/50000/25000), and 82016 declares
        // Upgrade=[4] in GameMode 4 and 9. So: level -> Star -> RelicWeights -> random
        // quality -> random chip of that quality from the map's pool.
        // Rolls are independent per hero (each character is rewarded individually); the
        // local session only has one hero.
        private async UniTask GrantEnhancementChips()
        {
            int level = 0;
            PVEMissionInfoConfigureRewardConfigss rc;
            if (_missionInfo.RewardConfigs.TryGetValue(1, out rc) && rc != null && rc.Values.Count > 0)
                level = rc.Values[0];
            if (level <= 0)
            {
                PveLog.W("[mission] " + _id + " no RewardConfigs type1 -> no chip offered");
                return;
            }
            int plan = PveRelicReward.UpgradePlan();
            RepeatedField<int> weights = PveRelicReward.WeightsFor(plan, level);
            if (weights == null)
            {
                PveLog.W("[mission] " + _id + " ERROR no Upgrade weights for plan=" + plan + " tier=" + level
                    + "; no offer (not fabricated)");
                return;
            }
            PveLog.W("[mission] " + _id + " reward type=GainRelic tier=" + level + " plan=" + plan
                + " weights=[" + JoinWeights(weights) + "] -> per-hero 3-choice (official 82016 D3);"
                + " task first slot NOT fixed (SupLv=0)");
            List<BattlePlayerData> pds = SimpleSingletonProvider<GameLogicManager>.inst.battle.PlayerDatas;
            int offers = 0, granted = 0;
            for (int i = 0; i < pds.Count; i++)
            {
                if (pds[i].characterType != CharacterType.Hero) continue;
                long pid = pds[i].player.Id;
                offers++;
                int chip = await PveRelicReward.OfferTask(pid, level,
                    "mission " + _id + " reward tier=" + level + " seat=P" + (pds[i].player.ChangeSlot + 1));
                if (chip == 0)
                {
                    PveLog.W("[mission] " + _id + " " + PveRelics.PlayerTag(pds[i])
                        + " made no chip choice / pool empty -> nothing granted for this seat");
                    continue;
                }
                granted++;
                PveLog.W("[mission] " + _id + " " + PveRelics.PlayerTag(pds[i]) + " chose chip=" + chip
                    + " " + PveRelics.Name(chip) + " (independent per-seat roll; no shared offer)");
            }
            PveLog.W("[mission] " + _id + " task reward: " + offers + " independent 3-choice offers, "
                + granted + " chips granted (four seats sequential, manually chosen)");
        }

        private static string JoinWeights(RepeatedField<int> weights)
        {
            if (weights == null) return "";
            List<string> s = new List<string>();
            for (int i = 0; i < weights.Count; i++) s.Add(weights[i].ToString());
            return string.Join("/", s);
        }

        private static string QualityName(int quality)
        {
            switch (quality)
            {
                case 1: return "Blue";
                case 2: return "Purple";
                case 3: return "Orange";
                default: return "?";
            }
        }

        // RewardConfigs type 3 value -1 = "进度-1": it decrements GameProgress itself
        // (official replay: after the mission, round advances while progress stays put).
        // A1 uses ProgressPenalty in the round formula progress = round - penalty + deaths;
        // the reduction becomes visible at the next round start (round boundary), which is
        // when the official replay shows it.
        private void ApplyProgressDelta()
        {
            PVEMissionInfoConfigureRewardConfigss rc;
            if (!_missionInfo.RewardConfigs.TryGetValue(3, out rc) || rc == null || rc.Values.Count == 0) return;
            int delta = rc.Values[0];
            if (delta == 0) return;
            if (delta < 0)
            {
                PveWorld.ProgressPenalty += -delta;
                PveLog.W("[mission] " + _id + " progress " + delta + " -> ProgressPenalty="
                    + PveWorld.ProgressPenalty + " (next round progress = round - penalty + deaths)");
            }
            else
            {
                PveWorld.ProgressPenalty = Mathf.Max(0, PveWorld.ProgressPenalty - delta);
                PveLog.W("[mission] " + _id + " progress +" + delta + " -> ProgressPenalty="
                    + PveWorld.ProgressPenalty);
            }
        }
    }

    // ------------------------------------------------------------------
    // Bootstrap: kicked from Frida, hops to Unity main thread, builds the local room
    // ------------------------------------------------------------------
    public class Bootstrap
    {
        public static Bootstrap Current;

        // Called from the patched GameLogic.TutorialLogic.StartTutorial. The account still has
        // an unfinished novice tutorial, so the login flow would otherwise auto-launch the
        // tutorial room; the local PVE is a deliberate entry, so just land on Home instead.
        public static void SkipAutoTutorial()
        {
            PveLog.W("SkipAutoTutorial: login auto-tutorial suppressed, open Home");
            try { SimpleSingletonProvider<UIManager>.inst.OpenPanel(UIPanelType.Home).Forget(); }
            catch (Exception e) { PveLog.W("SkipAutoTutorial fail " + e.Message); }
        }

        // Tutorial entry (OpenTutorialB / StartTutorialScene1002 / legacy Frida entry) and
        // practice entry (单人模式 -> 练习模式 -> 82016) are independent local modes. The
        // boot patch calls Kick() from tutorial buttons and KickPractice() from the
        // practice hijack. The mode is assigned only after the guards, so a previous
        // session's mode can never leak into the next room.
        public enum EntrySource { Tutorial = 0, Practice = 1 }
        public static EntrySource Entry = EntrySource.Practice;
        public static bool PracticeEntry { get { return Entry == EntrySource.Practice; } }
        public static bool TutorialEntry { get { return Entry == EntrySource.Tutorial; } }

        public static int ConfiguredDifficulty = 0;
        public static bool ConfiguredTutorialBoost = false;
        public static int[] QuickPresetHeroIds = null;

        private static bool _starting;
        private static bool _needsCleanup;

        public static bool IsStarting { get { return _starting; } }
        public static bool IsSessionRunning { get { return LocalSessionAlive(); } }

        public void KickPractice()
        {
            PveLog.W("KickPractice: practice-mode local entry for 82016");
            ConfiguredTutorialBoost = false;
            QuickPresetHeroIds = null;
            KickFrom(EntrySource.Practice);
        }

        public void Kick()
        {
            // OpenTutorialB / StartTutorialScene1002 / legacy Frida test entry.
            PveLog.W("Kick: tutorial-entry local game for 82016");
            ConfiguredTutorialBoost = true;
            QuickPresetHeroIds = null;
            KickFrom(EntrySource.Tutorial);
        }

        public void KickManual(int difficultyIndex, bool tutorialBoost)
        {
            ConfiguredDifficulty = Mathf.Clamp(difficultyIndex, 0, 3);
            ConfiguredTutorialBoost = tutorialBoost;
            QuickPresetHeroIds = null;
            PveLog.W("KickManual: difficulty=" + ConfiguredDifficulty + " boost=" + ConfiguredTutorialBoost);
            KickFrom(tutorialBoost ? EntrySource.Tutorial : EntrySource.Practice);
        }

        public void KickQuickStart(int[] presetHeroIds, int difficultyIndex, bool tutorialBoost)
        {
            ConfiguredDifficulty = Mathf.Clamp(difficultyIndex, 0, 3);
            ConfiguredTutorialBoost = tutorialBoost;
            QuickPresetHeroIds = (presetHeroIds != null && presetHeroIds.Length >= PveCoop.SeatCount)
                ? (int[])presetHeroIds.Clone()
                : new int[] { 125, 120, 122, 107 };
            PveLog.W("KickQuickStart: difficulty=" + ConfiguredDifficulty + " boost=" + ConfiguredTutorialBoost
                + " heroes=[" + string.Join(",", QuickPresetHeroIds) + "]");
            KickFrom(tutorialBoost ? EntrySource.Tutorial : EntrySource.Practice);
        }

        public static async UniTask AbortAndReturnHome()
        {
            PveLog.W("[abort] AbortAndReturnHome requested");
            Time.timeScale = 1f;
            try { PveRelicReward.CancelAndHide(); PveRelicShop.Reset(); PveHeroSelect.Cancel(); PveManager.HideOfflineBattlePopups(); } catch { }
            try
            {
                if (PveManager.Current != null)
                {
                    await PveManager.Current.FinishGame(false);
                    PveManager.HideOfflineBattlePopups();
                    return;
                }
            }
            catch (Exception e) { PveLog.W("[abort] FinishGame EX " + e.Message); }
            try { PveHeroSelect.Cancel(); } catch { }
            await CleanupStaleSession();
            ResetSession();
            try
            {
                SceneManager sm = SimpleSingletonProvider<SceneManager>.inst;
                if (sm != null && sm.currentType.Value != SceneType.Home)
                    await sm.LoadSceneAsync(SceneType.Home, "Home");
            }
            catch (Exception e) { PveLog.W("[abort] home load EX " + e.Message); }
            PveManager.HideOfflineBattlePopups();
        }

        private void KickFrom(EntrySource source)
        {
            PveLog.W("[entry] source=" + source + " tutorialBoost=" + (source == EntrySource.Tutorial));
            if (Current != null)
            {
                if (_starting)
                {
                    PveLog.W("Bootstrap.KickFrom ignored: local PVE session is starting");
                    return;
                }
                if (LocalSessionAlive())
                {
                    PveLog.W("Bootstrap.KickFrom ignored: a local PVE session is running");
                    return;
                }
                // Surrender / FinishGame unloads the battle scene but the DontDestroy
                // PveManager and Bootstrap.Current survive. Drop that stale session so a
                // second local game can be created.
                PveLog.W("Bootstrap.KickFrom: stale local PVE session found (scene/room not running), cleaning up");
                _needsCleanup = true;
            }
            Entry = source;
            Current = this;
            _starting = true;
            PveLog.W("Bootstrap.KickFrom caller: " + Environment.StackTrace);
            Run().Forget();
        }

        private static bool LocalSessionAlive()
        {
            try
            {
                SceneManager sm = SimpleSingletonProvider<SceneManager>.inst;
                if (sm == null || sm.currentType.Value != SceneType.Battle) return false;
                RoomLogic room = SimpleSingletonProvider<GameLogicManager>.inst.room;
                if (room == null || !room.IsInRoom || room.curRoomInfo == null || room.curRoomInfo.MapId != 82016) return false;
                if (room.roomController.roomStateType != RoomStateType.RUNNING) return false;
                return PveManager.Current != null;
            }
            catch { return false; }
        }

        private static async UniTask CleanupStaleSession()
        {
            PveLog.W("[cleanup] destroying stale local PveManager and clearing room state");
            PveManager.UninstallAllOfflineHooks();
            try { PveRelicReward.Reset(); PveRelicShop.Reset(); PveRelicContend.Reset(); PveRelicLedger.Reset(); } catch { }
            try { PveCoop.RestoreAccount(); PveCoop.ResetSession(); } catch { }
            Time.timeScale = 1f;
            try
            {
                PveManager pm = PveManager.Current;
                PveManager.Current = null;
                if (pm != null && pm.gameObject != null)
                {
                    pm.enabled = false;
                    UnityEngine.Object.Destroy(pm.gameObject);
                }
            }
            catch (Exception e) { PveLog.W("[cleanup] destroy manager fail " + e.GetType().Name + " " + e.Message); }
            try
            {
                if (SimpleSingletonProvider<LandManager>.inst.MapGimmickManager is PveManager)
                    SimpleSingletonProvider<LandManager>.inst.MapGimmickManager = null;
            }
            catch (Exception e) { PveLog.W("[cleanup] clear gimmick fail " + e.Message); }
            try
            {
                GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
                glm.room.roomController.ClearRoom();
                glm.room.ClearRoomInfo();
            }
            catch (Exception e) { PveLog.W("[cleanup] clear room fail " + e.GetType().Name + " " + e.Message); }
            // Let PveManager.OnDestroy run (TutorialGame.Dispose + ReflectionHelper.Clear).
            await UniTask.DelayFrame(3);
        }

        // Cancelled selection / failed local start must not permanently block the entry.
        public static void ResetSession()
        {
            PveLog.W("Bootstrap.ResetSession: local PVE session cleared");
            try { PveCoop.RestoreAccount(); } catch { }
            try { PveRelicReward.Uninstall(); PveRelicReward.Reset(); } catch { }
            try { PveRelicContend.Reset(); PveRelicLedger.Reset(); } catch { }
            Current = null;
        }

        private async UniTaskVoid Run()
        {
            await UniTask.Yield(PlayerLoopTiming.Update); // -> Unity main thread
            bool started = false;
            try
            {
                if (_needsCleanup)
                {
                    _needsCleanup = false;
                    await CleanupStaleSession();
                }
                // Entered from the tutorial B button: close its selection window before
                // replacing the scene. The original OpenTutorialB is patched to call us.
                try
                {
                    SimpleSingletonProvider<UIManager>.inst.selectTutorial.Hide();
                    PveLog.W("tutorial select window hidden");
                }
                catch (Exception e) { PveLog.W("hide tutorial window fail " + e.Message); }
                // Entered from Home -> 开始游戏 -> PVE 合作挑战: close the match entrance
                // panel so the board scene is not covered by it.
                try
                {
                    UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                    if (ui.currentPanel != null && ui.currentPanel.config.PanelType == UIPanelType.MatchEntrance)
                    {
                        PveLog.W("closing MatchEntrance panel");
                        await ui.ReturnHomePanelDirectly();
                        PveLog.W("MatchEntrance closed");
                    }
                }
                catch (Exception e) { PveLog.W("close match entrance fail " + e.Message); }
                PveLog.W("bootstrap on main thread, scene=" + SimpleSingletonProvider<SceneManager>.inst.currentType.Value);
                await EnsureHome();
                await StartPve();
                started = PveManager.Current != null;
            }
            catch (Exception e)
            {
                PveLog.W("BOOT EX " + e.GetType().Name + ": " + e.Message);
                PveLog.W(e.StackTrace);
            }
            finally
            {
                _starting = false;
                if (!started && Current == this)
                {
                    PveLog.W("Bootstrap.Run: local PVE session did not start, reset entry");
                    ResetSession();
                }
            }
        }

        private async UniTask EnsureHome()
        {
            SceneManager sm = SimpleSingletonProvider<SceneManager>.inst;
            if (sm.currentType.Value != SceneType.Home && sm.currentType.Value != SceneType.Login)
            {
                PveLog.W("not home (" + sm.currentType.Value + "), loading Home");
                try { await sm.LoadSceneAsync(SceneType.Home, "Home"); } catch (Exception e) { PveLog.W("home load fail " + e.Message); }
            }
            if (sm.currentType.Value == SceneType.Login)
            {
                PveLog.W("at login scene, trigger OnLogin");
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                for (int attempt = 0; attempt < 3 && sm.currentType.Value == SceneType.Login; attempt++)
                {
                    try
                    {
                        try { ui.notice.Hide(); } catch { }
                        await UniTask.Delay(300);
                        LoginPanel lp = ui.currentPanel as LoginPanel;
                        if (lp == null)
                        {
                            IBasePanel panel = await ui.OpenPanel(UIPanelType.Login);
                            lp = panel as LoginPanel;
                        }
                        PveLog.W("login attempt " + attempt + " panel=" + (lp == null ? "null" : "ok"));
                        if (lp != null && lp.ILoginComponent != null)
                        {
                            lp.ILoginComponent.OnLogin();
                            PveLog.W("OnLogin invoked");
                        }
                    }
                    catch (Exception e) { PveLog.W("login EX " + e.GetType().Name + " " + e.Message); }
                    for (int i = 0; i < 8; i++)
                    {
                        await UniTask.Delay(1000);
                        if (sm.currentType.Value != SceneType.Login) break;
                    }
                }
            }
            await WaitHome(90f);
        }

        private async UniTask WaitHome(float seconds)
        {
            SceneManager sm = SimpleSingletonProvider<SceneManager>.inst;
            for (int i = 0; i < (int)(seconds * 10); i++)
            {
                if (sm.currentType.Value == SceneType.Home && sm.loadingScene.Value.stateType == SceneStateType.End) return;
                await UniTask.Delay(100);
            }
            PveLog.W("WaitHome timeout, scene=" + sm.currentType.Value + " state=" + sm.loadingScene.Value.stateType);
        }

        public async UniTask StartPve()
        {
            GameLogicManager glm = SimpleSingletonProvider<GameLogicManager>.inst;
            // Runtime config 232 declares Mids=[23] -> Map_023 (verified in pve.log).
            // The cfg/Map.bytes snapshot with Mids=[46] belongs to a different config and
            // has no Map_046 asset in this build. Never patch/forge a scene: keep the
            // declared value, validate it, and fail loudly if it is not the extracted board.
            MapInfoConfigure mapInfo = StaticConfigure.Map.InfoDict[82016];
            int declaredMid = mapInfo.Mids.Count > 0 ? mapInfo.Mids[0] : -1;
            MapSceneConfigure declaredScene = null;
            bool hasScene = declaredMid >= 0 && StaticConfigure.Map.SceneDict.TryGetValue(declaredMid, out declaredScene)
                && declaredScene != null && !string.IsNullOrEmpty(declaredScene.AssetName);
            PveLog.W("[map-restore] declared Mids=[" + string.Join(",", mapInfo.Mids) + "] scene" + declaredMid
                + "=" + (hasScene ? declaredScene.AssetName : "MISSING") + " expected=" + PveBoard82016.SceneKey);
            if (!hasScene)
            {
                PveLog.W("[map-restore] ERROR declared scene " + declaredMid + " has no asset in this build"
                    + (declaredMid == 46 ? " (Map_046 does not exist; cfg/ snapshot is not runtime data)" : "")
                    + ", refusing to fabricate a board");
                return;
            }
            if (declaredMid != 23 || declaredScene.AssetName != PveBoard82016.SceneKey)
            {
                PveLog.W("[map-restore] ERROR declared scene " + declaredMid + " -> " + declaredScene.AssetName
                    + " is not the extracted 82016 board " + PveBoard82016.SceneKey + "; refusing to load the wrong map");
                return;
            }
            PveLog.W("[map-restore] using declared Map_023, 42-land table will be verified after scene load");

            UIManager uiPane = SimpleSingletonProvider<UIManager>.inst;
            List<PveSeat> seats = new List<PveSeat>();
            bool picked = false;
            if (QuickPresetHeroIds != null && QuickPresetHeroIds.Length >= PveCoop.SeatCount)
            {
                try
                {
                    picked = BuildQuickStartSeats(glm, QuickPresetHeroIds, seats);
                }
                catch (Exception e)
                {
                    PveLog.W("[select] quick-start seats EX " + e.GetType().Name + " " + e.Message);
                    picked = false;
                }
            }
            else
            {
                try
                {
                    uiPane.TryShowBackground().Forget();
                    PveLog.W("[select] four-seat official RoomHero flow (single-character entry removed)");
                    try { uiPane.notice.Hide(); } catch { }
                    try { glm.room.roomController?.ClearRoom(); } catch (Exception e) { PveLog.W("select clear fail " + e.Message); }
                    picked = await PveCoopSelection.Run(glm, uiPane, seats);
                }
                catch (Exception e)
                {
                    PveHeroSelect.Uninstall();
                    PveLog.W("[select] four-seat RoomHero flow fail " + e.GetType().Name + " " + e.Message);
                    PveLog.W(e.StackTrace);
                    picked = false;
                }
            }
            if (!picked || seats.Count != PveCoop.SeatCount)
            {
                PveLog.W("[select] four-seat selection not completed -> back to home (no single-character fallback)");
                try { await uiPane.ReturnHomePanelDirectly(); } catch { }
                try { glm.room.roomController?.ClearRoom(); } catch { }
                PveCoop.RestoreAccount();
                Bootstrap.ResetSession();
                return;
            }
            for (int i = 0; i < seats.Count; i++)
            {
                if (!seats[i].Picked || seats[i].HeroId == 0)
                {
                    PveLog.W("[select] seat " + (i + 1) + " incomplete -> back to home");
                    try { await uiPane.ReturnHomePanelDirectly(); } catch { }
                    try { glm.room.roomController?.ClearRoom(); } catch { }
                    PveCoop.RestoreAccount();
                    Bootstrap.ResetSession();
                    return;
                }
            }
            PveLog.W("[select] chosen four seats: " + PveCoop.DescribeSeats());
            try { uiPane.guide.HideGuide(); } catch { }
            try { uiPane.notice.Hide(); PveLog.W("notice hidden"); } catch (Exception e) { PveLog.W("notice hide fail " + e.Message); }
            try { glm.room.roomController?.ClearRoom(); } catch (Exception e) { PveLog.W("clear fail " + e.Message); }
            await UniTask.Delay(300);
            // P1 must be the current self while the battle room is created (GetSelfInfo).
            PveCoop.SetActiveSeat(0, "battle room build");
            Pve82016Config cfg = new Pve82016Config(seats);
            glm.room.CreateGuidanceRoom(cfg.info);
            await UniTask.DelayFrame(1);
            if (glm.room.curRoomInfo == null)
            {
                PveLog.W("room create failed");
                return;
            }
            PveLog.W("room created id=" + glm.room.curRoomInfo.Id + " map=" + glm.room.curRoomInfo.MapId + " diff=" + glm.room.curRoomInfo.MapDifficultyId
                + " box.affirm=" + (glm.room.curRoomInfo.GetHeroBarById(glm.room.curRoomInfo.GetSelfInfo().Id)?.Affirm));
            // Same READY -> preload -> RUNNING -> BattleStart sequence LoadGuidanceScene
            // performs, without re-opening RoomHero (selection already confirmed).
            glm.room.roomController.SwitchRoomState(null, RoomStateType.READY);
            try { await SimpleSingletonProvider<InternalAssetManager>.inst.PreLoadBattleAsset(); }
            catch (Exception e) { PveLog.W("preload battle asset fail " + e.Message); }
            glm.room.roomController.SwitchRoomState(null, RoomStateType.RUNNING);
            await glm.battle.BattleStart(initialization: true);
            PveLog.W("battle started, lands=" + SimpleSingletonProvider<LandManager>.inst.NodeDict.Count);
            try { SimpleSingletonProvider<UIManager>.inst.notice.Hide(); } catch { }
            GameObject go = new GameObject("Pve82016Manager");
            UnityEngine.Object.DontDestroyOnLoad(go);
            PveManager mgr = go.AddComponent(typeof(PveManager)) as PveManager;
            if (mgr == null) { PveLog.W("AddComponent PveManager failed"); return; }
            SimpleSingletonProvider<LandManager>.inst.MapGimmickManager = mgr;
            await mgr.InitScene(cfg);
            PveLog.W("PVE STARTED");
        }

        private static bool BuildQuickStartSeats(GameLogicManager glm, int[] presetHeroIds, List<PveSeat> seats)
        {
            long accountPid = glm.account.GetPlayerID();
            List<HeroCardData> owned = PveCoopSelection.OwnedHeroes();
            var used = new HashSet<int>();
            seats.Clear();
            int[] fallbackPool = new int[] { 125, 120, 122, 107, 102, 101, 103, 104 };

            for (int i = 0; i < PveCoop.SeatCount; i++)
            {
                int hid = (presetHeroIds != null && i < presetHeroIds.Length) ? presetHeroIds[i] : 0;
                bool valid = hid > 0 && !used.Contains(hid)
                    && StaticConfigure.Character != null
                    && StaticConfigure.Character.InfoDict.ContainsKey(hid);
                if (!valid)
                {
                    for (int j = 0; j < owned.Count; j++)
                    {
                        if (owned[j] != null && owned[j].HeroId > 0 && !used.Contains(owned[j].HeroId))
                        {
                            hid = owned[j].HeroId;
                            valid = true;
                            break;
                        }
                    }
                }
                if (!valid)
                {
                    for (int j = 0; j < fallbackPool.Length; j++)
                    {
                        if (!used.Contains(fallbackPool[j])
                            && StaticConfigure.Character != null
                            && StaticConfigure.Character.InfoDict.ContainsKey(fallbackPool[j]))
                        {
                            hid = fallbackPool[j];
                            valid = true;
                            break;
                        }
                    }
                }
                if (!valid) return false;
                used.Add(hid);
                int skinId = 0;
                try
                {
                    HeroCardData card = glm.heroCard.GetCardData(hid);
                    if (card != null && card.standingPainting != null) skinId = card.standingPainting.ItemID;
                }
                catch { }
                seats.Add(new PveSeat
                {
                    Index = i,
                    PlayerId = i == 0 ? accountPid : (long)Core.Tutorial.Tools.UIDGenerator.NextUID(),
                    HeroId = hid,
                    SkinId = skinId,
                    Picked = true
                });
            }
            if (!PveCoop.InstallAccount())
            {
                PveLog.W("[select] quick-start REFUSE: dynamic self install failed");
                return false;
            }
            PveCoop.Begin(seats);
            PveLog.W("[select] quick-start seats ready: " + PveCoop.DescribeSeats());
            return true;
        }
    }
}
