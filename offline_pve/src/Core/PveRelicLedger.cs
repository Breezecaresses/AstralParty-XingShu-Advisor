using System;
using System.Collections.Generic;
using Core.Tutorial;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using UnityEngine;

namespace JxpdPve
{
    // One owned chip of one seat. The ledger is authoritative: the buff created for the
    // chip is only a carrier for the official Core.Tutorial.Buff.BuffData_<buffId> modules
    // (and for the buff icon). Hero death runs TutorialBoardBuffManager.ClearBuff, which
    // drops every buff of that hero and never re-adds them (Grant early-returns on Owns).
    // The ledger lets the chip layer restore the carrier buffs without duplicating the
    // already-applied attributes, and keeps every local effect value alive across death.
    public class PveChipState
    {
        public int RelicId;
        public long BuffUid;

        // 50097 "未解的形态": effect (move +1) is active until the clue-3 transform.
        // The ownership record itself is NEVER deleted (official 82016 D3 f35).
        public bool MoveEffect = true;

        // 50092 "放大镜": attack/defense pair currently applied from crime stacks.
        public int MirrorApplied;

        // 50101 "花型头饰": UseCardMaxNum base value before the chip's +1 and whether the
        // +1 has been applied (so a death restore must not add it a second time).
        public int CardBase;
        public bool CardApplied;

        // 50066 探天卫星: card distance +3 has been applied (persists; never re-applied).
        public bool DistanceApplied;

        public override string ToString()
        {
            return RelicId + (MoveEffect ? "" : "(effect off)");
        }
    }

    // Per-seat chip/effect state. Four seats are fully independent (R6/R7).
    public class PveSeatChips
    {
        public long PlayerId;
        public readonly Dictionary<int, PveChipState> Chips = new Dictionary<int, PveChipState>();

        // 50099 "小白鸟": own challenges ended (including a fatal one, R7 f39).
        public int BirdStacks;
        // 50100 "仪礼剑": times this hero was knocked down (permanent damage +1 each).
        public int SwordDeathStacks;
        // 50098 "魔法扫帚": own transfer count (owner-only, R7).
        public int TransferCount;
        // 50098/50093 informational: own transferred gold.
        public int TransferGold;

        // B3 relic shop: number of completed relic-shop purchases for this seat. Drives the
        // 10/15/20 price ladder. Never reset by death (it is a shop counter, not a buff).
        public int ShopBuyCount;

        // ---- B2a (18 chips) ledger state, all per seat and death-proof ----
        public int EffectCards;      // 50035 小猪存钱罐: effect cards used
        public int DodgeStacks;      // 50065 优雅之羽: dodge successes (max 4)
        public int LowAtk24;         // 50024: attack currently added by the low-HP clause
        public int LowAtk82;         // 50082: attack currently added by the low-HP clause
        public int MaxHpAtk09;       // 50009: attack currently added by extra max HP
        public int CycleDueRound;    // 50083 循环往复: round at which the extra offer is due
        public bool CycleOfferDone;  // 50083: the delayed extra offer was completed

        // ---- B2b (9 chips) ----
        public int LastHandCount = -1;   // 50027: last full-hand count seen (card gain/loss snapshot)
        public int SpellCards;           // 50029: effect cards used
        public int LastSpellCard;        // 50029: last effect card id
        public int TempCardBase;         // 50033: card max before this turn's +1
        public bool TempCardApplied;     // 50033: this turn's +1 is active
        public int TempCardRound;        // 50033: round in which it already triggered
        public int TotalMovePoints;      // 50036: cumulative final move points
        public int MoveStarsPaid;        // 50036: how many 8-point starlight rewards already paid

