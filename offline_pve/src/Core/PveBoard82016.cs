using System;
using System.Collections.Generic;
using System.Text;
using Core;
using Core.Unit;
using Tools;

namespace JxpdPve
{
    // Authoritative board for map 82016 "异变图书馆", extracted from the SceneInstance
    // of Addressables key Map_023 (bundle bc896705…, sha256 b8076c96…, 42 UnitLand).
    // Source: work-map/board82016.json (id/type/neighbors/born_serial/init_dir).
    // This is a verification table only: the scene is never rebuilt from it. If the
    // loaded Map_023 disagrees we log the diff and keep the scene untouched.
    public static class PveBoard82016
    {
        public const string SceneKey = "Map_023";
        public const int MapId = 82016;
        public const int LandCount = 42;

        // 4 x 9 + 2 x 3: the only four LandType.Monster tiles of Map_023.
        public static readonly int[] MonsterLandIds = new int[] { 1, 17, 37, 40 };
        // Born land per player slot (nodeInfo.playerSerialNumber -> land id).
        public static readonly int[] BornLandBySlot = new int[] { 0, 23, 18, 5 };
        // FrontNodeIds = the node the unit faces / walks toward. 12/12 official spawn
        // points have FrontNodeIds == [initDirLandId] (reverse-spawn handoff §2.3):
        // land0->34, land23->24, land18->17, land5->6.
        public static readonly int[] FrontBySlot = new int[] { 34, 24, 17, 6 };
        public static readonly int[] InitDirBySlot = new int[] { 34, 24, 17, 6 };

        // Official fixed event spawn coordinates (work-gap/reverse-spawn/coordinates.json,
        // from official replay 1797253652230683, 82016 difficulty index 3). Land ids are
        // authoritative; front ids are the server-sent facing. Fixed spawns never check
        // occupancy and never relocate.
        public struct EventSpawn
        {
            public int EventId;
            public int MonsterId;
            public int LandId;
            public int FrontId;
            public EventSpawn(int eventId, int monsterId, int landId, int frontId)
            {
                EventId = eventId; MonsterId = monsterId; LandId = landId; FrontId = frontId;
            }
        }

        public static readonly EventSpawn[] EventSpawns = new EventSpawn[]
        {
            // 32121 狱长降临 (progress 1): 1067 x1 + 1068 x1 + 1023 x3
            new EventSpawn(32121, 1067, 29, 30),
            new EventSpawn(32121, 1068, 26, 25),
            new EventSpawn(32121, 1023, 32, 33),
            new EventSpawn(32121, 1023, 8,  38),
            new EventSpawn(32121, 1023, 15, 16),
            // 32122 异变茶壶 (progress 4): 1070 x1 + 1069 x3, then all monsters +1/+1
            new EventSpawn(32122, 1070, 17, 18),
            new EventSpawn(32122, 1069, 39, 27),
            new EventSpawn(32122, 1069, 37, 36),
            new EventSpawn(32122, 1069, 1,  2),
            // 32123 恐怖监视 (progress 7): 1068 + 1022 + 1076 + 1070
            new EventSpawn(32123, 1068, 9,  10),
            new EventSpawn(32123, 1076, 14, 13),
            new EventSpawn(32123, 1070, 25, 26),
            new EventSpawn(32123, 1022, 33, 32),
            // 32124 异变巫师 (progress 10): 1068 + 1076 x2, then all monsters +1/+1
            new EventSpawn(32124, 1068, 29, 28),
            new EventSpawn(32124, 1076, 7,  8),
            new EventSpawn(32124, 1076, 16, 17),
        };

        public class LandDef
        {
            public int Id;
            public int Type;
            public int BornSerial;
            public int InitDir;
            public int[] Neighbors;
        }

