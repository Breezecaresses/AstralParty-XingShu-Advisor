using System;
using System.Collections.Generic;
using Core.Tutorial;
using Core.Unit;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UnityEngine;

namespace JxpdPve
{
    // Local PVE fight settlement.
    //
    // Rule source: the tutorial's own local PK implementation
    //   GameLogic/TutorialLogic.cs  CalFightCardValue / DealPKPoint / RequestBattleChoiceC2S
    //   Core.Unit/MapGimmickManager_Tutorial.cs  GetPKAttackPoint/GetPKDefendPoint (d6)
    // Formula (unchanged): defender takes min(-1, DEF + defDice + defCard - (ATK + atkDice + atkCard)),
    // i.e. at least 1 damage. The old prototype used max(1, ATK-DEF) and ignored dice/cards.
    public static class PveBattle
    {
        private class Side
        {
            public int CardAtk;
            public int CardDef;
            public int CardCost;
            public readonly List<HandCardData> Used = new List<HandCardData>();
        }

        public static async UniTask Resolve(long attackerId, long defenderId, bool allowCounter)
        {
            BattlePlayerData atk = PveData.PD(attackerId);
            BattlePlayerData def = PveData.PD(defenderId);
            if (atk == null || def == null) return;
            if (atk.Property.HP.Value <= 0 || def.Property.HP.Value <= 0) return;
            if (atk.CharacterInst == null || def.CharacterInst == null || atk.CharacterInst.standLand == null)
            {
                PveLog.W("[pk] skip " + attackerId + " -> " + defenderId + " (character/land missing)");
                return;
            }

            int atkValue = atk.Property.ATK.Value;
            int defValue = def.Property.DEF.Value;
            int atkBonus = 0;
            int defBonus = 0;

            // -------- passive attack/defence modifiers --------
            if (atk.characterType == CharacterType.Monster)
            {
                int mid = atk.player.Hero.HeroId;
                // 106911: +1 ATK per own clue stack, and steals one clue from the target on challenge.
                if (mid == 1069)
                {
                    atkBonus += PveData.Clue(attackerId);
                    if (PveData.Clue(defenderId) > 0 && def.characterType == CharacterType.Hero)
                    {
                        await PveData.AddClue(defenderId, -1, "106911 steals 1 clue from target");
                        await PveData.AddClue(attackerId, 1, "106911 gains stolen clue");
                    }
                }
                // 106712 / 106812: +1 ATK per clue stack the target owns.
                if (mid == 1067 || mid == 1068)
                    atkBonus += PveData.Clue(defenderId);
            }
            if (def.characterType == CharacterType.Monster)
            {
                int mid = def.player.Hero.HeroId;
                if (mid == 1069) defBonus += PveData.Clue(defenderId); // 106911: +1 DEF per own clue
            }

            // -------- fight cards (placed in the PK card phase) --------
            Side atkSide = new Side();
            Side defSide = new Side();
            if (atk.characterType == CharacterType.Hero) await PlayFightCards(atk, true, atkSide);
            if (def.characterType == CharacterType.Hero) await PlayFightCards(def, false, defSide);
            atkBonus += atkSide.CardAtk;
            defBonus += defSide.CardDef;

            // -------- dice (same source as tutorial local PK) --------
            TutorialBoardGameManager gm = TutorialGame.GetSystem<TutorialBoardManager>().gameManager;
            int atkDice = gm.GetPKAttackPoint(attackerId, defenderId);
            int defDice = gm.GetPKDefendPoint(attackerId, defenderId);
            int atkTotal = atkValue + atkBonus + atkDice;
            int defTotal = defValue + defBonus + defDice;
            int dmg = Mathf.Min(-1, defTotal - atkTotal);

            // 真凶 buff 10671302: takes 2 extra damage.
            if (PveWorld.TrueCulprit.ContainsKey(defenderId)) dmg -= 2;

            PveLog.W("[pk] " + atk.player.Hero.HeroId + "(" + attackerId + ") ATK" + atkValue
                + " +bonus" + atkBonus + " +dice" + atkDice + " = " + atkTotal
                + "  vs  " + def.player.Hero.HeroId + "(" + defenderId + ") DEF" + defValue
                + " +bonus" + defBonus + " +dice" + defDice + " = " + defTotal
                + "  => dmg " + dmg + " cards[" + atkSide.Used.Count + "/" + defSide.Used.Count + "]");

            bool lethal = def.Property.HP.Value + dmg <= 0;
            bool revived = false;
            if (def.characterType == CharacterType.Monster)
            {
                PveWorld.DamageTaken[defenderId] = GetDamageTaken(defenderId) + (-dmg);
                if (lethal) revived = await PveMonsterAI.PrepareDeath(defenderId, attackerId);
            }

            if (!revived)
            {
                TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
                HeroAttrEffect hp = cm.GetHpUpdate(defenderId, dmg, extraDamage: false);
                await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
                {
                    Cause = new CauseOrigin { S = CauseOrigin.Types.source.Unknown, Id = atk.player.Hero.HeroId },
                    PlayerId = defenderId,
                    EffectDatas = { hp }
                });
                PveLog.W("[pk] " + defenderId + " hp -> " + def.Property.HP.Value + (def.Property.HP.Value <= 0 ? " DEAD" : ""));
                if (def.Property.HP.Value <= 0 && def.characterType == CharacterType.Hero)
                    await PveData.AddClue(defenderId, -1, "hero defeated: lose 1 clue (buff 10013)");
            }
            else
            {
                PveLog.W("[pk] " + defenderId + " lethal hit absorbed by revive passive, hp=" + def.Property.HP.Value);
            }