        // ---- B2c (16 chips: mark 8 / energy 8) ----
        public int EnergyMovePoints;     // 50084: cumulative move points for +2 energy per 5
        public int EnergyMovePaid;       // 50084: how many 5-point energy rewards already paid
        public int EnergyAtk85;          // 50085: attack currently added by energy>7
        public int GloveAtkApplied;      // 50087: temporary attack added by the last skill
        public int GloveExpireRound;     // 50087: round at/after which the temporary attack is removed
        public int BatteryCardBase;      // 50089: card max before this turn's +1
        public bool BatteryCardApplied;  // 50089: this turn's +1 is active
        public int BatteryCardRound;     // 50089: round in which it already triggered
        public int NextMoveBonus;        // 50088: next throw's extra move
        public int MarkArrowRound;       // 50047: round in which the once-per-round copy already triggered
        // ---- B2c mark batch (8 chips) ----
        public int PermCardBase = -1;    // 50045: card max before the permanent +1 (captured once)
        public int PermCardApplied;      // 50045: permanent +1 card-play already applied
        public int MarkApplied30;        // 50030: marks applied by the last active skill (info only)

        public PveChipState Get(int relicId)
        {
            PveChipState s;
            return Chips.TryGetValue(relicId, out s) ? s : null;
        }
    }

    // Independent chip ledger (PveRelics / PveRelicReward / PveRelicContend all use it).
    // In-memory only: the local session never writes an account or a save file. "持久"
    // here means "survives death / ClearBuff / revive inside the same battle".
    public static class PveRelicLedger
    {
        // 15 common chips that DO have an official Core.Tutorial.Buff.BuffData_<buffId>
        // class (R4). Grant calls Buff.InitBuffData(playerId) for these and never injects
        // the plain BuffData / local modules on top.
        public static readonly int[] OfficialClassChips = new int[]
        {
            50002, 50003, 50005, 50006, 50007, 50008, 50010, 50011,
            50018, 50019, 50020, 50022, 50028, 50031, 50040
        };

        // 7 map-exclusive chips: no official client class (server-side in the official
        // game). Implemented locally in PveRelics (each line is logged as a local
        // equivalent, never as an official restore).
        public static readonly int[] MapExclusiveChips = new int[]
        {
            50092, 50093, 50097, 50098, 50099, 50100, 50101
        };

        // Clue-only chips: 50097 from clue 1, 50098-50101 from the clue-3 draft. They are
        // NEVER part of the random 3-choice pool (official 82016 D3: 0/108 candidates).
        public static readonly int[] ClueOnlyChips = new int[]
        {
            50097, 50098, 50099, 50100, 50101
        };

        // 18 classless common chips implemented in B2a (direct attributes / economy /
        // simple triggers). All effects are local equivalents, logged as such.
        public static readonly int[] B2aImplemented = new int[]
        {
            50001, 50004, 50009, 50015, 50016, 50017, 50024, 50025, 50026,
            50035, 50042, 50043, 50065, 50078, 50079, 50081, 50082, 50083
        };

        // 9 B2b classless common chips implemented in this round (治愈/星光/卡牌/射程).
        public static readonly int[] B2bImplemented = new int[]
        {
            50013, 50021, 50027, 50029, 50033, 50034, 50036, 50041, 50066
        };

        // 8 B2c classless common chips implemented in this round (mark batch only).
        // Mark layers use the official 10006 / Hero.MarkNum data (PveData.AddMark).
        public static readonly int[] B2cMarkImplemented = new int[]
        {
            50030, 50032, 50044, 50045, 50046, 50047, 50048, 50052
        };

        // 8 B2c classless common chips implemented in this round (energy batch).
        // 充能 layers use the official 10014 / Hero.EnergyNum data (PveData.AddEnergy).
        public static readonly int[] B2cEnergyImplemented = new int[]
        {
            50084, 50085, 50086, 50087, 50088, 50089, 50090, 50091
        };

        // No classless common chip is left pending after B2c (58 = 15 + 18 + 9 + 8 + 8).
        public static readonly int[] NoClientClassCommon = new int[0];

        private static readonly Dictionary<long, PveSeatChips> _seats = new Dictionary<long, PveSeatChips>();

        public static PveSeatChips Seat(long pid)
        {
            PveSeatChips s;
            if (!_seats.TryGetValue(pid, out s))
            {
                s = new PveSeatChips { PlayerId = pid };
                _seats[pid] = s;
            }
            return s;
        }

