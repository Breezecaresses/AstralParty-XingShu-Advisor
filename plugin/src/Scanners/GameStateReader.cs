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

    /// <summary>
    /// Strictly read-only public-state scanner for Astral Party decision windows.
    /// Enumerates UIManager.propUpWindows safely without ever calling lazy window getters.
    /// </summary>
    public static class GameStateReader
    {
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

        public static ScanContext ScanActiveDecision(AdvisorConfig cfg)
        {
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

        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static DecisionFrame CreateBaseFrame(GameLogicManager logic, BattlePlayerData self, DecisionKind kind)
        {
            var room = logic.room?.curRoomInfo;
            var frame = new DecisionFrame
            {
                Kind = kind,
                Round = room != null ? room.Round : 0,
                ModeId = room != null ? (int)room.MapType : 0,
                ArenaId = ReadOptionalInt(room?.info, "ArenaId", "MapId", "Map"),
                Difficulty = ReadOptionalInt(room?.info, "Difficulty"),
                TimestampMs = (long)(DateTime.UtcNow - UnixEpochUtc).TotalMilliseconds,
                Self = ReadSelfHero(self),
            };
            return frame;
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
            var character = self.CharacterInst;
            var standLand = character?.standLand;
            if (landMgr?.NodeDict == null || standLand == null) return null;

            // Build adjacency graph & live board entities
            var adj = new Dictionary<int, List<int>>(landMgr.NodeDict.Count);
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

            List<int> firstForward = null;
            if (character.fromLandId >= 0)
            {
                try
                {
                    var cand = standLand.CanSelectedLandId(character.fromLandId);
                    if (cand != null && cand.Count > 0) firstForward = new List<int>(cand);
                }
                catch { }
            }
            if ((firstForward == null || firstForward.Count == 0) && self.player.FrontIds != null && self.player.FrontIds.Count > 0)
            {
                firstForward = new List<int>(self.player.FrontIds);
            }

            var monsterByLand = new Dictionary<int, (float hp, float atk)>();
            var allyLands = new HashSet<int>();
            var hazardLands = new HashSet<int>();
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
            try
            {
                var summonDict = logic.battle.summon?._landSummonDict;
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

            int maxDice = listDice.numChildren;
            var byStep = MoveRouteScorer.EnumerateReachableByStep(adj, standLand.Id, firstForward, maxDice);

            var frame = CreateBaseFrame(logic, self, DecisionKind.MoveDice);
            var ctx = new ScanContext { Frame = frame, HostPane = ui };
            var sig = new StringBuilder("MOVE|");
            sig.Append(frame.Round).Append('|').Append(standLand.Id).Append('|').Append(maxDice).Append('|').Append(frame.Self.Hp).Append('|').Append(frame.Self.Gold);

            for (int i = 0; i < maxDice; i++)
            {
                int dicePt = i + 1;
                string bestTileLabel = "格子";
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
            return enumName;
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
