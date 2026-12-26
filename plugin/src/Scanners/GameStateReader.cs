using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Core.Scene;
using Core.Unit;
using FairyGUI;
using GameLogic;
using Tools;
using UI;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;

namespace XingShu.Advisor.Scanners
{
    public sealed class ScanContext
    {
        public DecisionFrame Frame;
        public GComponent HostPane;
        public readonly Dictionary<int, GObject> ActionTargets = new Dictionary<int, GObject>(12);
    }

    public sealed class BoardTurnScanContext
    {
        public BoardTurnSnapshot Snapshot;
        public GComponent BattleContainer;
        public GComponent HandContainer;
        public readonly Dictionary<string, GObject> NativeTargets = new Dictionary<string, GObject>(12);
    }

    /// <summary>
    /// Strictly read-only public-state scanner for Astral Party modal decision windows
    /// AND live main-board turns (hand cards, skill readiness, move button, monsters, 1..6 landing radar).
    /// Enumerates UIManager.propUpWindows safely without ever calling lazy window getters.
    /// </summary>
    public static class GameStateReader
    {
        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static readonly FieldInfo PropUpWindowsField =
            typeof(UIManager).GetField("propUpWindows", BindingFlags.Instance | BindingFlags.Public);

        private static readonly FieldInfo RelicVailRelicsField =
            typeof(RelicWindow).GetField("vailRelics", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ShopAlreadyCardsField =
            typeof(LandShopWindow).GetField("alreadyCards", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ShopCardItemsField =
            typeof(LandShopWindow).GetField("cardItems", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly PropertyInfo ShopCardGoodsProp =
            typeof(LandShopWindow).GetProperty("CardGoods", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ShopCardGoodsField =
            typeof(LandShopWindow).GetField("CardGoods", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightCardListField =
            typeof(FightWindow).GetField("cardItemList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightAttackCostField =
            typeof(FightWindow).GetField("attackCardCost", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightDefendCostField =
            typeof(FightWindow).GetField("defendCardCost", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightDodgeNoAvailField =
            typeof(FightWindow).GetField("dodgeNoAvailable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo HandPanelCardListField =
            typeof(HandCardPanel).GetField("cardItemList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static bool TryGetBattleContext(out GComponent battleRoot, out long roomId)
        {
            battleRoot = null;
            roomId = 0L;
            if (!SimpleSingletonProvider<SceneManager>.hasInstance
                || SimpleSingletonProvider<SceneManager>.inst.currentType == null
                || SimpleSingletonProvider<SceneManager>.inst.currentType.Value != SceneType.Battle
                || !SimpleSingletonProvider<GameLogicManager>.hasInstance)
            {
                return false;
            }
            var logic = SimpleSingletonProvider<GameLogicManager>.inst;
            var ui = logic.battle?.battleInfo?.UIObject;
            if (ui == null || ui.isDisposed || !ui.visible || !ui.onStage || ui.width < 320f || ui.height < 240f)
            {
                return false;
            }
            battleRoot = ui;
            roomId = logic.room?.curRoomInfo?.Id ?? 0L;
            return true;
        }

        public static ScanContext ScanActiveDecision(AdvisorConfig cfg)
        {
            if (!SimpleSingletonProvider<UIManager>.hasInstance || !SimpleSingletonProvider<GameLogicManager>.hasInstance)
            {
                return null;
            }
            var uiMgr = SimpleSingletonProvider<UIManager>.inst;
            var logic = SimpleSingletonProvider<GameLogicManager>.inst;
            if (uiMgr == null || logic == null || logic.battle == null) return null;

            var self = logic.battle.GetSelfPlayerData();
            if (self == null || self.player == null) return null;

            // Priority order: Fight -> Chip 3-choose-1 -> Shop -> Move Remote Dice
            if (cfg.EnableCombatAdvisor)
            {
                var fightWin = FindShownWindow<FightWindow>(uiMgr);
                if (fightWin != null)
                {
                    var ctx = TryScanFight(logic, self, fightWin);
                    if (ctx != null) return ctx;
                }
            }

            if (cfg.EnableChipAdvisor)
            {
                var relicWin = FindShownWindow<RelicWindow>(uiMgr);
                if (relicWin != null)
                {
                    var ctx = TryScanRelicWindow(logic, self, relicWin);
                    if (ctx != null) return ctx;
                }
            }

            if (cfg.EnableShopAdvisor)
            {
                var shopWin = FindShownWindow<LandShopWindow>(uiMgr);
                if (shopWin != null)
                {
                    var ctx = TryScanShopWindow(logic, self, shopWin);
                    if (ctx != null) return ctx;
                }
            }

            if (cfg.EnableMoveAdvisor)
            {
                var cardWin = FindShownWindow<CardWindow>(uiMgr);
                if (cardWin != null)
                {
                    var ctx = TryScanMoveDiceWindow(logic, self, cardWin);
                    if (ctx != null) return ctx;
                }
            }

            return null;
        }

        public static BoardTurnScanContext ScanBoardTurn(AdvisorConfig cfg)
        {
            if (!TryGetBattleContext(out GComponent battleRoot, out _)) return null;
            var logic = SimpleSingletonProvider<GameLogicManager>.inst;
            var battle = logic?.battle;
            var self = battle?.GetSelfPlayerData();
            if (self == null || self.player == null || self.characterType != CharacterType.Hero) return null;

            var room = logic.room?.curRoomInfo;
            long selfId = self.player.Id;
            long curActorId = battle.curPlayerId;

            var handPanel = battle.handCard;
            var handUi = handPanel?.UIObject;
            bool canMoveNow = handUi?.btn_Move != null && handUi.btn_Move.visible && handUi.btn_Move.touchable && !handUi.btn_Move.grayed;
            bool canUseSkillNow = handUi?.com_Skill?.btn_Skill != null
                && handUi.com_Skill.btn_Skill.visible
                && handUi.com_Skill.btn_Skill.touchable
                && !handUi.com_Skill.btn_Skill.grayed;
            bool isMyTurn = curActorId == selfId || canMoveNow;

            var snap = new BoardTurnSnapshot
            {
                Round = room != null ? room.Round : 1,
                ModeId = room != null ? (int)room.MapType : 0,
                IsMyTurn = isMyTurn,
                CanMoveNow = canMoveNow,
                CanUseSkillNow = canUseSkillNow,
                Self = ReadSelfHero(self),
            };

            var ctx = new BoardTurnScanContext
            {
                Snapshot = snap,
                BattleContainer = battleRoot,
                HandContainer = handUi,
            };

            if (handUi?.btn_Move != null && canMoveNow)
            {
                ctx.NativeTargets["move"] = handUi.btn_Move;
            }
            if (handUi?.com_Skill?.btn_Skill != null && canUseSkillNow)
            {
                ctx.NativeTargets["skill"] = handUi.com_Skill.btn_Skill;
            }

            // Collect live hand cards and match UIHandCard_Button_Card controls
            var handButtonsByCardId = new Dictionary<int, GObject>();
            try
            {
                if (handPanel != null && HandPanelCardListField?.GetValue(handPanel) is IList btnList)
                {
                    for (int i = 0; i < btnList.Count; i++)
                    {
                        var btn = btnList[i] as UIHandCard_Button_Card;
                        if (btn == null || btn.isDisposed || !btn.visible || btn.CardData?.Config == null) continue;
                        int cid = btn.CardData.Config.Id;
                        if (!handButtonsByCardId.ContainsKey(cid)) handButtonsByCardId[cid] = btn;
                    }
                }
            }
            catch { }

            try
            {
                var hand = self.cardContainer?._HandCards;
                if (hand != null)
                {
                    for (int i = 0; i < hand.Count; i++)
                    {
                        var cd = hand[i];
                        if (cd?.Config == null || cd.Config.Id <= 0) continue;
                        int cid = cd.Config.Id;
                        int ctype = (int)cd.Config.CardType;
                        int cost = cd.BattleCost >= 0 ? cd.BattleCost : cd.Config.Cost;
                        int role = ctype == 1 ? 1 : (ctype == 2 ? 2 : 5);
                        float baseVal = 0.55f;
                        string cname = ChipPriorCatalog.GetCardName(cid);
                        if (ChipPriorCatalog.TryGetCard(cid, out var cmeta))
                        {
                            role = cmeta.Role;
                            baseVal = cmeta.BaseValue;
                            if (!string.IsNullOrEmpty(cmeta.Name)) cname = cmeta.Name;
                        }

                        bool playable = isMyTurn && ctype != 1 && ctype != 2 && cd.Config.IsPlayable;
                        snap.HandCards.Add(new BoardHandCardInfo
                        {
                            SlotIndex = i,
                            CardId = cid,
                            Name = cname,
                            CardType = ctype,
                            Cost = cost,
                            Role = role,
                            BaseValue = baseVal,
                            IsPlayableNow = playable,
                        });
                        if (handButtonsByCardId.TryGetValue(cid, out GObject cardObj))
                        {
                            ctx.NativeTargets["card:" + i] = cardObj;
                        }
                    }
                }
            }
            catch { }

            // Build board adjacency & BFS distances from self's standLand
            var landMgr = SimpleSingletonProvider<LandManager>.inst;
            var standLand = self.CharacterInst?.standLand;
            var adj = BuildAdjacency(landMgr);
            var distMap = (standLand != null && adj.Count > 0)
                ? ComputeBfsDistances(adj, standLand.Id, 24)
                : new Dictionary<int, int>();

            // Collect live monsters, teammates, and active actor name (zero PII — hero/monster names only)
            var monsterByLand = new Dictionary<int, (float hp, float atk)>();
            var allyLands = new HashSet<int>();
            var hazardLands = CollectHazardLands(battle);

            if (battle.PlayerDatas != null)
            {
                for (int i = 0; i < battle.PlayerDatas.Count; i++)
                {
                    var p = battle.PlayerDatas[i];
                    if (p?.player == null) continue;
                    int hp = p.Property?.HP != null ? p.Property.HP.Value : 0;
                    int maxHp = p.Property != null && p.Property.maxHP > 0 ? p.Property.maxHP : hp;
                    bool alive = hp > 0;
                    int nid = p.CharacterInst?.standLand != null ? p.CharacterInst.standLand.Id : p.player.NodeId;

                    if (p.player.Id == curActorId && curActorId != selfId)
                    {
                        snap.ActiveActorName = ResolveActorDisplayName(p);
                    }

                    if (p.characterType == CharacterType.Monster && alive)
                    {
                        int atk = p.Property?.ATK != null ? p.Property.ATK.Value : 2;
                        int def = p.Property?.DEF != null ? p.Property.DEF.Value : 0;
                        bool canCounter = p.Property?.Counter == null || p.Property.Counter.Value;
                        int dist = (nid >= 0 && distMap.TryGetValue(nid, out int d)) ? d : 99;
                        if (nid >= 0) monsterByLand[nid] = (hp, atk);

                        snap.Monsters.Add(new BoardMonsterInfo
                        {
                            MonsterConfigId = p.player.characterConfig != null ? p.player.characterConfig.Id : 0,
                            Name = ResolveActorDisplayName(p),
                            Hp = hp,
                            MaxHp = Math.Max(hp, maxHp),
                            Atk = atk,
                            Def = def,
                            CanCounter = canCounter,
                            DistanceSteps = dist,
                            LandId = nid,
                        });
                    }
                    else if (p.characterType == CharacterType.Hero && p.player.Id != selfId)
                    {
                        if (alive && nid >= 0) allyLands.Add(nid);
                        int hid = p.player.Hero != null && p.player.Hero.HeroId > 0
                            ? p.player.Hero.HeroId
                            : (p.player.characterConfig != null ? p.player.characterConfig.Id : 0);
                        snap.Teammates.Add(new BoardTeammateInfo
                        {
                            HeroId = hid,
                            HeroName = ChipPriorCatalog.GetHeroName(hid),
                            Hp = hp,
                            MaxHp = Math.Max(1, maxHp),
                            Gold = p.Property?.gold != null ? p.Property.gold.Value : 0,
                            HandCount = p.cardContainer?._HandCards != null ? p.cardContainer._HandCards.Count : 0,
                            IsAlive = alive,
                        });
                    }
                }
            }

            // Compute 1..6 normal dice landing outlook (with ExtraMovePoint applied!)
            if (standLand != null && adj.Count > 0 && landMgr?.NodeDict != null)
            {
                List<int> firstForward = ResolveFirstForward(self, standLand);
                int extraMove = snap.Self.ExtraMovePoint;
                int maxEff = Math.Max(6, 6 + extraMove);
                var byStep = MoveRouteScorer.EnumerateReachableByStep(adj, standLand.Id, firstForward, Math.Min(16, maxEff));

                for (int face = 1; face <= 6; face++)
                {
                    int eff = Math.Max(1, face + extraMove);
                    string bestLabel = "普通格";
                    int bestLand = -1;
                    int bestFlags = 0;
                    float bestMHp = 0f, bestMAtk = 0f;
                    double bestUtil = double.NegativeInfinity;

                    if (byStep.TryGetValue(eff, out var dests) && dests != null && dests.Count > 0)
                    {
                        bool hasFork = dests.Count > 1;
                        for (int k = 0; k < dests.Count; k++)
                        {
                            int lid = dests[k];
                            landMgr.NodeDict.TryGetValue(lid, out UnitLand land);
                            string rawName = land != null ? land._RunTimeLandType.ToString() : "Tile";
                            int flags = hasFork ? MoveRouteScorer.FlagHasFork : 0;
                            float mHp = 0f, mAtk = 0f;
                            if (monsterByLand.TryGetValue(lid, out var m))
                            {
                                flags |= MoveRouteScorer.FlagHasMonster;
                                mHp = m.hp;
                                mAtk = m.atk;
                            }
                            if (hazardLands.Contains(lid)) flags |= MoveRouteScorer.FlagHasHazard;
                            if (allyLands.Contains(lid)) flags |= MoveRouteScorer.FlagHasAlly;

                            double u = MoveRouteScorer.EvaluateTileUtility(rawName, flags, mHp, mAtk, snap.Self, snap.Round, out _);
                            if (u > bestUtil)
                            {
                                bestUtil = u;
                                bestLand = lid;
                                bestLabel = LocalizeLandType(rawName);
                                bestFlags = flags;
                                bestMHp = mHp;
                                bestMAtk = mAtk;
                            }
                        }
                    }

                    snap.DicePreviews.Add(new BoardDicePreview
                    {
                        DiceFace = face,
                        EffectiveSteps = eff,
                        BestLandId = bestLand,
                        TileLabel = bestLabel,
                        Flags = bestFlags,
                        MonsterHp = bestMHp,
                        MonsterAtk = bestMAtk,
                    });
                }
            }

            var sig = new StringBuilder("BOARD|");
            sig.Append(snap.Round).Append('|').Append(isMyTurn ? 1 : 0).Append('|')
               .Append(canMoveNow ? 1 : 0).Append('|').Append(canUseSkillNow ? 1 : 0).Append('|')
               .Append(snap.Self.Hp).Append('/').Append(snap.Self.MaxHp).Append('|')
               .Append(snap.Self.Gold).Append('|').Append(snap.Self.HandCount).Append('|')
               .Append(standLand != null ? standLand.Id : -1).Append('|')
               .Append(snap.Monsters.Count).Append('|').Append(curActorId);
            snap.Signature = sig.ToString();

            return ctx;
        }

        private static string ResolveActorDisplayName(BattlePlayerData p)
        {
            if (p?.player == null) return "角色";
            if (p.player.characterConfig != null)
            {
                try
                {
                    string name = CharacterHandle.GetCharacterName(p.player.characterConfig.Id, p.player.characterConfig.CharacterType);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
                catch { }
            }
            if (p.characterType == CharacterType.Hero && p.player.Hero != null && p.player.Hero.HeroId > 0)
            {
                return ChipPriorCatalog.GetHeroName(p.player.Hero.HeroId);
            }
            return p.characterType == CharacterType.Monster ? "怪物" : "队友";
        }

        private static Dictionary<int, List<int>> BuildAdjacency(LandManager landMgr)
        {
            var adj = new Dictionary<int, List<int>>(landMgr?.NodeDict != null ? landMgr.NodeDict.Count : 0);
            if (landMgr?.NodeDict == null) return adj;
            foreach (var kv in landMgr.NodeDict)
            {
                UnitLand land = kv.Value;
                if (land == null || land.Disable) continue;
                var list = new List<int>(land.AdjacencyLandIds != null ? land.AdjacencyLandIds.Count : 0);
                if (land.AdjacencyLandIds != null)
                {
                    for (int i = 0; i < land.AdjacencyLandIds.Count; i++) list.Add(land.AdjacencyLandIds[i]);
                }
                adj[kv.Key] = list;
            }
            return adj;
        }

        private static Dictionary<int, int> ComputeBfsDistances(Dictionary<int, List<int>> adj, int startId, int maxDepth)
        {
            var dist = new Dictionary<int, int>(64);
            if (!adj.ContainsKey(startId)) return dist;
            var q = new Queue<int>();
            dist[startId] = 0;
            q.Enqueue(startId);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                int d = dist[cur];
                if (d >= maxDepth) continue;
                if (!adj.TryGetValue(cur, out var nexts) || nexts == null) continue;
                for (int i = 0; i < nexts.Count; i++)
                {
                    int nxt = nexts[i];
                    if (!dist.ContainsKey(nxt) && adj.ContainsKey(nxt))
                    {
                        dist[nxt] = d + 1;
                        q.Enqueue(nxt);
                    }
                }
            }
            return dist;
        }

        private static List<int> ResolveFirstForward(BattlePlayerData self, UnitLand standLand)
        {
            List<int> firstForward = null;
            var character = self?.CharacterInst;
            if (character != null && character.fromLandId >= 0)
            {
                try
                {
                    var cand = standLand.CanSelectedLandId(character.fromLandId);
                    if (cand != null && cand.Count > 0) firstForward = new List<int>(cand);
                }
                catch { }
            }
            if ((firstForward == null || firstForward.Count == 0) && self?.player?.FrontIds != null && self.player.FrontIds.Count > 0)
            {
                firstForward = new List<int>(self.player.FrontIds);
            }
            return firstForward;
        }

        private static HashSet<int> CollectHazardLands(BattleLogic battle)
        {
            var hazardLands = new HashSet<int>();
            try
            {
                var summonDict = battle?.summon?._landSummonDict;
                if (summonDict != null)
                {
                    foreach (var kv in summonDict)
                    {
                        var lbd = kv.Value;
                        if (lbd != null && lbd.LandId >= 0 && (lbd.FinishSummon || (lbd.buffData != null && lbd.buffData.KeepRound != 0)))
                        {
                            hazardLands.Add(lbd.LandId);
                        }
                    }
                }
            }
            catch { }
            return hazardLands;
        }

        private static T FindShownWindow<T>(UIManager manager) where T : BaseWindow
        {
            if (manager == null || PropUpWindowsField == null) return null;
            var enumerable = PropUpWindowsField.GetValue(manager) as IEnumerable;
            if (enumerable == null) return null;
            foreach (object obj in enumerable)
            {
                if (obj is T win && !win.isDisposed && win.isShowing && win.contentPane != null)
                {
                    return win;
                }
            }
            return null;
        }

        private static DecisionFrame CreateBaseFrame(GameLogicManager logic, BattlePlayerData self, DecisionKind kind)
        {
            var room = logic.room?.curRoomInfo;
            return new DecisionFrame
            {
                Kind = kind,
                Round = room != null ? room.Round : 0,
                ModeId = room != null ? (int)room.MapType : 0,
                ArenaId = ReadOptionalInt(room?.info, "ArenaId", "MapId", "Map"),
                Difficulty = ReadOptionalInt(room?.info, "Difficulty"),
                TimestampMs = (long)(DateTime.UtcNow - UnixEpochUtc).TotalMilliseconds,
                Self = ReadSelfHero(self),
            };
        }

        private static int ReadOptionalInt(object obj, params string[] names)
        {
            if (obj == null || names == null) return 0;
            var t = obj.GetType();
            for (int i = 0; i < names.Length; i++)
            {
                var p = t.GetProperty(names[i], BindingFlags.Instance | BindingFlags.Public);
                if (p != null)
                {
                    object v = p.GetValue(obj, null);
                    if (v is int vi) return vi;
                    if (v is Enum ve) return Convert.ToInt32(ve);
                }
                var f = t.GetField(names[i], BindingFlags.Instance | BindingFlags.Public);
                if (f != null)
                {
                    object v = f.GetValue(obj);
                    if (v is int vi) return vi;
                    if (v is Enum ve) return Convert.ToInt32(ve);
                }
            }
            return 0;
        }

        private static HeroSnapshot ReadSelfHero(BattlePlayerData self)
        {
            var snap = new HeroSnapshot();
            if (self?.player == null) return snap;

            int heroId = 0;
            if (self.player.Hero != null && self.player.Hero.HeroId > 0) heroId = self.player.Hero.HeroId;
            else if (self.player.characterConfig != null) heroId = self.player.characterConfig.Id;

            snap.HeroId = heroId;
            snap.HeroName = ChipPriorCatalog.GetHeroName(heroId);

            var prop = self.Property;
            if (prop != null)
            {
                snap.Hp = prop.HP != null ? prop.HP.Value : 0;
                snap.MaxHp = prop.maxHP > 0 ? prop.maxHP : snap.Hp;
                snap.Atk = prop.ATK != null ? prop.ATK.Value : 0;
                snap.Def = prop.DEF != null ? prop.DEF.Value : 0;
                snap.Gold = prop.gold != null ? prop.gold.Value : 0;
                snap.ExtraMovePoint = prop.ExtraMovePoint;
                snap.SkillCd = prop.activeSkillCD != null ? prop.activeSkillCD.Value : self.SkillCD;
                snap.RerollLeft = prop.reRelicCount != null ? prop.reRelicCount.Value : 0;
            }

            var ownedChips = new List<int>(8);
            try
            {
                var rList = self.GetRelicIds();
                if (rList != null)
                {
                    for (int i = 0; i < rList.Count; i++)
                    {
                        if (rList[i] > 0) ownedChips.Add(rList[i]);
                    }
                }
            }
            catch { }
            snap.OwnedChipIds = ownedChips.ToArray();

            var handCards = new List<int>(10);
            try
            {
                var hand = self.cardContainer?._HandCards;
                if (hand != null)
                {
                    for (int i = 0; i < hand.Count; i++)
                    {
                        var cd = hand[i];
                        if (cd?.Config != null && cd.Config.Id > 0)
                        {
                            handCards.Add(cd.Config.Id);
                        }
                    }
                }
            }
            catch { }
            snap.HandCardIds = handCards.ToArray();
            snap.HandCount = handCards.Count;
            snap.HandLimit = 8;
            return snap;
        }

        private static ScanContext TryScanRelicWindow(GameLogicManager logic, BattlePlayerData self, RelicWindow win)
        {
            var ui = win.contentPane as UIRelicWindow;
            if (ui == null || ui.isDisposed || ui.list_Relic == null) return null;
            if (ui.Hide != null && ui.Hide.selectedIndex != 0) return null;

            var rawRelics = RelicVailRelicsField?.GetValue(win) as IEnumerable;
            if (rawRelics == null) return null;

            var relicIds = new List<int>(4);
            foreach (object o in rawRelics)
            {
                if (o is int id && id > 0) relicIds.Add(id);
            }
            if (relicIds.Count == 0) return null;

            var frame = CreateBaseFrame(logic, self, DecisionKind.ChipSelect);
            var ctx = new ScanContext { Frame = frame, HostPane = ui };
            var sig = new StringBuilder("CHIP|");
            sig.Append(frame.Round).Append('|').Append(frame.Self.HeroId).Append('|').Append(frame.Self.RerollLeft).Append('|');

            int childCount = ui.list_Relic.numChildren;
            for (int i = 0; i < relicIds.Count; i++)
            {
                int cid = relicIds[i];
                int quality = 1;
                string name = ChipPriorCatalog.GetChipName(cid);
                try
                {
                    var cfg = UIHelper.GetRelicInfoConfigure(cid);
                    if (cfg != null) quality = (int)cfg.RelicQualityType;
                }
                catch { }

                frame.Actions.Add(new LegalAction
                {
                    Index = i,
                    ActionType = "chip",
                    ItemId = cid,
                    Label = name,
                    Quality = quality,
                    Enabled = true,
                });
                if (i < childCount)
                {
                    ctx.ActionTargets[i] = ui.list_Relic.GetChildAt(i);
                }
                sig.Append(cid).Append(',');
            }

            if (ui.btn_Reset != null && ui.btn_Reset.visible && frame.Self.RerollLeft > 0)
            {
                int rerollIdx = relicIds.Count;
                frame.Actions.Add(new LegalAction
                {
                    Index = rerollIdx,
                    ActionType = "reroll",
                    ItemId = 0,
                    Label = "刷新筹码",
                    Enabled = ui.btn_Reset.enabled,
                });
                ctx.ActionTargets[rerollIdx] = ui.btn_Reset;
            }

            frame.Signature = sig.ToString();
            return ctx;
        }

        private static ScanContext TryScanShopWindow(GameLogicManager logic, BattlePlayerData self, LandShopWindow win)
        {
            var ui = win.contentPane as UILandShopWindow;
            if (ui == null || ui.isDisposed || ui.list_Card == null) return null;
            if (ui.Hide != null && ui.Hide.selectedIndex != 0) return null;

            object goodsObj = ShopCardGoodsProp?.GetValue(win, null) ?? ShopCardGoodsField?.GetValue(win);
            if (!(goodsObj is IList goods) || goods.Count == 0) return null;

            var soldList = new List<bool>(goods.Count);
            if (ShopAlreadyCardsField?.GetValue(win) is IEnumerable soldEnum)
            {
                foreach (object s in soldEnum) soldList.Add(s is bool b && b);
            }

            var itemList = ShopCardItemsField?.GetValue(win) as IList;

            var frame = CreateBaseFrame(logic, self, DecisionKind.ShopBuy);
            var ctx = new ScanContext { Frame = frame, HostPane = ui };
            var sig = new StringBuilder("SHOP|");
            sig.Append(frame.Round).Append('|').Append(frame.Self.Gold).Append('|').Append(frame.Self.HandCount).Append('|');

            for (int i = 0; i < goods.Count; i++)
            {
                object tuple = goods[i];
                if (tuple == null) continue;
                int cardId = ReadTupleInt(tuple, "Item1");
                int price = ReadTupleInt(tuple, "Item2");
                if (cardId <= 0) continue;
                bool isSold = i < soldList.Count && soldList[i];

                int cardType = 0;
                try
                {
                    var cfg = cardId.GetCardConfigure();
                    if (cfg != null) cardType = (int)cfg.CardType;
                }
                catch { }

                frame.Actions.Add(new LegalAction
                {
                    Index = i,
                    ActionType = "buy_card",
                    ItemId = cardId,
                    Label = ChipPriorCatalog.GetCardName(cardId),
                    Cost = price,
                    AuxInt1 = cardType,
                    Enabled = !isSold,
                });

                GObject target = null;
                if (itemList != null && i < itemList.Count) target = itemList[i] as GObject;
                else if (i < ui.list_Card.numChildren) target = ui.list_Card.GetChildAt(i);
                if (target != null) ctx.ActionTargets[i] = target;

                sig.Append(cardId).Append(':').Append(price).Append(':').Append(isSold ? '1' : '0').Append(',');
            }

            if (frame.Actions.Count == 0) return null;

            int skipIdx = goods.Count;
            frame.Actions.Add(new LegalAction
            {
                Index = skipIdx,
                ActionType = "skip_shop",
                ItemId = 0,
                Label = "留钱离开",
                Enabled = true,
            });
            if (ui.btn_Leave != null && ui.btn_Leave.visible)
            {
                ctx.ActionTargets[skipIdx] = ui.btn_Leave;
            }

            frame.Signature = sig.ToString();
            return ctx;
        }

        private static ScanContext TryScanFight(GameLogicManager logic, BattlePlayerData self, FightWindow win)
        {
            var ui = win.contentPane as UIFightWindow;
            if (ui == null || ui.isDisposed || ui.step == null) return null;

            var fight = logic.fight?.battleFightData;
            if (fight == null || fight.isEnd || fight.attackerInfo == null || fight.defenderInfo == null) return null;

            long selfId = self.player.Id;
            bool isAttacker = fight.attackerInfo.PlayerId == selfId;
            bool isDefender = fight.defenderInfo.PlayerId == selfId;
            if (!isAttacker && !isDefender) return null;

            int stepIdx = ui.step.selectedIndex;
            if (stepIdx != 1 && stepIdx != 3 && stepIdx != 5) return null;

            BattlePlayerData opp = null;
            long oppId = isAttacker ? fight.defenderInfo.PlayerId : fight.attackerInfo.PlayerId;
            if (logic.battle.PlayerDatas != null)
            {
                for (int i = 0; i < logic.battle.PlayerDatas.Count; i++)
                {
                    var p = logic.battle.PlayerDatas[i];
                    if (p?.player != null && p.player.Id == oppId) { opp = p; break; }
                }
            }

            var ft = new FightSnapshot
            {
                IsPlayerAttacker = isAttacker,
                IsMonsterOpponent = opp != null && opp.characterType == CharacterType.Monster,
                OpponentCanCounter = opp?.Property?.Counter != null ? opp.Property.Counter.Value : !fight.fightBack,
                OpponentHeroOrMonsterId = opp?.player?.characterConfig != null ? opp.player.characterConfig.Id : 0,
                OpponentName = opp != null ? ResolveActorDisplayName(opp) : "对手",
                OpponentHp = opp?.Property?.HP != null ? opp.Property.HP.Value : 5,
                OpponentMaxHp = opp?.Property != null && opp.Property.maxHP > 0 ? opp.Property.maxHP : 5,
                OpponentAtkMin = isAttacker ? fight.defenderInfo.MinAtk : fight.attackerInfo.MinAtk,
                OpponentAtkMax = isAttacker ? fight.defenderInfo.MaxAtk : fight.attackerInfo.MaxAtk,
                OpponentDefMin = isAttacker ? fight.defenderInfo.MinDef : fight.attackerInfo.MinDef,
                OpponentDefMax = isAttacker ? fight.defenderInfo.MaxDef : fight.attackerInfo.MaxDef,
                SelfAtkMin = isAttacker ? fight.attackerInfo.MinAtk : fight.defenderInfo.MinAtk,
                SelfAtkMax = isAttacker ? fight.attackerInfo.MaxAtk : fight.defenderInfo.MaxAtk,
                SelfDefMin = isAttacker ? fight.attackerInfo.MinDef : fight.defenderInfo.MinDef,
                SelfDefMax = isAttacker ? fight.attackerInfo.MaxDef : fight.defenderInfo.MaxDef,
                RevealedAttackerDie = (fight.attackerInfo.Point >= 1 && fight.attackerInfo.Point <= 6) ? fight.attackerInfo.Point : 0,
            };

            if (stepIdx == 1 && isAttacker && ui.com_LaunchPK != null && ui.com_LaunchPK.visible)
            {
                var frame = CreateBaseFrame(logic, self, DecisionKind.FightChallenge);
                frame.Fight = ft;
                var ctx = new ScanContext { Frame = frame, HostPane = ui };
                frame.Actions.Add(new LegalAction { Index = 0, ActionType = "challenge", Label = "发起挑战", Enabled = true });
                frame.Actions.Add(new LegalAction { Index = 1, ActionType = "skip_challenge", Label = "跳过战斗", Enabled = true });
                if (ui.com_LaunchPK.btn_PK != null) ctx.ActionTargets[0] = ui.com_LaunchPK.btn_PK;
                if (ui.com_LaunchPK.btn_Leave != null) ctx.ActionTargets[1] = ui.com_LaunchPK.btn_Leave;
                frame.Signature = $"CHAL|{frame.Round}|{ft.SelfAtkMin}-{ft.SelfAtkMax}|{ft.OpponentHp}|{ft.OpponentAtkMin}-{ft.OpponentAtkMax}|{(ft.OpponentCanCounter ? 1 : 0)}";
                return ctx;
            }

            if (stepIdx == 5 && isDefender)
            {
                bool defVis = ui.btn_Defend != null && ui.btn_Defend.visible;
                bool ddgVis = ui.btn_Dodge != null && ui.btn_Dodge.visible;
                if (!defVis && !ddgVis) return null;

                bool dodgeBlocked = FightDodgeNoAvailField?.GetValue(win) is bool b && b;
                ft.DodgeAvailable = ddgVis && !dodgeBlocked && ui.btn_Dodge.enabled;

                var frame = CreateBaseFrame(logic, self, DecisionKind.FightDefendDodge);
                frame.Fight = ft;
                var ctx = new ScanContext { Frame = frame, HostPane = ui };
                frame.Actions.Add(new LegalAction { Index = 0, ActionType = "defend", Label = "防御", Enabled = defVis });
                frame.Actions.Add(new LegalAction { Index = 1, ActionType = "dodge", Label = "闪避", Enabled = ft.DodgeAvailable });
                if (defVis) ctx.ActionTargets[0] = ui.btn_Defend;
                if (ddgVis) ctx.ActionTargets[1] = ui.btn_Dodge;
                frame.Signature = $"DEFDDG|{frame.Self.Hp}|{ft.OpponentAtkMin}-{ft.OpponentAtkMax}|{ft.RevealedAttackerDie}|{ft.SelfDefMin}-{ft.SelfDefMax}|{(ft.DodgeAvailable ? 1 : 0)}";
                return ctx;
            }

            if (stepIdx == 3)
            {
                bool cardSelectOpen = ui.com_Card == null || ui.com_Card.btn_FinishPkCard == null || ui.com_Card.btn_FinishPkCard.visible;
                if (!cardSelectOpen) return null;

                object costObj = isAttacker ? FightAttackCostField?.GetValue(win) : FightDefendCostField?.GetValue(win);
                ft.ResidueCost = costObj is int ci ? ci : 3;

                var frame = CreateBaseFrame(logic, self, DecisionKind.FightCard);
                frame.Fight = ft;
                var ctx = new ScanContext { Frame = frame, HostPane = ui };
                var sig = new StringBuilder(isAttacker ? "FCARD_A|" : "FCARD_D|");
                sig.Append(ft.ResidueCost).Append('|').Append(ft.RevealedAttackerDie).Append('|');

                var cardItems = FightCardListField?.GetValue(win) as IList;
                int slot = 0;
                if (cardItems != null)
                {
                    for (int i = 0; i < cardItems.Count; i++)
                    {
                        var item = cardItems[i] as UIHandCard_Button_Card;
                        if (item == null || item.isDisposed || !item.visible || item.CardData?.Config == null) continue;
                        var cfg = item.CardData.Config;
                        int cardId = cfg.Id;
                        int cost = item.CardData.BattleCost >= 0 ? item.CardData.BattleCost : cfg.Cost;
                        int minB = 1, maxB = 3;
                        if (ChipPriorCatalog.TryGetCard(cardId, out var cmeta))
                        {
                            minB = Math.Max(0, cmeta.MinBonus);
                            maxB = Math.Max(minB, cmeta.MaxBonus);
                        }
                        frame.Actions.Add(new LegalAction
                        {
                            Index = slot,
                            ActionType = "play_card",
                            ItemId = cardId,
                            Label = ChipPriorCatalog.GetCardName(cardId),
                            Cost = cost,
                            AuxInt1 = minB,
                            AuxInt2 = maxB,
                            Enabled = item.enabled && cost <= ft.ResidueCost,
                        });
                        ctx.ActionTargets[slot] = item;
                        sig.Append(cardId).Append(':').Append(cost).Append(',');
                        slot++;
                    }
                }

                frame.Actions.Add(new LegalAction
                {
                    Index = slot,
                    ActionType = "finish_cards",
                    ItemId = 0,
                    Label = "省牌完成",
                    Enabled = true,
                });
                if (ui.com_Card?.btn_FinishPkCard != null)
                {
                    ctx.ActionTargets[slot] = ui.com_Card.btn_FinishPkCard;
                }

                frame.Signature = sig.ToString();
                return ctx;
            }

            return null;
        }

        private static ScanContext TryScanMoveDiceWindow(GameLogicManager logic, BattlePlayerData self, CardWindow win)
        {
            var ui = win.contentPane as UICardWindow;
            if (ui == null || ui.isDisposed || ui.showContent == null || ui.showContent.selectedIndex != 1) return null;
            if (ui.com_UseCard == null || ui.com_UseCard.type == null || ui.com_UseCard.type.selectedIndex != 3) return null;
            var listDice = ui.com_UseCard.com_SelectPoint?.list_DiceNum;
            if (listDice == null || listDice.numChildren <= 0) return null;

            var landMgr = SimpleSingletonProvider<LandManager>.inst;
            var standLand = self.CharacterInst?.standLand;
            if (landMgr?.NodeDict == null || standLand == null) return null;

            var adj = BuildAdjacency(landMgr);
            List<int> firstForward = ResolveFirstForward(self, standLand);

            var monsterByLand = new Dictionary<int, (float hp, float atk)>();
            var allyLands = new HashSet<int>();
            var hazardLands = CollectHazardLands(logic.battle);
            long selfId = self.player.Id;

            if (logic.battle.PlayerDatas != null)
            {
                for (int i = 0; i < logic.battle.PlayerDatas.Count; i++)
                {
                    var p = logic.battle.PlayerDatas[i];
                    if (p?.player == null || p.Property?.HP == null || p.Property.HP.Value <= 0) continue;
                    int nid = p.CharacterInst?.standLand != null ? p.CharacterInst.standLand.Id : p.player.NodeId;
                    if (nid < 0) continue;
                    if (p.characterType == CharacterType.Monster)
                    {
                        float mHp = p.Property.HP.Value;
                        float mAtk = p.Property.ATK != null ? p.Property.ATK.Value : 2f;
                        monsterByLand[nid] = (mHp, mAtk);
                    }
                    else if (p.characterType == CharacterType.Hero && p.player.Id != selfId)
                    {
                        allyLands.Add(nid);
                    }
                }
            }

            int maxDice = listDice.numChildren;
            var byStep = MoveRouteScorer.EnumerateReachableByStep(adj, standLand.Id, firstForward, maxDice);

            var frame = CreateBaseFrame(logic, self, DecisionKind.MoveDice);
            var ctx = new ScanContext { Frame = frame, HostPane = ui };
            var sig = new StringBuilder("MOVE|");
            sig.Append(frame.Round).Append('|').Append(standLand.Id).Append('|').Append(maxDice).Append('|').Append(frame.Self.Hp).Append('|').Append(frame.Self.Gold);

            for (int i = 0; i < maxDice; i++)
            {
                int dicePt = i + 1;
                string bestTileLabel = "普通格";
                int bestLandId = -1;
                int bestTileType = 0;
                int bestFlags = 0;
                float bestMHp = 0f, bestMAtk = 0f;
                double bestPreview = double.NegativeInfinity;

                if (byStep.TryGetValue(dicePt, out var dests) && dests != null && dests.Count > 0)
                {
                    bool hasFork = dests.Count > 1;
                    for (int k = 0; k < dests.Count; k++)
                    {
                        int lid = dests[k];
                        landMgr.NodeDict.TryGetValue(lid, out UnitLand land);
                        string tName = land != null ? land._RunTimeLandType.ToString() : "Tile";
                        int flags = hasFork ? MoveRouteScorer.FlagHasFork : 0;
                        float mHp = 0f, mAtk = 0f;
                        if (monsterByLand.TryGetValue(lid, out var m))
                        {
                            flags |= MoveRouteScorer.FlagHasMonster;
                            mHp = m.hp;
                            mAtk = m.atk;
                        }
                        if (hazardLands.Contains(lid)) flags |= MoveRouteScorer.FlagHasHazard;
                        if (allyLands.Contains(lid)) flags |= MoveRouteScorer.FlagHasAlly;

                        double u = MoveRouteScorer.EvaluateTileUtility(tName, flags, mHp, mAtk, frame.Self, frame.Round, out _);
                        if (u > bestPreview)
                        {
                            bestPreview = u;
                            bestLandId = lid;
                            bestTileLabel = LocalizeLandType(tName);
                            bestTileType = land != null ? (int)land._RunTimeLandType : 0;
                            bestFlags = flags;
                            bestMHp = mHp;
                            bestMAtk = mAtk;
                        }
                    }
                }

                frame.Actions.Add(new LegalAction
                {
                    Index = i,
                    ActionType = "dice",
                    ItemId = dicePt,
                    Label = bestTileLabel,
                    AuxInt1 = bestLandId,
                    AuxInt2 = bestTileType,
                    AuxInt3 = bestFlags,
                    AuxFloat1 = bestMHp,
                    AuxFloat2 = bestMAtk,
                    Enabled = true,
                });
                ctx.ActionTargets[i] = listDice.GetChildAt(i);
            }

            frame.Signature = sig.ToString();
            return ctx;
        }

        private static string LocalizeLandType(string enumName)
        {
            if (string.IsNullOrEmpty(enumName)) return "普通格";
            if (enumName.IndexOf("Relic", StringComparison.OrdinalIgnoreCase) >= 0) return "筹码格";
            if (enumName.IndexOf("Shop", StringComparison.OrdinalIgnoreCase) >= 0 || enumName.IndexOf("Vendor", StringComparison.OrdinalIgnoreCase) >= 0) return "商店格";
            if (enumName.IndexOf("Gift", StringComparison.OrdinalIgnoreCase) >= 0) return "礼物格";
            if (enumName.IndexOf("Heal", StringComparison.OrdinalIgnoreCase) >= 0 || enumName.IndexOf("Hospital", StringComparison.OrdinalIgnoreCase) >= 0) return "治疗格";
            if (enumName.IndexOf("Pursuit", StringComparison.OrdinalIgnoreCase) >= 0) return "追击格";
            if (enumName.IndexOf("Gimmick", StringComparison.OrdinalIgnoreCase) >= 0) return "机关格";
            if (enumName.IndexOf("Mind", StringComparison.OrdinalIgnoreCase) >= 0) return "训练格";
            return "普通格";
        }

        private static int ReadTupleInt(object tuple, string fieldName)
        {
            var t = tuple.GetType();
            var f = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public);
            if (f != null && f.GetValue(tuple) is int fi) return fi;
            var p = t.GetProperty(fieldName, BindingFlags.Instance | BindingFlags.Public);
            if (p != null && p.GetValue(tuple, null) is int pi) return pi;
            return 0;
        }
    }
}