        // id, type, born_serial, init_dir, neighbors
        private static readonly LandDef[] Rows = new LandDef[]
        {
            new LandDef { Id = 0, Type = 1, BornSerial = 0, InitDir = 34, Neighbors = new[] { 1, 34 } },
            new LandDef { Id = 1, Type = 19, BornSerial = 0, InitDir = 0, Neighbors = new[] { 0, 2 } },
            new LandDef { Id = 2, Type = 20, BornSerial = 0, InitDir = 0, Neighbors = new[] { 1, 3 } },
            new LandDef { Id = 3, Type = 21, BornSerial = 0, InitDir = 0, Neighbors = new[] { 2, 4 } },
            new LandDef { Id = 4, Type = 14, BornSerial = 0, InitDir = 0, Neighbors = new[] { 3, 5 } },
            new LandDef { Id = 5, Type = 1, BornSerial = 3, InitDir = 6, Neighbors = new[] { 4, 6 } },
            new LandDef { Id = 6, Type = 8, BornSerial = 0, InitDir = 0, Neighbors = new[] { 5, 7 } },
            new LandDef { Id = 7, Type = 15, BornSerial = 0, InitDir = 0, Neighbors = new[] { 6, 8 } },
            new LandDef { Id = 8, Type = 22, BornSerial = 0, InitDir = 0, Neighbors = new[] { 7, 9, 38 } },
            new LandDef { Id = 9, Type = 17, BornSerial = 0, InitDir = 0, Neighbors = new[] { 8, 10 } },
            new LandDef { Id = 10, Type = 20, BornSerial = 0, InitDir = 0, Neighbors = new[] { 9, 11 } },
            new LandDef { Id = 11, Type = 2, BornSerial = 0, InitDir = 0, Neighbors = new[] { 10, 13 } },
            new LandDef { Id = 13, Type = 21, BornSerial = 0, InitDir = 0, Neighbors = new[] { 11, 14 } },
            new LandDef { Id = 14, Type = 8, BornSerial = 0, InitDir = 0, Neighbors = new[] { 13, 15 } },
            new LandDef { Id = 15, Type = 15, BornSerial = 0, InitDir = 0, Neighbors = new[] { 14, 16, 42 } },
            new LandDef { Id = 16, Type = 12, BornSerial = 0, InitDir = 0, Neighbors = new[] { 15, 17 } },
            new LandDef { Id = 17, Type = 19, BornSerial = 0, InitDir = 0, Neighbors = new[] { 16, 18 } },
            new LandDef { Id = 18, Type = 1, BornSerial = 2, InitDir = 17, Neighbors = new[] { 17, 19 } },
            new LandDef { Id = 19, Type = 14, BornSerial = 0, InitDir = 0, Neighbors = new[] { 18, 20 } },
            new LandDef { Id = 20, Type = 21, BornSerial = 0, InitDir = 0, Neighbors = new[] { 19, 21 } },
            new LandDef { Id = 21, Type = 15, BornSerial = 0, InitDir = 0, Neighbors = new[] { 20, 22 } },
            new LandDef { Id = 22, Type = 20, BornSerial = 0, InitDir = 0, Neighbors = new[] { 21, 23 } },
            new LandDef { Id = 23, Type = 1, BornSerial = 1, InitDir = 24, Neighbors = new[] { 22, 24 } },
            new LandDef { Id = 24, Type = 8, BornSerial = 0, InitDir = 0, Neighbors = new[] { 23, 25 } },
            new LandDef { Id = 25, Type = 24, BornSerial = 0, InitDir = 0, Neighbors = new[] { 24, 26 } },
            new LandDef { Id = 26, Type = 17, BornSerial = 0, InitDir = 0, Neighbors = new[] { 25, 27 } },
            new LandDef { Id = 27, Type = 22, BornSerial = 0, InitDir = 0, Neighbors = new[] { 26, 28, 39 } },
            new LandDef { Id = 28, Type = 20, BornSerial = 0, InitDir = 0, Neighbors = new[] { 27, 29 } },
            new LandDef { Id = 29, Type = 2, BornSerial = 0, InitDir = 0, Neighbors = new[] { 28, 30 } },
            new LandDef { Id = 30, Type = 21, BornSerial = 0, InitDir = 0, Neighbors = new[] { 29, 31 } },
            new LandDef { Id = 31, Type = 15, BornSerial = 0, InitDir = 0, Neighbors = new[] { 30, 32, 35 } },
            new LandDef { Id = 32, Type = 8, BornSerial = 0, InitDir = 0, Neighbors = new[] { 31, 33 } },
            new LandDef { Id = 33, Type = 24, BornSerial = 0, InitDir = 0, Neighbors = new[] { 32, 34 } },
            new LandDef { Id = 34, Type = 12, BornSerial = 0, InitDir = 0, Neighbors = new[] { 33, 0 } },
            new LandDef { Id = 35, Type = 17, BornSerial = 0, InitDir = 0, Neighbors = new[] { 31, 36 } },
            new LandDef { Id = 36, Type = 14, BornSerial = 0, InitDir = 0, Neighbors = new[] { 35, 37 } },
            new LandDef { Id = 37, Type = 19, BornSerial = 0, InitDir = 0, Neighbors = new[] { 36, 38 } },
            new LandDef { Id = 38, Type = 12, BornSerial = 0, InitDir = 0, Neighbors = new[] { 37, 8 } },
            new LandDef { Id = 39, Type = 12, BornSerial = 0, InitDir = 0, Neighbors = new[] { 27, 40 } },
            new LandDef { Id = 40, Type = 19, BornSerial = 0, InitDir = 0, Neighbors = new[] { 39, 41 } },
            new LandDef { Id = 41, Type = 14, BornSerial = 0, InitDir = 0, Neighbors = new[] { 40, 42 } },
            new LandDef { Id = 42, Type = 17, BornSerial = 0, InitDir = 0, Neighbors = new[] { 41, 15 } },
        };