        public static bool Has(long pid, int relicId)
        {
            PveSeatChips s;
            return _seats.TryGetValue(pid, out s) && s.Chips.ContainsKey(relicId);
        }

        public static PveChipState Get(long pid, int relicId)
        {
            PveSeatChips s;
            if (!_seats.TryGetValue(pid, out s)) return null;
            return s.Get(relicId);
        }

        public static void Record(long pid, int relicId, long buffUid)
        {
            PveSeatChips s = Seat(pid);
            PveChipState st;
            if (!s.Chips.TryGetValue(relicId, out st))
            {
                st = new PveChipState { RelicId = relicId };
                s.Chips[relicId] = st;
            }
            st.BuffUid = buffUid;
        }

        public static void Unrecord(long pid, int relicId)
        {
            PveSeatChips s;
            if (_seats.TryGetValue(pid, out s)) s.Chips.Remove(relicId);
        }

        public static List<int> Ids(long pid)
        {
            PveSeatChips s;
            if (!_seats.TryGetValue(pid, out s)) return new List<int>();
            return new List<int>(s.Chips.Keys);
        }

        public static int Count
        {
            get
            {
                int n = 0;
                foreach (PveSeatChips s in _seats.Values) n += s.Chips.Count;
                return n;
            }
        }

        // Distinct non-zero KeyWordType systems owned by this seat (double-system lock).
        public static HashSet<int> KeywordTypes(long pid)
        {
            HashSet<int> set = new HashSet<int>();
            PveSeatChips s;
            if (!_seats.TryGetValue(pid, out s)) return set;
            foreach (int id in s.Chips.Keys)
            {
                RelicInfoConfigure cfg;
                if (!StaticConfigure.Relic.InfoDict.TryGetValue(id, out cfg) || cfg == null) continue;
                int kw = (int)cfg.KeyWordType;
                if (kw != 0) set.Add(kw);
            }
            return set;
        }

        public static void Reset()
        {
            _seats.Clear();
        }

        public static void Dump(string why)
        {
            try
            {
                PveLog.W("[chip-ledger] dump (" + why + "): seats=" + _seats.Count + " chips=" + Count);
                foreach (KeyValuePair<long, PveSeatChips> kv in _seats)
                {
                    PveSeatChips s = kv.Value;
                    List<string> owned = new List<string>();
                    foreach (KeyValuePair<int, PveChipState> c in s.Chips)
                        owned.Add(c.Key + (c.Value.MoveEffect ? "" : "!off"));
                    PveLog.W("[chip-ledger] pid=" + kv.Key + " chips=[" + string.Join(",", owned) + "]"
                        + " bird=" + s.BirdStacks + " swordDeaths=" + s.SwordDeathStacks
                        + " transfers=" + s.TransferCount + "/" + s.TransferGold + "g");
                }
            }
            catch (Exception e) { PveLog.W("[chip-ledger] dump EX " + e.GetType().Name + " " + e.Message); }
        }

        public static bool IsOfficialClass(int relicId)
        {
            for (int i = 0; i < OfficialClassChips.Length; i++)
                if (OfficialClassChips[i] == relicId) return true;
            return false;
        }

        public static bool IsMapExclusive(int relicId)
        {
            for (int i = 0; i < MapExclusiveChips.Length; i++)
                if (MapExclusiveChips[i] == relicId) return true;
            return false;
        }

        public static bool IsClueOnly(int relicId)
        {
            for (int i = 0; i < ClueOnlyChips.Length; i++)
                if (ClueOnlyChips[i] == relicId) return true;
            return false;
        }

        public static bool IsB2a(int relicId)
        {
            for (int i = 0; i < B2aImplemented.Length; i++)
                if (B2aImplemented[i] == relicId) return true;
            return false;
        }

        public static bool IsB2b(int relicId)
        {
            for (int i = 0; i < B2bImplemented.Length; i++)
                if (B2bImplemented[i] == relicId) return true;
            return false;
        }

