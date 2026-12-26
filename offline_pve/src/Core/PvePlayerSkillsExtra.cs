using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Net;
using Core.Tutorial;
using Core.Tutorial.Tools;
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
    // ------------------------------------------------------------------
    // Second batch of hero active skills (10101 / 10301 / 10501 / 10902 /
    // 11701 / 12002 / 12302 / 30102 / 30201 / 30302 / 30502 / 30702)
    // plus the two local "server" hooks they need:
    //   * PveSkillRpc  : takes over UseEffectCardC2S for skills whose original
    //                    UI asks for extra arguments (selected hand cards /
    //                    dice point / land ids) and resolves them locally.
    //   * PveShopRpc   : local PVEShopBuyC2S so the remote shop (10101) can
    //                    really sell cards without a server.
    // Numbers follow json/STRSkill.json text + json/Skill.json params; every
    // inference is marked with "推断" and repeated in skillwork/技能补全-交接.md.
    // ------------------------------------------------------------------

    // Extra arguments the original skill UI collected before sending C2S.
    public class PveSkillCtx
    {
        public List<int> CardGuids = new List<int>();
        public List<int> LandIds = new List<int>();
        public int DicePoint;
    }

    public static class PveSkillExtra
    {
        // move points added through TutorialBoardGameManager.moveAdditionAttribute,
        // tracked so "this round only" bonuses can be removed again at round start.
        private static readonly Dictionary<long, List<AdditionAttribute>> MoveBonus =
            new Dictionary<long, List<AdditionAttribute>>();

        // 12302 白泽赐福: healing overflow collected per player (this round)
        private static readonly Dictionary<long, int> HealingOverflow = new Dictionary<long, int>();
        // 12302: atk already granted from overflow
        private static readonly Dictionary<long, int> OverflowAtk = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> OverflowRound = new Dictionary<long, int>();

        // 10511 毫无主见: fluctuation currently applied (-2..+2 per attribute)
        internal class Flux
        {
            public int Atk;
            public int Def;
            public int Move;
            public AdditionAttribute MoveAttr;
        }
        private static readonly Dictionary<long, Flux> FluxApplied = new Dictionary<long, Flux>();
        // round in which 10501 forces the passive fluctuation to its maximum
        private static readonly Dictionary<long, int> FluxMaxRound = new Dictionary<long, int>();

        // ---------------- lifecycle ----------------

        public static void Reset()
        {
            MoveBonus.Clear();
            HealingOverflow.Clear();
            OverflowAtk.Clear();
            OverflowRound.Clear();
            FluxApplied.Clear();
            FluxMaxRound.Clear();
            ResetSupport();
        }

        // ---------------- move speed ----------------

        // "移动速度+N" is consumed by the next dice throw
        // (TutorialThrowDiceState sums gameManager.moveAdditionAttribute).
        public static AdditionAttribute AddMovePointThisRound(long pid, int delta, string why)
        {
            if (delta == 0) return null;
            try
            {
                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                AdditionAttribute attr = new AdditionAttribute { MovePoint = delta };
                gm.moveAdditionAttribute.Add(attr);
                List<AdditionAttribute> list;
                if (!MoveBonus.TryGetValue(pid, out list))
                {
                    list = new List<AdditionAttribute>();
                    MoveBonus[pid] = list;
                }
                list.Add(attr);
                PveLog.W("[hero-skill-2] move point " + (delta > 0 ? "+" : "") + delta + " for " + pid + " (" + why + ")");
                return attr;
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] move point EX " + e.Message); }
            return null;
        }

        // Removes one specific entry (used when a passive fluctuation is re-rolled
        // before the dice throw, so it never stacks with the previous roll).
        public static void RemoveMovePoint(long pid, AdditionAttribute attr)
        {
            if (attr == null) return;
            try
            {
                TutorialGame.GetSystem<TutorialBoardManager>().gameManager.moveAdditionAttribute.Remove(attr);
                List<AdditionAttribute> list;
                if (MoveBonus.TryGetValue(pid, out list)) list.Remove(attr);
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] remove move point EX " + e.Message); }
        }

        // "下次移动速度+2" is not the same as this round's movement: it must survive
        // until the next dice throw, even if that is in a later round. PveRelicLedger's
        // NextMoveBonus is the existing one-shot store consumed by OnThrowFinal; 30512
        // (3051203) and 30513 (3051302) reuse it instead of the per-round clearance list.
        public static void GrantNextMoveBonus(long pid, int buffId, int sourceId, string why)
        {
            try
            {
                PveRelicLedger.Seat(pid).NextMoveBonus += 2;
                if (buffId != 0)
                    PveSkillExtra.AddBuffStack(pid, buffId, 1, sourceId, 0).Forget();
                PveLog.W("[passive] " + sourceId + " next move +2 for " + pid
                    + " buff=" + buffId + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[passive] next move EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void ClearMoveBonus(long pid, string why)
        {
            List<AdditionAttribute> list;
            if (!MoveBonus.TryGetValue(pid, out list)) return;
            MoveBonus.Remove(pid);
            try
            {
                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                for (int i = 0; i < list.Count; i++) gm.moveAdditionAttribute.Remove(list[i]);
                PveLog.W("[hero-skill-2] move bonus expired for " + pid + " (" + why + ")");
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] clear move EX " + e.Message); }
        }

        // ---------------- 12302 healing overflow ----------------

        public static void NoteHealingOverflow(long pid, int overflow)
        {
            if (overflow <= 0) return;
            int old;
            HealingOverflow.TryGetValue(pid, out old);
            int now = old + overflow;
            HealingOverflow[pid] = now;
            int round;
            OverflowRound.TryGetValue(pid, out round);
            if (round == 0) OverflowRound[pid] = PvePlayerSkills.RoundNow;
            PveLog.W("[hero-skill-2] 12302 healing overflow " + pid + " +" + overflow + " -> " + now);
            // while the 1230201 buff is up the attack bonus follows the overflow
            BattlePlayerData pd = PveData.PD(pid);
            if (pd != null && pd.buffContainer != null && pd.buffContainer.Contain(1230201))
                ApplyOverflowAtk(pid, "溢出治疗追加");
        }

        public static int OverflowOf(long pid)
        {
            int v;
            return HealingOverflow.TryGetValue(pid, out v) ? v : 0;
        }

        private static void ApplyOverflowAtk(long pid, string why)
        {
            int want = OverflowOf(pid);
            int cur;
            OverflowAtk.TryGetValue(pid, out cur);
            int delta = want - cur;
            if (delta == 0) return;
            OverflowAtk[pid] = want;
            PveData.AddAttr(pid, delta, 0, "12302 白泽赐福 溢出治疗攻击(" + why + ")").Forget();
            PveLog.W("[hero-skill-2] 12302 atk " + (delta > 0 ? "+" : "") + delta + " for " + pid
                + " (overflow=" + want + ")");
        }

        // Called by the skill itself right after the buff is applied.
        public static void ApplyOverflowBonus(long pid, string why)
        {
            ApplyOverflowAtk(pid, why);
            PveLog.W("[hero-skill-2] 12302 overflow bonus " + pid + " = " + OverflowOf(pid) + " (" + why + ")");
        }

        public static bool IronMaidenExpired(long pid)
        {
            int r;
            return IronMaidenRound.TryGetValue(pid, out r) && PvePlayerSkills.RoundNow > r;
        }

        public static bool FloatExpired(long pid)
        {
            int r;
            return FloatRound.TryGetValue(pid, out r) && PvePlayerSkills.RoundNow > r;
        }

        public static void ResetOverflowBonus(long pid, string why)
        {
            int cur;
            if (!OverflowAtk.TryGetValue(pid, out cur)) return;
            OverflowAtk.Remove(pid);
            OverflowRound.Remove(pid);
            if (cur != 0) PveData.AddAttr(pid, -cur, 0, "12302 攻击加成到期(" + why + ")").Forget();
            PveLog.W("[hero-skill-2] 12302 overflow atk reset for " + pid + " (-" + cur + ")");
        }

        public static void EndRoundOverflow()
        {
            List<long> keys = new List<long>(HealingOverflow.Keys);
            for (int i = 0; i < keys.Count; i++) HealingOverflow.Remove(keys[i]);
        }

        // ---------------- 10511 passive fluctuation ----------------

        public static void ApplyFlux(long pid, bool forceMax, string why)
        {
            RemoveFlux(pid, "重新浮动");
            Flux f = new Flux();
            if (forceMax)
            {
                f.Atk = 2; f.Def = 2; f.Move = 2;
            }
            else
            {
                f.Atk = UnityEngine.Random.Range(-2, 3);
                f.Def = UnityEngine.Random.Range(-2, 3);
                f.Move = UnityEngine.Random.Range(-2, 3);
            }
            FluxApplied[pid] = f;
            if (f.Atk != 0 || f.Def != 0)
                PveData.AddAttr(pid, f.Atk, f.Def, "10511 毫无主见浮动(" + why + ")").Forget();
            if (f.Move != 0) f.MoveAttr = AddMovePointThisRound(pid, f.Move, "10511 浮动移动");
            PveLog.W("[passive] 10511 flux atk" + f.Atk + " def" + f.Def + " move" + f.Move
                + (forceMax ? " (10501 取最大值)" : "") + " (" + why + ")");
        }

        public static void RemoveFlux(long pid, string why)
        {
            Flux f;
            if (!FluxApplied.TryGetValue(pid, out f)) return;
            FluxApplied.Remove(pid);
            RemoveMovePoint(pid, f.MoveAttr);
            if (f.Atk != 0 || f.Def != 0)
                PveData.AddAttr(pid, -f.Atk, -f.Def, "10511 浮动还原(" + why + ")").Forget();
            PveLog.W("[passive] 10511 flux removed (" + why + ")");
        }

        public static void ArmFluxMax(long pid) { FluxMaxRound[pid] = PvePlayerSkills.RoundNow; }

        public static bool FluxMaxArmed(long pid)
        {
            int r;
            return FluxMaxRound.TryGetValue(pid, out r) && r == PvePlayerSkills.RoundNow;
        }

        // ---------------- buff helpers ----------------

        // 3021101 / 3071301 style stacking buffs (Progress = layer count).
        public static int BuffProgress(long pid, int buffId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(pid);
                if (pd == null || pd.buffContainer == null) return 0;
                Buff b = pd.buffContainer.GetBuff(buffId);
                return b == null ? 0 : b.Progress;
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] buff read EX " + buffId + " " + e.Message);
                return 0;
            }
        }

        public static async UniTask<bool> AddBuffStack(long pid, int buffId, int delta, int sourceId, int keepRound)
        {
            try
            {
                int cur = BuffProgress(pid, buffId);
                if (cur == 0)
                {
                    await PveBuff.Insert(pid, buffId, Mathf.Max(0, delta), sourceId, keepRound);
                    return true;
                }
                return await PveBuff.UpdateProgress(pid, buffId, cur + delta);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] buff stack EX " + buffId + " " + e.Message);
                return false;
            }
        }

        public static int CountFans()
        {
            int count = 0;
            foreach (BattlePlayerData pd in PveBoard.Monsters())
            {
                if (pd.buffContainer != null && pd.buffContainer.Contain(3010102)) count++;
            }
            return count;
        }

        // ---------------- 10101 network shopping ----------------

        // Vanilla Skill_10101 only does camera + ShowSkillWin: the shop itself is
        // opened by the server's PVEShopBuyC2S. Locally we build the same data
        // TutorialLandPveshop builds for a shop tile and open the same
        // LandShopWindow; PveShopRpc answers the buy request locally.
        public static async UniTask OpenRemoteShop(BattlePlayerData self)
        {
            try
            {
                SkillInfoConfigure cfg = PveData.SkillCfg(10101);
                int price = Mathf.Max(1, PveData.Param(cfg, 0, 2));   // 推断: Params[0]=售价
                int count = Mathf.Max(1, PveData.Param(cfg, 1, 2));   // 推断: Params[1]=张数
                LandLogic land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                List<int> cards = TutorialGame.GetSystem<TutorialBoardManager>()
                    .cardManager.TryGetCards(count).ConvertAll((HandCardData c) => c.CardId);
                // passive 10111 传奇商人: 商店可购买的战斗牌数量+1
                if (PvePlayerPassives.Has(self, 10111) && PvePlayerPassives.IsImplemented(10111))
                {
                    int combat = FindCombatCard();
                    if (combat != 0)
                    {
                        cards.Add(combat);
                        PveLog.W("[passive] 10111 extra combat card in shop: " + combat);
                    }
                }
                if (cards.Count == 0)
                {
                    PvePlayerSkills.Tip("网络购物：卡池为空，无法打开商店");
                    return;
                }
                land.CardShopAction = new party.model.Action
                {
                    PlayerId = self.player.Id,
                    Sn = UIDGenerator.NextUID()
                };
                land.PVEShopData = new PVEShopBuyC2S { Gold = price };
                for (int i = 0; i < cards.Count; i++)
                {
                    land.PVEShopData.Cards.Add(cards[i]);
                    land.PVEShopData.Alreadys.Add(false);
                }
                // 10111: this remote shop does not go through PveNurture.OpenShop, so pay
                // the once-per-visit +1 coin here. Normal Pveshop tiles pay in PveNurture
                // at open; PveShopRpc must not pay again on the first purchase.
                NoteShopVisit(land.CardShopAction.Sn, self.player.Id);
                PveShopRpc.Install();
                await SimpleSingletonProvider<UIManager>.inst.landShop.OpenPVECardShop();
                PvePlayerSkills.Tip("网络购物：远程商店已打开（" + cards.Count + "张，每张" + price + "星币）");
                PveLog.W("[hero-skill-2] 10101 remote shop open cards=[" + string.Join(",", cards)
                    + "] price=" + price + " sn=" + land.CardShopAction.Sn);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] 10101 shop EX " + e.GetType().Name + " " + e.Message);
                PvePlayerSkills.Tip("网络购物：商店打开失败（" + e.Message + "）");
            }
        }

        // Picks a random attack/defend card from the card table for the 10111 extra
        // shop slot. Reads StaticConfigure.Card instead of drawing from the deck so the
        // passive never consumes the run's card pool.
        public static int FindCombatCard()
        {
            try
            {
                List<int> pool = new List<int>();
                foreach (KeyValuePair<int, CardInfoConfigure> kv in StaticConfigure.Card.InfoDict)
                {
                    CardInfoConfigure c = kv.Value;
                    if (c == null) continue;
                    if (c.CardType != CardType.Attack && c.CardType != CardType.Defend) continue;
                    if (c.Cost <= 0) continue;
                    pool.Add(c.Id);
                }
                if (pool.Count == 0) return 0;
                return pool[UnityEngine.Random.Range(0, pool.Count)];
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 10111 combat card EX " + e.Message); }
            return 0;
        }

        // passive 10111: 每次进入商店获得1星币. Normal Pveshop tiles pay in
        // PveNurture.OpenShop; the 10101 remote shop has no such tile hook and calls
        // this at open. PveShopRpc deliberately does not pay again on a purchase.
        private static readonly HashSet<long> ShopVisitPaid = new HashSet<long>();
        public static void NoteShopVisit(long shopSn, long playerId)
        {
            if (shopSn == 0L || ShopVisitPaid.Contains(shopSn)) return;
            ShopVisitPaid.Add(shopSn);
            BattlePlayerData pd = PveData.PD(playerId);
            if (pd == null) return;
            CharacterInfoConfigure cfg = PveData.HeroCfg(pd.player.Hero.HeroId);
            if (cfg == null || !cfg.PvePassiveSkills.Contains(10111)) return;
            PveLog.W("[passive] 10111 shop visit -> +1 gold");
            PveData.AddGold(playerId, 1, "10111 传奇商人 进入商店").Forget();
        }

        public static void ResetShopVisits() { ShopVisitPaid.Clear(); }

        // ---------------- 10301 / 30502 shields ----------------

        // 10301 铁处女: cannot be challenged + immune to traps for 1 round.
        private static readonly Dictionary<long, int> IronMaidenRound = new Dictionary<long, int>();
        // 30502 飘浮魔法: cannot trigger traps/barriers, no battle when passed through
        private static readonly Dictionary<long, int> FloatRound = new Dictionary<long, int>();

        public static bool IsChallengeImmune(long pid)
        {
            int r;
            if (!IronMaidenRound.TryGetValue(pid, out r)) return false;
            return PvePlayerSkills.RoundNow <= r;
        }

        public static bool IsTrapImmune(long pid)
        {
            int r;
            if (IronMaidenRound.TryGetValue(pid, out r) && PvePlayerSkills.RoundNow <= r) return true;
            if (FloatRound.TryGetValue(pid, out r) && PvePlayerSkills.RoundNow <= r) return true;
            return false;
        }

        public static void ArmIronMaiden(long pid)
        {
            IronMaidenRound[pid] = PvePlayerSkills.RoundNow;
            PveLog.W("[hero-skill-2] 10301 iron maiden armed round=" + PvePlayerSkills.RoundNow);
        }

        public static void ArmFloat(long pid)
        {
            FloatRound[pid] = PvePlayerSkills.RoundNow;
            PveLog.W("[hero-skill-2] 30502 float armed round=" + PvePlayerSkills.RoundNow);
        }

        public static void ClearImmunity(long pid)
        {
            IronMaidenRound.Remove(pid);
            FloatRound.Remove(pid);
        }

        // ---------------- 10902 pull ----------------

        // 10902 过来吧你: 拉取7格内的一个怪物到自身所在格，造成5点伤害。
        // Vanilla Skill_10902 moves the target with Character.SendCharacter +
        // BattleLogic.DeployPlayers (inside its dustbin presentation); here the
        // move is done directly so the local room really changes the board.
        public static async UniTask PullMonster(BattlePlayerData self, long monsterId, int dmg)
        {
            BattlePlayerData m = PveData.PD(monsterId);
            if (m == null || m.CharacterInst == null || m.CharacterInst.standLand == null)
            {
                PveLog.W("[hero-skill-2] 10902 no monster " + monsterId);
                return;
            }
            if (self.CharacterInst == null || self.CharacterInst.standLand == null) return;
            int landId = self.CharacterInst.standLand.Id;
            int fromLand = m.CharacterInst.standLand.Id;
            try
            {
                RepeatedField<int> fronts = new RepeatedField<int>();
                UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
                if (land != null)
                {
                    foreach (int id in land.AdjacencyLandIds) fronts.Add(id);
                }
                if (fronts.Count == 0 && fromLand != 0) fronts.Add(fromLand);
                m.CharacterInst.SendCharacter(landId, fronts);
                SimpleSingletonProvider<GameLogicManager>.inst.battle.DeployPlayers(m.CharacterInst, false);
                try { PveSummons.CheckRegionEntry(monsterId, fromLand, landId, "10902 过来吧你"); }
                catch (Exception e2) { PveLog.W("[hero-skill-2] 10902 region EX " + e2.Message); }
                PveLog.W("[hero-skill-2] 10902 pulled monster " + monsterId + " land " + fromLand + " -> " + landId);
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 10902 move EX " + e.GetType().Name + " " + e.Message); }
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(self.player.Id, 10902);
            PvePlayerSkillFx.Hp(msg, monsterId, -dmg, 10902, "过来吧你");
            await PvePlayerSkillFx.Send(msg, 10902, "10902");
            PvePlayerSkills.Tip("过来吧你：拉到身边并造成" + dmg + "点伤害");
        }

        // ---------------- 12002 / 30702 remote challenge ----------------

        public static async UniTask RemoteChallenge(long selfId, long monsterId, string why, bool remote12002 = false)
        {
            bool marked = false;
            try
            {
                BattlePlayerData m = PveData.PD(monsterId);
                if (m == null || m.Property.HP.Value <= 0)
                {
                    PveLog.W("[hero-skill-2] remote challenge skip: target dead " + monsterId);
                    return;
                }
                bool noCounter = false;
                if (remote12002)
                {
                    BattlePlayerData self = PveData.PD(selfId);
                    if (self != null && self.CharacterInst != null && self.CharacterInst.standLand != null
                        && m.CharacterInst != null && m.CharacterInst.standLand != null)
                    {
                        int d = PveBoard.Distance(self.CharacterInst.standLand.Id, m.CharacterInst.standLand.Id);
                        noCounter = d > 2;
                        PveLog.W("[hero-skill-2] 12002 target distance=" + d + " -> noCounter=" + noCounter);
                    }
                    PvePlayerSkills.BeginRemote12002(selfId, monsterId, noCounter);
                    marked = true;
                }
                PveLog.W("[hero-skill-2] remote challenge " + selfId + " -> " + monsterId + " (" + why + ")");
                await TutorialGame.GetSystem<TutorialBoardManager>().gameManager.StartPK(selfId, monsterId);
                PveLog.W("[hero-skill-2] remote challenge finished " + monsterId);
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] remote challenge EX " + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                if (marked) PvePlayerSkills.EndRemote12002(selfId, monsterId);
            }
        }

        // ---------------- 30702 judgement ----------------

        public static async UniTask Do30702(BattlePlayerData self, long monsterId)
        {
            long me = self.player.Id;
            for (int i = 0; i < 3; i++)
            {
                UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30702);
                PvePlayerSkillFx.Hp(msg, monsterId, -1, 30702, "正义审判第" + (i + 1) + "击");
                await PvePlayerSkillFx.Send(msg, 30702, "30702 hit " + (i + 1));
                await UniTask.Delay(120);
                if (PveData.PD(monsterId) == null || PveData.PD(monsterId).Property.HP.Value <= 0) break;
            }
            await AddBuffStack(me, 3071301, 1, 30702, 0);
            PvePlayerSkills.Tip("正义审判：3点伤害，获得1层审判标记");
            BattlePlayerData m = PveData.PD(monsterId);
            if (m != null && m.Property.HP.Value > 0 && m.buffContainer != null && m.buffContainer.Contain(3071402))
            {
                PveLog.W("[hero-skill-2] 30702 target has 3071402 -> remote challenge");
                await RemoteChallenge(me, monsterId, "30702 正义审判追击");
            }
        }

        // ---------------- 12402 降神 ----------------

        // 12402 降神: 指定一个角色施加1240202，本轮自身增加目标50%的攻击力与防御力。
        // STRSkill 124020 has no explicit percentage in Params (Params=[100,2482402,4,2,2]),
        // the text says 50% and is used here. The chase (1241201 layer consumption when
        // the marked target attacks) needs a PK attack hook -> logged, not modelled.
        public static async UniTask Do12402(BattlePlayerData self, long target)
        {
            long me = self.player.Id;
            BattlePlayerData tp = PveData.PD(target);
            if (tp == null) { PveLog.W("[hero-skill-2] 12402 no target " + target); return; }
            int atk = Mathf.Max(1, tp.Property.ATK.Value * 50 / 100);
            int def = Mathf.Max(1, tp.Property.DEF.Value * 50 / 100);
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 12402);
            PvePlayerSkillFx.Atk(msg, me, atk, 12402, "降神目标50%攻击");
            PvePlayerSkillFx.Def(msg, me, def, 12402, "降神目标50%防御");
            await PvePlayerSkillFx.Send(msg, 12402, "12402");
            PvePlayerSkills.ArmTempAttr(me, atk, def);
            await PveBuff.Insert(target, 1240202, 1, 12402, 1);
            PveLog.W("[hero-skill-2] 12402 target=" + target + " atk+" + atk + " def+" + def
                + " (target atk/def=" + tp.Property.ATK.Value + "/" + tp.Property.DEF.Value + ")");
            PvePlayerSkills.Tip("降神：获得目标50%攻防（攻+" + atk + " 防+" + def + "，本回合）");
        }

        // ---------------- 30102 fans ----------------

        public static async UniTask Do30102(BattlePlayerData self)
        {
            long me = self.player.Id;
            int range = Mathf.Max(1, PveData.Param(PveData.SkillCfg(30102), 3, 6)); // 推断: 6格
            List<long> fresh = new List<long>();
            int landId = self.CharacterInst != null && self.CharacterInst.standLand != null
                ? self.CharacterInst.standLand.Id : -1;
            foreach (BattlePlayerData pd in PveBoard.Monsters())
            {
                if (pd.CharacterInst == null || pd.CharacterInst.standLand == null) continue;
                if (pd.Property.HP.Value <= 0 || pd.Property.NotSelect.Value) continue;
                if (landId >= 0 && PveBoard.Distance(landId, pd.CharacterInst.standLand.Id) > range) continue;
                if (pd.buffContainer != null && pd.buffContainer.Contain(3010102)) continue;
                await PveBuff.Insert(pd.player.Id, 3010102, 1, 30112, 0);
                fresh.Add(pd.player.Id);
            }
            int totalFans = CountFans();
            int gold = Mathf.Min(7, 1 + fresh.Count);
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30102);
            PvePlayerSkillFx.Gold(msg, me, gold, 30102, "网络天使粉丝星币");
            if (totalFans >= 3) PvePlayerSkillFx.Hp(msg, me, 3, 30102, "网络天使粉丝>=3回血");
            await PvePlayerSkillFx.Send(msg, 30102, "30102");
            PveLog.W("[hero-skill-2] 30102 fans new=" + fresh.Count + " total=" + totalFans + " gold=" + gold);
            PvePlayerSkills.Tip("网络天使：新粉丝" + fresh.Count + "，星币+" + gold
                + (totalFans >= 3 ? "，回复3生命" : ""));
        }

        // ---------------- 30302 mix drink ----------------

        // 30302 调制饮料: 选择3张手牌，按类型给一个角色效果，然后丢弃并抽等量。
        // The card selection is the original LoseCardWindow (ShowMixCard); the
        // confirmed card guids arrive through PveSkillRpc.
        public static async UniTask Do30302(BattlePlayerData self, long target, List<int> cardGuids)
        {
            long me = self.player.Id;
            int heal = 0, atk = 0, def = 0;
            List<HandCardData> hand = self.cardContainer._HandCards;
            List<HandCardData> picked = new List<HandCardData>();
            for (int i = 0; i < hand.Count; i++)
            {
                HandCardData h = hand[i];
                if (h == null) continue;
                if (cardGuids.Contains(h.Guid)) picked.Add(h);
            }
            HashSet<CardType> kinds = new HashSet<CardType>();
            for (int i = 0; i < picked.Count; i++)
            {
                HandCardData h = picked[i];
                CardType type = h.Config != null ? h.Config.CardType : CardType.None;
                kinds.Add(type);
                if (type == CardType.Attack) atk++;
                else if (type == CardType.Defend) def++;
                else if (type == CardType.Effect || type == CardType.Curse) heal++;
                PveLog.W("[hero-skill-2] 30302 card " + h.CardId + " type=" + type + " guid=" + h.Guid);
            }
            // 30311 改变生活: 3张不同类型 -> +3 星币；3张同类型 -> 目标移动速度+3 (1轮)
            if (picked.Count == 3 && PvePlayerPassives.Has(self, 30311))
            {
                if (kinds.Count == 3)
                {
                    PveLog.W("[hero-skill-2] 30311 3 different card types -> +3 gold");
                    PveData.AddGold(me, 3, "30311 改变生活 三种类型", 30311).Forget();
                }
                else if (kinds.Count == 1)
                {
                    PveLog.W("[hero-skill-2] 30311 3 same card type -> target move +3");
                    PveSkillExtra.AddMovePointThisRound(target, 3, "30311 改变生活 同类型移动+3");
                    PveBuff.Insert(target, 3031102, 1, 30311, 1).Forget();
                }
            }
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30302);
            if (heal > 0) PvePlayerSkillFx.Hp(msg, target, heal, 30302, "调制饮料回血");
            if (atk > 0) { PvePlayerSkillFx.Atk(msg, target, atk, 30302, "调制饮料攻击"); }
            if (def > 0) { PvePlayerSkillFx.Def(msg, target, def, 30302, "调制饮料防御"); }
            for (int i = 0; i < picked.Count; i++) hand.Remove(picked[i]);
            PvePlayerSkillFx.CardFromHand(msg, me, 30302, "调制饮料丢弃");
            await PvePlayerSkillFx.Send(msg, 30302, "30302 apply");
            await PveBuff.Insert(target, 3030101, 1, 30302, 1);
            if (atk > 0 || def > 0)
            {
                PvePlayerSkills.ArmTempAttr(target, atk, def);
            }
            // draw as many cards as discarded (text: 获得等量卡牌)
            int draw = picked.Count;
            if (draw > 0)
            {
                List<HandCardData> drawn = TutorialGame.GetSystem<TutorialBoardManager>().cardManager.TryGetCards(draw);
                List<int> ids = new List<int>();
                for (int i = 0; i < drawn.Count; i++) ids.Add(drawn[i].CardId);
                UpdateHeroAttrS2C msg2 = PvePlayerSkillFx.New(me, 30302);
                PvePlayerSkillFx.Cards(msg2, me, ids, false, 30302, "调制饮料抽牌");
                await PvePlayerSkillFx.Send(msg2, 30302, "30302 draw");
            }
            PvePlayerSkills.Tip("调制饮料：回血" + heal + " 攻+" + atk + " 防+" + def + "，换" + draw + "张牌");
        }

        // ---------------- 11802 强者怜悯 ----------------

        // 11802: 选择1-3张手牌给予一个友方角色，获得给予牌数量的星币。
        public static async UniTask Do11802(BattlePlayerData self, long target, List<int> guids)
        {
            long me = self.player.Id;
            BattlePlayerData tp = PveData.PD(target);
            if (tp == null) { PveLog.W("[hero-skill-2] 11802 no target " + target); return; }
            List<HandCardData> hand = self.cardContainer._HandCards;
            List<HandCardData> picked = new List<HandCardData>();
            for (int i = 0; i < hand.Count; i++)
            {
                HandCardData h = hand[i];
                if (h == null) continue;
                if (guids.Contains(h.Guid)) picked.Add(h);
            }
            if (picked.Count == 0)
            {
                PveLog.W("[hero-skill-2] 11802 no matching hand cards guids=[" + string.Join(",", guids) + "]");
                return;
            }
            if (picked.Count > 3) picked.RemoveRange(3, picked.Count - 3);
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 11802);
            List<int> ids = new List<int>();
            for (int i = 0; i < picked.Count; i++)
            {
                hand.Remove(picked[i]);
                int cid = PvePlayerPassives.TransformCard(target, picked[i].CardId);
                ids.Add(cid);
                tp.cardContainer._HandCards.Add(HandCardData.GetTutorialHandCardData(cid));
            }
            PvePlayerSkillFx.CardFromHand(msg, me, 11802, "强者怜悯交出");
            PvePlayerSkillFx.CardFromHand(msg, target, 11802, "强者怜悯收到");
            PvePlayerSkillFx.Gold(msg, me, picked.Count, 11802, "强者怜悯星币");
            await PvePlayerSkillFx.Send(msg, 11802, "11802");
            PveLog.W("[hero-skill-2] 11802 gave=[" + string.Join(",", ids) + "] target=" + target
                + " gold+" + picked.Count);
            for (int i = 0; i < picked.Count; i++) PvePlayerPassives.OnCardGiven(me, target, ids[i], "11802");
            PvePlayerSkills.Tip("强者怜悯：给出" + picked.Count + "张牌，获得" + picked.Count + "星币");
        }

        // ---------------- 30402 真正的我 ----------------

        // rounds in which 30402's "passing an ally -> both +1 atk" is armed
        private static readonly Dictionary<long, int> SupportRound = new Dictionary<long, int>();
        // (mover, ally, round) already supported this round -> "无法叠加"
        private static readonly HashSet<string> SupportPairs = new HashSet<string>();

        public static void ResetSupport() { SupportRound.Clear(); SupportPairs.Clear(); }

        public static async UniTask Do30402(BattlePlayerData self, long target)
        {
            long me = self.player.Id;
            BattlePlayerData tp = PveData.PD(target);
            if (tp == null || tp.CharacterInst == null || tp.CharacterInst.standLand == null)
            {
                PveLog.W("[hero-skill-2] 30402 no ally land for " + target);
                return;
            }
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30402);
            // 1) teleport to the ally's land (same send used by the vanilla SkillAttrChange)
            try
            {
                if (self.CharacterInst != null && self.CharacterInst.standLand != null)
                {
                    int from = self.CharacterInst.standLand.Id;
                    int landId = tp.CharacterInst.standLand.Id;
                    RepeatedField<int> fronts = new RepeatedField<int>();
                    UnitLand land = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
                    if (land != null)
                        foreach (int id in land.AdjacencyLandIds) fronts.Add(id);
                    if (fronts.Count == 0 && from != 0) fronts.Add(from);
                    self.CharacterInst.SendCharacter(landId, fronts);
                    SimpleSingletonProvider<GameLogicManager>.inst.battle.DeployPlayers(self.CharacterInst, false);
                    PveLog.W("[hero-skill-2] 30402 teleported " + me + " " + from + " -> " + landId
                        + " (ally " + target + ")");
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 30402 teleport EX " + e.GetType().Name + " " + e.Message); }
            // 2) heal both 1
            PvePlayerSkillFx.Hp(msg, me, 1, 30402, "真正的我回血");
            PvePlayerSkillFx.Hp(msg, target, 1, 30402, "真正的我回血");
            // 3) 3041201 >=5 -> consume all, +current DEF atk this round
            int stacks = BuffProgress(me, 3041201);
            int def = self.Property.DEF.Value;
            if (stacks >= 5)
            {
                PveBuff.Remove(me, 3041201, "30402 消耗5层").Forget();
                if (def > 0)
                {
                    PvePlayerSkillFx.Atk(msg, me, def, 30402, "真正的我防御转攻击");
                    PvePlayerSkills.ArmTempAttr(me, def, 0);
                }
                PveLog.W("[hero-skill-2] 30402 consumed 3041201 x" + stacks + " -> atk +" + def);
            }
            await PvePlayerSkillFx.Send(msg, 30402, "30402");
            SupportRound[me] = PvePlayerSkills.RoundNow;
            PveLog.W("[hero-skill-2] 30402 armed pass-ally support for " + me
                + " (3041201=" + stacks + ")");
            PvePlayerSkills.Tip("真正的我：传送到友方身边，双方回复1生命" + (stacks >= 5 ? "，攻击+" + def : ""));
        }

        // Called from PveCoop's MoveS2C wrapper after a hero moved: 30402 "本回合经过
        // 友方角色时，双方攻击力+1（无法叠加）", once per ally pair per round.
        public static void OnHeroMoved(long playerId, RepeatedField<int> nodeIds)
        {
            try
            {
                int r;
                if (!SupportRound.TryGetValue(playerId, out r) || PvePlayerSkills.RoundNow > r) return;
                BattlePlayerData mover = PveData.PD(playerId);
                if (mover == null || mover.CharacterInst == null) return;
                HashSet<long> seen = new HashSet<long>();
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    int landId = nodeIds[i];
                    foreach (BattlePlayerData ally in PveBoard.AllHeroes())
                    {
                        if (ally == null || ally.player.Id == playerId) continue;
                        if (ally.CharacterInst == null || ally.CharacterInst.standLand == null) continue;
                        if (ally.CharacterInst.standLand.Id != landId) continue;
                        if (!seen.Add(ally.player.Id)) continue;
                        string key = playerId + ":" + ally.player.Id + ":" + r;
                        if (!SupportPairs.Add(key)) continue;
                        PveLog.W("[hero-skill-2] 30402 passed ally " + ally.player.Id
                            + " at land " + landId + " -> both atk +1 (this round, once)");
                        UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(playerId, 30402);
                        PvePlayerSkillFx.Atk(msg, playerId, 1, 30402, "真正的我经过友方");
                        PvePlayerSkillFx.Atk(msg, ally.player.Id, 1, 30402, "真正的我被经过友方");
                        PvePlayerSkillFx.Send(msg, 30402, "30402 pass").Forget();
                        PvePlayerSkills.ArmTempAttr(playerId, 1, 0);
                        PvePlayerSkills.ArmTempAttr(ally.player.Id, 1, 0);
                        PveBuff.Insert(playerId, 3040201, 1, 30402, 1).Forget();
                        PveBuff.Insert(ally.player.Id, 3040201, 1, 30402, 1).Forget();
                    }
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 30402 move pass EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- 30602 怪力投掷 ----------------

        // 30602: 将3格内的所有怪物扔向7格内的一个地块，随后对该地块的所有怪物造成2伤。
        public static async UniTask Do30602(BattlePlayerData self, int landId)
        {
            long me = self.player.Id;
            if (self.CharacterInst == null || self.CharacterInst.standLand == null)
            {
                PveLog.W("[hero-skill-2] 30602 no self land");
                return;
            }
            int selfLand = self.CharacterInst.standLand.Id;
            UnitLand targetLand = SimpleSingletonProvider<LandManager>.inst.GetLandById(landId);
            if (targetLand == null)
            {
                PveLog.W("[hero-skill-2] 30602 target land missing " + landId);
                return;
            }
            List<BattlePlayerData> thrown = new List<BattlePlayerData>();
            foreach (BattlePlayerData m in PveBoard.Monsters())
            {
                if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                if (m.Property.HP.Value <= 0) continue;
                if (PveBoard.Distance(selfLand, m.CharacterInst.standLand.Id) > 3) continue;
                thrown.Add(m);
            }
            RepeatedField<int> fronts = new RepeatedField<int>();
            foreach (int id in targetLand.AdjacencyLandIds) fronts.Add(id);
            for (int i = 0; i < thrown.Count; i++)
            {
                BattlePlayerData m = thrown[i];
                int from = m.CharacterInst.standLand.Id;
                try
                {
                    m.CharacterInst.SendCharacter(landId, fronts);
                    SimpleSingletonProvider<GameLogicManager>.inst.battle.DeployPlayers(m.CharacterInst, false);
                }
                catch (Exception e) { PveLog.W("[hero-skill-2] 30602 move EX " + e.Message); }
                try { PveSummons.CheckRegionEntry(m.player.Id, from, landId, "30602 怪力投掷"); }
                catch (Exception e) { PveLog.W("[hero-skill-2] 30602 region EX " + e.Message); }
                PveLog.W("[hero-skill-2] 30602 threw monster " + m.player.Id + " " + from + " -> " + landId);
            }
            // damage every monster now standing on the target land
            List<long> victims = new List<long>();
            foreach (BattlePlayerData m in PveBoard.Monsters())
            {
                if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                if (m.Property.HP.Value <= 0) continue;
                if (m.CharacterInst.standLand.Id != landId) continue;
                victims.Add(m.player.Id);
            }
            if (victims.Count == 0)
            {
                PveLog.W("[hero-skill-2] 30602 land " + landId + " has no monster after throw");
                PvePlayerSkills.Tip("怪力投掷：掷出" + thrown.Count + "只怪物");
                return;
            }
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30602);
            for (int i = 0; i < victims.Count; i++)
                PvePlayerSkillFx.Hp(msg, victims[i], -2, 30602, "怪力投掷落地伤害");
            await PvePlayerSkillFx.Send(msg, 30602, "30602");
            PveLog.W("[hero-skill-2] 30602 land=" + landId + " thrown=" + thrown.Count
                + " victims=[" + string.Join(",", victims) + "]");
            PvePlayerSkills.Tip("怪力投掷：" + thrown.Count + "只怪物落地，" + victims.Count + "只受到2点伤害");
        }

        // ---------------- 30802 可能性 ----------------

        // 30802 可能性: 指定一名角色，发现3张随机卡牌选择1张给予该角色。随后按类型：
        //   战斗牌 -> 攻击力+2、造成伤害+1，持续1回合 (buff 3080101)
        //   效果牌 -> 回复2点生命值，下次移动速度+2 (buff 3080102)
        // The discovery UI is the original LoseCardWindow.ShowSelectCard; PveSelectCardRpc
        // resolves the choice locally.
        public static async UniTask Do30802(BattlePlayerData self, long target, int cardId)
        {
            long me = self.player.Id;
            CardInfoConfigure cfg = PveData.CardCfg(cardId);
            CardType type = cfg != null ? cfg.CardType : CardType.None;
            bool combat = type == CardType.Attack || type == CardType.Defend;
            UpdateHeroAttrS2C msg = PvePlayerSkillFx.New(me, 30802);
            int given = PvePlayerPassives.TransformCard(target, cardId);
            PvePlayerSkillFx.Card(msg, target, given, false, 30802, "可能性发现卡");
            PvePlayerPassives.OnCardGiven(me, target, given, "30802");
            if (combat)
            {
                // 战斗牌 = Attack + Defend (same classification used by 10811/12012).
                PvePlayerSkillFx.Atk(msg, target, 2, 30802, "可能性战斗牌攻击+2");
                PvePlayerSkills.ArmTempAttr(target, 2, 0);
            }
            else if (type == CardType.Effect)
            {
                // 效果牌: 回复2点生命值，下次移动速度+2 (not "this round").
                PvePlayerSkillFx.Hp(msg, target, 2, 30802, "可能性效果牌回血");
                GrantNextMoveBonus(target, 3080102, 30802, "30802 可能性效果牌下次移动+2");
            }
            await PvePlayerSkillFx.Send(msg, 30802, "30802");
            if (combat)
            {
                await PveBuff.Insert(target, 3080101, 1, 30802, 1);
                AttachDamagePlusModule(target, 3080101, 30802);
            }
            PveLog.W("[hero-skill-2] 30802 target=" + target + " card=" + cardId + " type=" + type);
            PvePlayerSkills.Tip("可能性：" + (combat ? "战斗牌，攻击+2/伤害+1"
                : type == CardType.Effect ? "效果牌，回复2生命/下次移动+2"
                : "无对应类型，无额外效果"));
        }

        // "造成伤害+1" for 3080101: runs in the live PK attack path before the damage
        // is computed (same hook the 50100 relic uses).
        public static void AttachDamagePlusModule(long playerId, int buffId, int sourceId)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.player == null || pd.player.serverPlayer == null) return;
                foreach (KeyValuePair<long, party.model.Buff> kv in pd.player.serverPlayer.Hero.Buffs)
                {
                    party.model.Buff b = kv.Value;
                    if (b == null || b.BuffId != buffId) continue;
                    if (b.BuffData == null) continue;
                    b.BuffData.OnPKAttackStart = new SkillDamagePlusModule();
                    PveLog.W("[hero-skill-2] buff " + buffId + " damage+1 module attached to " + playerId);
                    return;
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] attach module EX " + e.GetType().Name + " " + e.Message); }
        }

        // ---------------- 11902 无可阻挡 helpers ----------------

        public static bool IsUnstoppable(long playerId)
        {
            int r;
            return PvePlayerSkills.UnstoppableRound.TryGetValue(playerId, out r)
                && PvePlayerSkills.RoundNow <= r;
        }

        // Called from PveCoop's ThrowDiceS2C wrapper BEFORE the original callback:
        // replace the single d6 with 2d6 (keeping any move bonuses already added).
        public static void AdjustUnstoppableDice(ThrowDiceS2C model)
        {
            try
            {
                if (model == null || !IsUnstoppable(model.PlayerId)) return;
                int oldDice = model.Vals != null && model.Vals.Count > 0 ? model.Vals[0] : model.MovePoint;
                int bonus = model.MovePoint - oldDice;
                int d1 = UnityEngine.Random.Range(1, 7);
                int d2 = UnityEngine.Random.Range(1, 7);
                model.Vals.Clear();
                model.Vals.Add(d1);
                model.Vals.Add(d2);
                model.MovePoint = d1 + d2 + bonus;
                // The tutorial state already pushed (1d6+bonus) into gameManager._movePoint
                // before this RPC; the path generator reads that field, not the message.
                TutorialGame.GetSystem<TutorialBoardManager>().gameManager.UpdateMovePoint(model.MovePoint);
                PveLog.W("[hero-skill-2] 11902 2d6=" + d1 + "+" + d2 + " bonus=" + bonus
                    + " -> MovePoint " + model.MovePoint);
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 11902 dice EX " + e.GetType().Name + " " + e.Message); }
        }

        // Called from PveCoop's MoveS2C wrapper AFTER the original movement executed:
        // suppress encounters and damage every monster whose land is on the path.
        public static void OnUnstoppableMoved(long playerId, RepeatedField<int> nodeIds)
        {
            try
            {
                if (!IsUnstoppable(playerId)) return;
                TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
                if (gm != null) gm.PKTargetIds = new List<long>();
                BattlePlayerData hero = PveData.PD(playerId);
                int atk = hero != null && hero.Property != null ? hero.Property.ATK.Value : 0;
                int dmg = 2 + atk;
                HashSet<long> hit = new HashSet<long>();
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    int landId = nodeIds[i];
                    foreach (BattlePlayerData m in PveBoard.Monsters())
                    {
                        if (m.CharacterInst == null || m.CharacterInst.standLand == null) continue;
                        if (m.Property.HP.Value <= 0) continue;
                        if (m.CharacterInst.standLand.Id != landId) continue;
                        if (!hit.Add(m.player.Id)) continue;
                        int pid = (int)m.player.Id;
                        PveLog.W("[hero-skill-2] 11902 passed monster " + pid + " land=" + landId
                            + " -> " + dmg + " damage (2+" + atk + ")");
                        PveData.Damage(pid, dmg, "11902 无可阻挡经过伤害").Forget();
                    }
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 11902 move EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // "造成伤害+1" (3080101) / PK attack damage plus. Same place 50100 uses: before
    // DealPKPoint reads fight.battleFightData.attackerInfo.Atk.
    public class SkillDamagePlusModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                BattlePlayerData pd = PveData.PD(buff.PlayerId);
                if (pd == null) return UniTask.CompletedTask;
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                if (fight.battleFightData.attackerInfo == null) return UniTask.CompletedTask;
                if (fight.battleFightData.attackerInfo.PlayerId != buff.PlayerId) return UniTask.CompletedTask;
                fight.battleFightData.attackerInfo.Atk += 1;
                PveLog.W("[hero-skill-2] 3080101 damage +1 for attacker " + buff.PlayerId
                    + " -> Atk " + fight.battleFightData.attackerInfo.Atk);
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] 3080101 module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // ------------------------------------------------------------------
    // Passive PK modules (attached to hidden carrier buffs in OnHeroReady).
    // ------------------------------------------------------------------

    // 11611 威压: 攻击时，每比敌方多一张手牌，攻击力+1 (最多+3)
    public class SkillHandDiffAtkModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null || atk.PlayerId != buff.PlayerId) return UniTask.CompletedTask;
                BattlePlayerData a = PveData.PD(atk.PlayerId);
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (a == null) return UniTask.CompletedTask;
                int ah = a.cardContainer != null ? a.cardContainer._HandCards.Count : 0;
                int dh = d != null && d.cardContainer != null ? d.cardContainer._HandCards.Count : 0;
                int bonus = Mathf.Clamp(ah - dh, 0, 3);
                if (bonus > 0)
                {
                    atk.Atk += bonus;
                    PveLog.W("[passive] 11611 hand " + ah + " vs " + dh + " -> Atk +" + bonus
                        + " -> " + atk.Atk);
                }
            }
            catch (Exception e) { PveLog.W("[passive] 11611 module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // 12512 精密技巧: 闪避成功或反击后 +1层1251201 (max 3).
    // Local has no dodge-result signal; "defender HP did not drop during the fight"
    // is used as the approximation (logged).
    public class SkillDodgeStartModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public static readonly Dictionary<long, int> StartHp = new Dictionary<long, int>();
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                BattleRole def = fight != null && fight.battleFightData != null ? fight.battleFightData.defenderInfo : null;
                if (def != null)
                {
                    BattlePlayerData d = PveData.PD(def.PlayerId);
                    if (d != null && d.Property != null) StartHp[def.PlayerId] = d.Property.HP.Value;
                }
            }
            catch (Exception e) { PveLog.W("[passive] 12512 start EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    public class SkillDodgeEndModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                BattleRole def = fight != null && fight.battleFightData != null ? fight.battleFightData.defenderInfo : null;
                if (def == null) return UniTask.CompletedTask;
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (d == null || !PvePlayerPassives.Has(d, 12512)) return UniTask.CompletedTask;
                int before;
                if (!SkillDodgeStartModule.StartHp.TryGetValue(def.PlayerId, out before)) return UniTask.CompletedTask;
                SkillDodgeStartModule.StartHp.Remove(def.PlayerId);
                int after = d.Property != null ? d.Property.HP.Value : before;
                if (after < before) return UniTask.CompletedTask;
                int st = PveSkillExtra.BuffProgress(def.PlayerId, 1251201);
                if (st >= 3) return UniTask.CompletedTask;
                PveLog.W("[passive] 12512 no HP loss in fight (dodge approx) -> 1251201 " + st + " -> " + (st + 1));
                PveBuff.Insert(def.PlayerId, 1251201, st + 1, 12512, 0).Forget();
                PveData.AddAttr(def.PlayerId, 2, 0, "12512 精密技巧").Forget();
            }
            catch (Exception e) { PveLog.W("[passive] 12512 end EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // 30714 正义的执行者: attack a 3071402 monster -> +2 Atk (OnPKAttackStart);
    // a monster damaging 307 -> apply 3071402 to that monster (OnPkDefendEnd).
    public class SkillMarkAtkBonusModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null || atk.PlayerId != buff.PlayerId) return UniTask.CompletedTask;
                BattlePlayerData d = PveData.PD(def.PlayerId);
                if (d == null || d.characterType != CharacterType.Monster) return UniTask.CompletedTask;
                if (d.buffContainer == null || !d.buffContainer.Contain(3071402)) return UniTask.CompletedTask;
                atk.Atk += 2;
                PveLog.W("[passive] 30714 attack marked monster " + def.PlayerId + " -> Atk +2 -> " + atk.Atk);
            }
            catch (Exception e) { PveLog.W("[passive] 30714 atk EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    public class SkillMarkStartModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                BattleRole def = fight != null && fight.battleFightData != null ? fight.battleFightData.defenderInfo : null;
                if (def != null)
                {
                    BattlePlayerData d = PveData.PD(def.PlayerId);
                    if (d != null && d.Property != null) SkillDodgeStartModule.StartHp[def.PlayerId] = d.Property.HP.Value;
                }
            }
            catch (Exception e) { PveLog.W("[passive] 30714 start EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    public class SkillMarkDefenderModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null) return UniTask.CompletedTask;
                BattlePlayerData d = PveData.PD(def.PlayerId);
                BattlePlayerData a = PveData.PD(atk.PlayerId);
                if (d == null || a == null || a.characterType != CharacterType.Monster) return UniTask.CompletedTask;
                if (!PvePlayerPassives.Has(d, 30714)) return UniTask.CompletedTask;
                int before;
                if (!SkillDodgeStartModule.StartHp.TryGetValue(def.PlayerId, out before)) return UniTask.CompletedTask;
                SkillDodgeStartModule.StartHp.Remove(def.PlayerId);
                int after = d.Property != null ? d.Property.HP.Value : before;
                if (after >= before)
                {
                    PveLog.W("[passive] 30714 monster " + atk.PlayerId + " dealt no damage -> no mark");
                    return UniTask.CompletedTask;
                }
                if (a.buffContainer != null && a.buffContainer.Contain(3071402))
                {
                    PveLog.W("[passive] 30714 monster " + atk.PlayerId + " already marked");
                    return UniTask.CompletedTask;
                }
                PveLog.W("[passive] 30714 monster " + atk.PlayerId + " damaged " + def.PlayerId + " -> mark 3071402");
                PveBuff.Insert(atk.PlayerId, 3071402, 1, 30714, 0).Forget();
            }
            catch (Exception e) { PveLog.W("[passive] 30714 end EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // 30112 小天使请安 / 30113+30213 一心同体: a monster that attacks or is attacked
    // by a fan-eligible hero gets the fan buff 3010102; a fanned monster attacking
    // that hero has Atk -1. 302 (糖糖) is fan-eligible only while 301 is alive and
    // both 一心同体 passives are present (the paired rules are PVE-only).
    public class SkillFanModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override async UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null) return;

                long ownerId = buff.PlayerId;
                BattlePlayerData owner = PveData.PD(ownerId);
                if (owner == null || !PvePlayerPassives.IsFanEligibleOwner(owner)) return;

                bool ownerIsAttacker = atk.PlayerId == ownerId;
                if (!ownerIsAttacker && def.PlayerId != ownerId) return;
                BattlePlayerData monster = PveData.PD(ownerIsAttacker ? def.PlayerId : atk.PlayerId);
                if (monster == null || monster.characterType != CharacterType.Monster) return;
                bool monsterIsAttacker = !ownerIsAttacker;

                int heroId = owner.player.Hero.HeroId;
                bool has = monster.buffContainer != null && monster.buffContainer.Contain(PvePlayerPassives.FanBuff);
                if (!has)
                {
                    PveLog.W("[passive] " + (heroId == 302 ? "30213" : "30112") + " monster "
                        + monster.player.Id + " gets fan " + PvePlayerPassives.FanBuff
                        + (monsterIsAttacker ? " (attacked " + heroId + ")" : " (attacked by " + heroId + ")"));
                    await PveBuff.Insert(monster.player.Id, PvePlayerPassives.FanBuff, 1,
                        heroId == 302 ? 30213 : 30112, 0);
                    has = true;
                }
                if (monsterIsAttacker && has)
                {
                    atk.Atk -= 1;
                    PveLog.W("[passive] " + (heroId == 302 ? "30213" : "30112") + " fanned monster "
                        + monster.player.Id + " attacks " + heroId + " -> Atk -1 -> " + atk.Atk);
                }
            }
            catch (Exception e) { PveLog.W("[passive] fan module EX " + e.GetType().Name + " " + e.Message); }
        }
    }

    // 30613 挚友守护: 305 (远野汉娜) takes 1 less damage while within 4 of 306 (橘雪莉)
    // with this passive. Attached to a carrier buff on 305, runs on PK defend start.
    public class SkillBondDefendModule : Core.Tutorial.Buff.BaseBuffModule
    {
        public override UniTask Apply(party.model.Buff buff)
        {
            try
            {
                FightLogic fight = SimpleSingletonProvider<GameLogicManager>.inst.fight;
                if (fight == null || fight.battleFightData == null) return UniTask.CompletedTask;
                BattleRole atk = fight.battleFightData.attackerInfo;
                BattleRole def = fight.battleFightData.defenderInfo;
                if (atk == null || def == null) return UniTask.CompletedTask;
                BattlePlayerData dp = PveData.PD(def.PlayerId);
                BattlePlayerData ap = PveData.PD(atk.PlayerId);
                if (dp == null || ap == null || ap.characterType != CharacterType.Monster) return UniTask.CompletedTask;
                if (dp.player == null || dp.player.Hero.HeroId != 305) return UniTask.CompletedTask;
                if (dp.CharacterInst == null || dp.CharacterInst.standLand == null) return UniTask.CompletedTask;
                foreach (BattlePlayerData h in PveBoard.AllHeroes())
                {
                    if (h == null || h.player == null || h.player.Hero.HeroId != 306) continue;
                    if (!PvePlayerPassives.Has(h, 30613)) continue;
                    if (h.CharacterInst == null || h.CharacterInst.standLand == null) continue;
                    if (PveBoard.Distance(dp.CharacterInst.standLand.Id, h.CharacterInst.standLand.Id) > 4) continue;
                    atk.Atk -= 1;
                    PveLog.W("[passive] 30613 306 present within 4 of 305 -> attacker "
                        + atk.PlayerId + " Atk -1 -> " + atk.Atk);
                    return UniTask.CompletedTask;
                }
            }
            catch (Exception e) { PveLog.W("[passive] 30613 module EX " + e.GetType().Name + " " + e.Message); }
            return UniTask.CompletedTask;
        }
    }

    // Local SelectCardC2S: 30802 discovery (3 cards, pick 1).
    public class PveSelectCardRpc : SelectCardC2SRPC
    {
        private static SelectCardC2SRPC _orig;

        public static void Install()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc == null || rpc.SelectCardC2S is PveSelectCardRpc) return;
                _orig = rpc.SelectCardC2S;
                rpc.SelectCardC2S = new PveSelectCardRpc();
                PveLog.W("[hero-skill-2] local SelectCardC2S handler installed");
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] select-card rpc install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && _orig != null && rpc.SelectCardC2S is PveSelectCardRpc)
                {
                    rpc.SelectCardC2S = _orig;
                    PveLog.W("[hero-skill-2] local SelectCardC2S handler uninstalled");
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] select-card rpc uninstall EX " + e.Message); }
            _orig = null;
        }

        public override RPCAsyncResult SelectCardC2SCall(SelectCardC2S req)
        {
            try
            {
                if (req != null && PvePlayerSkills.PendingDiscoverSkill != null
                    && req.Info != null && req.Info.Sn == PvePlayerSkills.PendingDiscoverSn)
                {
                    int[] ids = new int[req.CardIds.Count];
                    for (int i = 0; i < ids.Length; i++) ids[i] = req.CardIds[i];
                    PveLog.W("[hero-skill-2] local SelectCardC2S resolve 30802 cards=["
                        + string.Join(",", ids) + "] idx=" + req.Idx);
                    PvePlayerSkills.Resolve30802(ids, req.Idx);
                    return null;
                }
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] local SelectCardC2S EX " + e.GetType().Name + " " + e.Message);
            }
            return base.SelectCardC2SCall(req);
        }
    }

    // ------------------------------------------------------------------
    // Local "server" for UseEffectCardC2S.
    // Skills whose original UI collects extra arguments (hand cards / land ids /
    // dice point) end in CardLogic.RequestReleaseSkillC2S. Offline that call
    // would never be answered, so the release would hang the hand panel. This
    // subclass resolves those releases from the same message the server would
    // have read, then replays the original UseEffectCardS2C callback.
    // ------------------------------------------------------------------
    public class PveSkillRpc : UseEffectCardC2SRPC
    {
        private static bool _installed;
        private static UseEffectCardC2SRPC _orig;

        public static void Install()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc == null || rpc.UseEffectCardC2S is PveSkillRpc) return;
                _orig = rpc.UseEffectCardC2S;
                rpc.UseEffectCardC2S = new PveSkillRpc();
                _installed = true;
                PveLog.W("[hero-skill-2] local UseEffectCardC2S handler installed");
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] rpc install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && _orig != null && rpc.UseEffectCardC2S is PveSkillRpc)
                {
                    rpc.UseEffectCardC2S = _orig;
                    PveLog.W("[hero-skill-2] local UseEffectCardC2S handler uninstalled");
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] rpc uninstall EX " + e.Message); }
            _installed = false;
            _orig = null;
        }

        public override RPCAsyncResult UseEffectCardC2SCall(UseEffectCardC2S req)
        {
            try
            {
                if (req != null && req.UseSkill && req.SkillId != 0 && !_installed)
                {
                    // still resolve even if the install flag was lost
                }
                if (req != null && req.UseSkill && req.SkillId != 0)
                {
                    PveSkill skill = null;
                    BattlePlayerData self = PveData.Self();
                    if (self != null && self.CharacterInst != null)
                        skill = self.CharacterInst.skill as PveSkill;
                    if (skill != null && skill.skillId == req.SkillId
                        && PvePlayerSkills.IsBookImplemented(req.SkillId))
                    {
                        PveSkillCtx ctx = new PveSkillCtx();
                        ctx.CardGuids.AddRange(req.CardUniqueIds);
                        ctx.LandIds.AddRange(req.TargetNodeIds);
                        ctx.DicePoint = req.DicePoint;
                        List<long> targets = new List<long>();
                        targets.AddRange(req.TargetIds);
                        PveLog.W("[hero-skill-2] local C2S resolve " + req.SkillId
                            + " targets=[" + string.Join(",", targets) + "]"
                            + " cards=[" + string.Join(",", ctx.CardGuids) + "]"
                            + " lands=[" + string.Join(",", ctx.LandIds) + "] dice=" + ctx.DicePoint);
                        PveSkillLocal.ReleaseFromRpc(skill, req.Info != null ? req.Info.Sn : 0L, targets, ctx);
                        // LoseCardWindow ignores the result, but the land-select UI
                        // (30602 etc.) calls .OnFinishedOnly on it -> must be non-null.
                        return PveHeroSelect.PendingResult();
                    }
                }
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] local C2S EX " + e.GetType().Name + " " + e.Message);
            }
            return base.UseEffectCardC2SCall(req);
        }
    }

    // ------------------------------------------------------------------
    // Local PVEShopBuyC2S (10101 remote shop and any PVE shop window).
    // Mirrors Core.Tutorial/TutorialLandPveshop.RequestPVEShopBuyC2S but uses
    // the price that is currently in land.PVEShopData.Gold.
    // ------------------------------------------------------------------
    public class PveShopRpc : PVEShopBuyC2SRPC
    {
        private static PVEShopBuyC2SRPC _orig;

        public static void Install()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                // PveCoop wraps this handler (PveLocalPveShopBuyRPC) to keep the ATM
                // transfer hook. Re-installing on every skill press would drop that
                // wrapper; keep the chain if our handler is already inside it.
                if (rpc == null || rpc.PVEShopBuyC2S is PveShopRpc || rpc.PVEShopBuyC2S is PveLocalPveShopBuyRPC) return;
                _orig = rpc.PVEShopBuyC2S;
                rpc.PVEShopBuyC2S = new PveShopRpc();
                PveLog.W("[hero-skill-2] local PVEShopBuyC2S handler installed");
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] shop rpc install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                RPCMsgManager rpc = MonoSingletonProvider<NetManager>.inst.RPC;
                if (rpc != null && _orig != null && rpc.PVEShopBuyC2S is PveShopRpc)
                {
                    rpc.PVEShopBuyC2S = _orig;
                    PveLog.W("[hero-skill-2] local PVEShopBuyC2S handler uninstalled");
                }
            }
            catch (Exception e) { PveLog.W("[hero-skill-2] shop rpc uninstall EX " + e.Message); }
            _orig = null;
        }

        public override RPCAsyncResult PVEShopBuyC2SCall(PVEShopBuyC2S req)
        {
            Handle(req).Forget();
            return null; // handled locally; the UI path ignores the result
        }

        // Same flow as TutorialLandPveshop.RequestPVEShopBuyC2S, but the price comes
        // from the shop data that is actually shown (PVEShopData.Gold).
        private static async UniTask Handle(PVEShopBuyC2S req)
        {
            try
            {
                LandLogic land = SimpleSingletonProvider<GameLogicManager>.inst.land;
                party.model.Action action = land == null ? null : land.CardShopAction;
                PVEShopBuyC2S data = land == null ? null : land.PVEShopData;
                if (action == null || data == null)
                {
                    PveLog.W("[hero-skill-2] shop buy ignored: no open shop data");
                    return;
                }
                long playerId = action.PlayerId;
                int price = Mathf.Max(0, data.Gold - data.DisCountGold);
                List<HandCardData> buyCards = new List<HandCardData>();
                List<int> boughtIds = new List<int>();
                int count = 0;
                if (req != null && req.BuyCards != null)
                {
                    for (int i = 0; i < req.BuyCards.Count; i++)
                    {
                        int index = req.BuyCards[i];
                        if (index < 0 || data.Alreadys.Count <= index || data.Alreadys[index]) continue;
                        data.Alreadys[index] = true;
                        int cardId = data.Cards.GetSafeByIndex(index);
                        data.BuyCards.Add(cardId);
                        boughtIds.Add(cardId);
                        buyCards.Add(HandCardData.GetTutorialHandCardData(cardId));
                        count++;
                    }
                }
                bool isClose = req != null && req.IsClose;
                PveLog.W("[hero-skill-2] shop buy player=" + playerId + " cards=[" + string.Join(",", boughtIds)
                    + "] price=" + price + " close=" + isClose);
                await MonoSingletonProvider<NetManager>.inst.RPC.PVEShopBuyS2C
                    .OnPVEShopBuyS2CServerCallBackAsync(new PVEShopBuyS2C
                    {
                        PlayerId = playerId,
                        IsClose = isClose,
                        BuyCards = { (IEnumerable<int>)boughtIds }
                    }, 0, true);
                if (isClose)
                {
                    land.CardShopAction = null;
                    return;
                }
                BattlePlayerData pd = PveData.PD(playerId);
                if (pd == null || pd.CharacterInst == null || pd.CharacterInst.standLand == null) return;
                int landId = pd.CharacterInst.standLand.Id;
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                HeroAttrEffect goldUpdate = cm.GetGoldUpdate(playerId, -count * price);
                if (buyCards.Count > 0) pd.cardContainer._HandCards.AddRange(buyCards);
                HeroAttrEffect cardUpdate = cm.GetCardUpdate(playerId, pd.cardContainer._CardInfos);
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.ShopBuy, Id = landId },
                    PlayerId = playerId,
                    EffectDatas = { goldUpdate, cardUpdate }
                });
                await SimpleSingletonProvider<UIManager>.inst.landShop.OpenPVECardShop();
            }
            catch (Exception e)
            {
                PveLog.W("[hero-skill-2] shop buy EX " + e.GetType().Name + " " + e.Message);
            }
        }
    }

    // ------------------------------------------------------------------
    // Card-use hook for the owned-hero passives that react to cards:
    //   11511 剑气: real battle hit/dodge -> +1层1150101 (handled in PveSummons.OnBattleResolved；
    //         被击倒时清空并回退攻击加成)
    //   12412 苍 (124): 自身或拥有1240202的目标使用费用>=2的攻击牌 -> +1层1241201
    // CardLogic calls the original UseEffectCardS2C delegate for every locally
    // used card (MapType 10 -> Card.TutorialCardEffect), so wrapping that delegate
    // observes card plays without touching any card class.
    // ------------------------------------------------------------------
    public static class PveCardHook
    {
        private static Core.Net.UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate _orig;
        private static Core.Net.UseEffectCardS2CRPC.OnUseEffectCardS2CServerDelegate _wrapper;
        private static bool _installed;
        [ThreadStatic] private static int _reentry;

        // This class is the ONLY writer of UseEffectCardS2C.OnUseEffectCardS2CServerCallBackAsync.
        // Always binds directly to canonical CardLogic.OnUseEffectCardS2CServerCallBack via
        // PveRpcSafeBind so no outer polling hook can ever form a delegate cycle.
        public static void Install()
        {
            try
            {
                Core.Net.UseEffectCardS2CRPC rpc = MonoSingletonProvider<NetManager>.inst.RPC.UseEffectCardS2C;
                if (rpc == null) return;
                if (_installed && !PveRpcSafeBind.IsVanillaGameDelegate(rpc.OnUseEffectCardS2CServerCallBackAsync))
                    return;
                if (_wrapper == null) _wrapper = OnUseEffectCardS2C;
                _orig = PveRpcSafeBind.ResolveVanillaUseEffectCard();
                if (_orig == null)
                {
                    PveLog.W("[hero-hooks] WARN vanilla UseEffectCardS2C handler unavailable");
                    return;
                }
                _installed = true;
                if (!object.ReferenceEquals(rpc.OnUseEffectCardS2CServerCallBackAsync, _wrapper))
                {
                    rpc.OnUseEffectCardS2CServerCallBackAsync = _wrapper;
                }
                PveLog.W("[hero-hooks] card-use hook installed (cycle-proof vanilla bind; 11511 / 12412 / 50035 / 50030 / 50048)");
            }
            catch (Exception e) { PveLog.W("[hero-hooks] card hook install EX " + e.GetType().Name + " " + e.Message); }
        }

        public static void Uninstall()
        {
            try
            {
                if (!_installed) return;
                Core.Net.UseEffectCardS2CRPC rpc = MonoSingletonProvider<NetManager>.inst.RPC.UseEffectCardS2C;
                if (rpc != null && _wrapper != null
                    && object.ReferenceEquals(rpc.OnUseEffectCardS2CServerCallBackAsync, _wrapper))
                    rpc.OnUseEffectCardS2CServerCallBackAsync = PveRpcSafeBind.ResolveVanillaUseEffectCard() ?? _orig;
            }
            catch (Exception e) { PveLog.W("[hero-hooks] card hook uninstall EX " + e.GetType().Name + " " + e.Message); }
            _installed = false;
        }

        private static async UniTask OnUseEffectCardS2C(UseEffectCardS2C model, int errId, bool isDispatch)
        {
            if (!_installed || !PveCoop.Active || _reentry >= 4)
            {
                await PveRpcSafeBind.InvokeVanillaUseEffectCard(model, errId, isDispatch);
                return;
            }
            _reentry++;
            bool pushed = false;
            try
            {
                try
                {
                    if (model != null && !model.UseSkill && model.CardId != 0 && errId == 0)
                    {
                        PvePlayerPassives.OnCardUsed(model.PlayerId, model.CardId, model.TargetIds);
                        // 12912: attribute direct card damage to the hero who played it while
                        // the original card callback resolves. EndCardUse runs in finally.
                        PveSummons.BeginCardUse(model.PlayerId);
                        pushed = true;
                    }
                }
                catch (Exception e) { PveLog.W("[hero-hooks] card hook EX " + e.GetType().Name + " " + e.Message); }
                try { PveChipHooks.BeforeEffectCard(model); }
                catch (Exception e) { PveLog.W("[hero-hooks] chip before EX " + e.GetType().Name + " " + e.Message); }
                try
                {
                    await PveRpcSafeBind.InvokeVanillaUseEffectCard(model, errId, isDispatch);
                }
                finally
                {
                    if (pushed)
                    {
                        PveSummons.EndCardUse();
                        // 12112 uses completed 20031 count; increment only after the card's
                        // own callback (including its damage) has resolved.
                        if (model != null && !model.UseSkill && model.CardId == 20031 && errId == 0)
                            PvePlayerPassives.Note12112Use(model.PlayerId);
                    }
                }
                try { await PveChipHooks.AfterEffectCard(model); }
                catch (Exception e) { PveLog.W("[hero-hooks] chip after EX " + e.GetType().Name + " " + e.Message); }
            }
            finally
            {
                _reentry--;
            }
        }
    }
}