        public static List<LandDef> Lands()
        {
            return new List<LandDef>(Rows);
        }

        public static LandDef Get(int id)
        {
            for (int i = 0; i < Rows.Length; i++) if (Rows[i].Id == id) return Rows[i];
            return null;
        }

        // Deterministic legal neighbour for local facing choices (random monster-tile
        // spawns) where the official rule is unavailable.
        public static int NeighborOrSelf(int landId)
        {
            LandDef d = Get(landId);
            if (d == null || d.Neighbors == null || d.Neighbors.Length == 0) return landId;
            return d.Neighbors[0];
        }

        public static bool Expects(int id)
        {
            return Get(id) != null;
        }

        // Compact human readable row for logs.
        public static string Describe(LandDef d)
        {
            return d.Id + ":type" + d.Type + ":born" + d.BornSerial + ":dir" + d.InitDir
                + ":[" + string.Join(",", d.Neighbors) + "]";
        }

        // Compare the live LandManager.NodeDict (Map_023 scene) with the embedded table.
        // Never rewrites or synthesizes the board. Returns the number of differences.
        public static int Validate()
        {
            int diff = 0;
            LandManager lm = SimpleSingletonProvider<LandManager>.inst;
            if (lm == null)
            {
                PveLog.W("[map-restore] ERROR LandManager missing, cannot validate board");
                return 1;
            }
            Dictionary<int, UnitLand> dict = lm.NodeDict;
            if (dict == null)
            {
                PveLog.W("[map-restore] ERROR LandManager.NodeDict null");
                return 1;
            }
            PveLog.W("[map-restore] board validate scene=" + SceneKey + " lands=" + dict.Count + " expected=" + LandCount);
            if (dict.Count != LandCount)
            {
                PveLog.W("[map-restore] DIFF land count " + dict.Count + " != " + LandCount);
                diff++;
            }
            HashSet<int> seen = new HashSet<int>();
            foreach (LandDef d in Rows)
            {
                UnitLand land;
                if (!dict.TryGetValue(d.Id, out land) || land == null)
                {
                    PveLog.W("[map-restore] DIFF missing land " + d.Id);
                    diff++;
                    continue;
                }
                seen.Add(d.Id);
                if ((int)land.LandType != d.Type)
                {
                    PveLog.W("[map-restore] DIFF land " + d.Id + " type " + (int)land.LandType + " != " + d.Type);
                    diff++;
                }
                if (land.PlayerSerialNumber != d.BornSerial)
                {
                    PveLog.W("[map-restore] DIFF land " + d.Id + " bornSerial " + land.PlayerSerialNumber + " != " + d.BornSerial);
                    diff++;
                }
                LandNode node = land.GetNodeInfo();
                if (node != null && node.initDirLandId != d.InitDir)
                {
                    PveLog.W("[map-restore] DIFF land " + d.Id + " initDir " + node.initDirLandId + " != " + d.InitDir);
                    diff++;
                }
                if (!SameSet(land.AdjacencyLandIds, d.Neighbors))
                {
                    PveLog.W("[map-restore] DIFF land " + d.Id + " neighbors [" + string.Join(",", land.AdjacencyLandIds)
                        + "] != [" + string.Join(",", d.Neighbors) + "]");
                    diff++;
                }
            }
            // adjacency must be symmetric (reads only the live scene)
            foreach (LandDef d in Rows)
            {
                foreach (int n in d.Neighbors)
                {
                    LandDef other = Get(n);
                    if (other == null) { PveLog.W("[map-restore] DIFF land " + d.Id + " neighbor " + n + " absent from table"); diff++; continue; }
                    if (Array.IndexOf(other.Neighbors, d.Id) < 0)
                    {
                        PveLog.W("[map-restore] DIFF asymmetric " + d.Id + "<->" + n);
                        diff++;
                    }
                }
            }
            // lands the scene has but the table does not
            foreach (KeyValuePair<int, UnitLand> kv in dict)
            {
                if (!seen.Contains(kv.Key))
                {
                    PveLog.W("[map-restore] DIFF unexpected land " + kv.Key);
                    diff++;
                }
            }
            // born table / P1 face direction
            for (int slot = 0; slot < BornLandBySlot.Length; slot++)
            {
                int bornId = BornLandBySlot[slot];
                UnitLand l;
                if (!dict.TryGetValue(bornId, out l) || l == null || l.PlayerSerialNumber != slot)
                {
                    PveLog.W("[map-restore] DIFF born slot " + slot + " -> land " + bornId + " (serial mismatch)");
                    diff++;
                    continue;
                }
                PveLog.W("[map-restore] born slot " + slot + " land=" + bornId
                    + " initDir=" + InitDirBySlot[slot] + " front=[" + FrontBySlot[slot] + "]");
            }
            if (diff == 0) PveLog.W("[map-restore] board OK: 42 lands, 4 Born(0/5/18/23), adjacency symmetric, P1 node=0 front=[34]");
            else PveLog.W("[map-restore] board has " + diff + " difference(s); scene left untouched (no rebuild)");
            return diff;
        }