        public static bool IsB2cMark(int relicId)
        {
            for (int i = 0; i < B2cMarkImplemented.Length; i++)
                if (B2cMarkImplemented[i] == relicId) return true;
            return false;
        }

        public static bool IsB2cEnergy(int relicId)
        {
            for (int i = 0; i < B2cEnergyImplemented.Length; i++)
                if (B2cEnergyImplemented[i] == relicId) return true;
            return false;
        }

        public static bool IsB2Pending(int relicId)
        {
            for (int i = 0; i < NoClientClassCommon.Length; i++)
                if (NoClientClassCommon[i] == relicId) return true;
            return false;
        }

        // Sanity check, called once at session start: 15 + 43 = 58 common chips, and the
        // official-class list must not overlap the B2 list. Logged, never throws.
        public static void ValidateRegistry()
        {
            try
            {
                List<int> common = new List<int>();
                foreach (RelicInfoConfigure cfg in StaticConfigure.Relic.Infos)
                {
                    if (cfg == null || cfg.MapLimit.Count != 0) continue;
                    common.Add(cfg.Id);
                }
                int official = 0, b2a = 0, b2b = 0, b2cMark = 0, b2cEnergy = 0, pending = 0, other = 0;
                for (int i = 0; i < common.Count; i++)
                {
                    if (IsOfficialClass(common[i])) official++;
                    else if (IsB2a(common[i])) b2a++;
                    else if (IsB2b(common[i])) b2b++;
                    else if (IsB2cMark(common[i])) b2cMark++;
                    else if (IsB2cEnergy(common[i])) b2cEnergy++;
                    else if (IsB2Pending(common[i])) pending++;
                    else { other++; PveLog.W("[chip-ledger] WARN common chip " + common[i] + " is neither official-class nor B2-listed"); }
                }
                for (int i = 0; i < NoClientClassCommon.Length; i++)
                {
                    if (IsOfficialClass(NoClientClassCommon[i]) || IsB2a(NoClientClassCommon[i])
                        || IsB2b(NoClientClassCommon[i]) || IsB2cMark(NoClientClassCommon[i])
                        || IsB2cEnergy(NoClientClassCommon[i]))
                        PveLog.W("[chip-ledger] WARN chip " + NoClientClassCommon[i] + " listed in more than one registry");
                }
                for (int i = 0; i < B2cMarkImplemented.Length; i++)
                {
                    if (IsOfficialClass(B2cMarkImplemented[i]) || IsB2a(B2cMarkImplemented[i])
                        || IsB2b(B2cMarkImplemented[i]) || IsB2Pending(B2cMarkImplemented[i])
                        || IsB2cEnergy(B2cMarkImplemented[i]))
                        PveLog.W("[chip-ledger] WARN chip " + B2cMarkImplemented[i] + " listed in more than one registry");
                }
                for (int i = 0; i < B2cEnergyImplemented.Length; i++)
                {
                    if (IsOfficialClass(B2cEnergyImplemented[i]) || IsB2a(B2cEnergyImplemented[i])
                        || IsB2b(B2cEnergyImplemented[i]) || IsB2cMark(B2cEnergyImplemented[i])
                        || IsB2Pending(B2cEnergyImplemented[i]))
                        PveLog.W("[chip-ledger] WARN chip " + B2cEnergyImplemented[i] + " listed in more than one registry");
                }
                PveLog.W("[chip-ledger] registry: common=" + common.Count + " officialClass=" + official
                    + " B2aImplemented=" + b2a + " B2bImplemented=" + b2b + " B2cMarkImplemented=" + b2cMark
                    + " B2cEnergyImplemented=" + b2cEnergy
                    + " B2Pending=" + pending + " other=" + other
                    + " mapExclusive=" + MapExclusiveChips.Length + " clueOnly=" + ClueOnlyChips.Length);
            }
            catch (Exception e) { PveLog.W("[chip-ledger] registry EX " + e.GetType().Name + " " + e.Message); }
        }
    }
}