            // -------- counter attack (tutorial fightBack) --------
            if (allowCounter && !revived && def.Property.HP.Value > 0 && def.Property.Counter.Value)
            {
                PveLog.W("[pk] " + def.player.Hero.HeroId + " counters " + atk.player.Hero.HeroId);
                await Resolve(defenderId, attackerId, false);
            }
        }

        public static int GetDamageTaken(long pid)
        {
            int v;
            return PveWorld.DamageTaken.TryGetValue(pid, out v) ? v : 0;
        }

        private static async UniTask PlayFightCards(BattlePlayerData pd, bool asAttacker, Side side)
        {
            List<HandCardData> hand = pd.cardContainer._HandCards;
            while (true)
            {
                HandCardData best = null;
                int bestAvg = -1;
                foreach (HandCardData card in hand)
                {
                    CardInfoConfigure cfg = PveData.CardCfg(card.CardId);
                    if (cfg == null) continue;
                    bool ok = asAttacker ? cfg.EffectType == EffectType.Attack : cfg.EffectType == EffectType.Defense;
                    if (!ok) continue;
                    if (cfg.Cost > 3 - side.CardCost) continue;
                    int avg = AvgBonus(cfg);
                    if (avg > bestAvg) { bestAvg = avg; best = card; }
                }
                if (best == null) break;
                CardInfoConfigure bestCfg = PveData.CardCfg(best.CardId);
                int lo = bestCfg.Params.Count > 0 ? bestCfg.Params[0] : 0;
                int hi = bestCfg.Params.Count > 1 ? bestCfg.Params[1] : lo;
                if (hi < lo) { int t = lo; lo = hi; hi = t; }
                int bonus = UnityEngine.Random.Range(lo, hi + 1);
                if (asAttacker) side.CardAtk += bonus; else side.CardDef += bonus;
                side.CardCost += bestCfg.Cost;
                side.Used.Add(best);
                hand.Remove(best);
                PveLog.W("[pk-card] " + pd.player.Hero.HeroId + (asAttacker ? " ATK+" : " DEF+") + bonus + " card=" + best.CardId + " cost=" + bestCfg.Cost);
            }
            if (side.Used.Count == 0) return;
            TutorialBoardCharacterManager cm = TutorialGame.GetSystem<TutorialBoardManager>().characterManager;
            await cm.CreateUpdateAttrData(new UpdateHeroAttrS2C
            {
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Card, Id = side.Used[0].CardId },
                PlayerId = pd.player.Id,
                EffectDatas = { cm.GetCardUpdate(pd.player.Id, pd.cardContainer._CardInfos) }
            });
        }

        private static int AvgBonus(CardInfoConfigure cfg)
        {
            if (cfg == null) return -1;
            int lo = cfg.Params.Count > 0 ? cfg.Params[0] : 0;
            int hi = cfg.Params.Count > 1 ? cfg.Params[1] : lo;
            return (lo + hi) / 2;
        }
    }
}