        private static bool SameSet(List<int> a, int[] b)
        {
            if (a == null || b == null) return false;
            if (a.Count != b.Length) return false;
            List<int> x = new List<int>(a);
            List<int> y = new List<int>(b);
            x.Sort();
            y.Sort();
            for (int i = 0; i < x.Count; i++) if (x[i] != y[i]) return false;
            return true;
        }

        // Spawn location policy. Client data has no event TriggerLandUnits and the scene
        // LandGroups list is empty, so fixed server coordinates are unavailable. We use
        // the four Monster tiles first, then a deterministic legal fallback. This is a
        // local equivalent, NOT an official coordinate.
        public static List<int> SpawnCandidates(bool monsterFirst)
        {
            List<int> list = new List<int>();
            if (monsterFirst)
                foreach (int id in MonsterLandIds)
                    if (Expects(id)) list.Add(id);
            // ordinary walkable tiles (no Born / Event / Shop / Relic / Pursuit)
            int[] ordinary = new int[] { 20, 14, 15, 17, 12 }; // Heal, DrawCard, RollGold, BloodLoss, MoveAgain
            foreach (LandDef d in Rows)
            {
                if (Array.IndexOf(ordinary, d.Type) < 0) continue;
                if (!list.Contains(d.Id)) list.Add(d.Id);
            }
            // last resort: remaining non-Born tiles
            foreach (LandDef d in Rows)
            {
                if (d.Type == 1) continue;
                if (!list.Contains(d.Id)) list.Add(d.Id);
            }
            return list;
        }

        public static string TypeName(int type)
        {
            switch (type)
            {
                case 1: return "Born";
                case 2: return "FillingStation";
                case 8: return "Event";
                case 12: return "MoveAgain";
                case 14: return "DrawCard";
                case 15: return "RollGold";
                case 17: return "BloodLoss";
                case 19: return "Monster";
                case 20: return "Heal";
                case 21: return "MonsterPursuit";
                case 22: return "Pveshop";
                case 24: return "Relic";
                default: return "type" + type;
            }
        }
    }
}