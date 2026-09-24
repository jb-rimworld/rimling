using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Furniture for build_room and plan_rooms: keyword resolution (research- and power-aware) and a placer that puts
    // things sensibly inside a room (beds and benches against walls, tables in the middle, chairs at tables, lights
    // spread out) while every free cell, door and workbench spot stays reachable. MAIN THREAD.
    internal static class RoomFurnisher
    {
        // keyword → defNames, best first. For "powered" keywords the electric version only comes first when the
        // colony produces power.
        static readonly Dictionary<string, string[]> Keywords = new Dictionary<string, string[]>
        {
            { "bed", new[] { "Bed" } }, { "double_bed", new[] { "DoubleBed" } }, { "hospital_bed", new[] { "HospitalBed", "Bed" } },
            { "table", new[] { "Table1x2c", "Table2x2c" } }, { "big_table", new[] { "Table2x2c", "Table2x4c" } },
            { "chair", new[] { "DiningChair", "Stool" } }, { "stool", new[] { "Stool" } }, { "armchair", new[] { "Armchair" } },
            { "torch", new[] { "TorchLamp" } }, { "lamp", new[] { "StandingLamp" } }, { "light", new[] { "StandingLamp", "TorchLamp" } },
            { "dresser", new[] { "Dresser" } }, { "end_table", new[] { "EndTable" } },
            { "shelf", new[] { "Shelf", "ShelfSmall" } }, { "small_shelf", new[] { "ShelfSmall" } },
            { "campfire", new[] { "Campfire" } }, { "heater", new[] { "Heater" } }, { "cooler", new[] { "Cooler" } },
            { "stove", new[] { "ElectricStove", "FueledStove" } }, { "fueled_stove", new[] { "FueledStove" } },
            { "butcher_table", new[] { "TableButcher", "ButcherSpot" } },
            { "research_bench", new[] { "SimpleResearchBench", "HiTechResearchBench" } },
            { "tailoring_bench", new[] { "ElectricTailoringBench", "HandTailoringBench" } },
            { "smithy", new[] { "ElectricSmithy", "FueledSmithy" } },
            { "stonecutter", new[] { "TableStonecutter" } }, { "sculpting", new[] { "TableSculpting" } },
            { "machining", new[] { "TableMachining" } }, { "drug_lab", new[] { "DrugLab" } }, { "brewery", new[] { "Brewery" } },
            { "crafting_spot", new[] { "CraftingSpot" } }, { "plant_pot", new[] { "PlantPot" } },
        };

        static readonly HashSet<string> Powered = new HashSet<string> { "light", "stove", "tailoring_bench", "smithy" };

        public static string KeywordList => string.Join(", ", Keywords.Keys);

        static Map powerMap;
        static int powerFrame = -1;
        static bool powerCached;

        // Does the colony make electricity (any generator)? Cached per frame.
        public static bool HasPower(Map map)
        {
            if (map == null) return false;
            int frame = Time.frameCount;
            if (powerMap == map && powerFrame == frame) return powerCached;
            bool any = false;
            try
            {
                foreach (var b in map.listerBuildings.allBuildingsColonist)
                    if (b != null && b.GetComp<CompPowerPlant>() != null) { any = true; break; }
            }
            catch (Exception e) { LogOnce("has power", e); }
            powerMap = map; powerFrame = frame; powerCached = any;
            return any;
        }

        public static bool IsCooler(ThingDef d) => d != null && d.thingClass != null && typeof(Building_Cooler).IsAssignableFrom(d.thingClass);
        public static bool NeedsPower(ThingDef d) => d != null && d.HasComp<CompPowerTrader>() && !d.HasComp<CompPowerPlant>();

        // A keyword or any buildable defName. locked: the thing exists but can't be built yet (research, ideoligion...).
        public static ThingDef Resolve(string q, Map map, out string error, out bool locked)
        {
            error = null;
            locked = false;
            var key = (q ?? "").Trim().ToLowerInvariant().Replace(' ', '_');
            if (key.Length == 0) { error = "empty furniture name"; return null; }
            if (Keywords.TryGetValue(key, out var names))
            {
                IEnumerable<string> order = names;
                if (Powered.Contains(key) && !HasPower(map)) order = names.Reverse();
                foreach (var n in order)
                {
                    var d = DefDatabase<ThingDef>.GetNamedSilentFail(n);
                    if (d != null && BlueprintPlacer.CanPlayerBuild(d, out _)) return d;
                }
                var any = names.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).FirstOrDefault(d => d != null);
                locked = true;
                if (any == null) { error = "'" + q + "' is not available in this game."; return null; }
                BlueprintPlacer.CanPlayerBuild(any, out error);
                return null;
            }
            var bd = BlueprintPlacer.FindBuildable(q, out error) as ThingDef;
            if (bd == null) { error = error ?? "'" + q + "' is not furniture."; return null; }
            if (!BlueprintPlacer.CanPlayerBuild(bd, out error)) { locked = true; return null; }
            return bd;
        }

        static bool IsChair(ThingDef d) => d.building != null && d.building.isSittable;
        static bool IsTable(ThingDef d) => d.surfaceType == SurfaceType.Eat;
        static bool IsLight(ThingDef d) => d.HasComp<CompGlower>() && d.Size.x == 1 && d.Size.z == 1;
        static bool IsBedFacility(ThingDef d) => d.HasComp<CompFacility>() && !d.IsBed;

        // One ASCII character per furniture kind (plan_rooms preview).
        public static char Glyph(ThingDef d)
        {
            if (d == null) return 'F';
            if (d.IsBed) return 'B';
            if (IsCooler(d)) return 'K';
            if (IsTable(d)) return 'T';
            if (IsChair(d)) return 'c';
            if (IsLight(d)) return 'L';
            var n = d.defName ?? "";
            if (n.IndexOf("Stove", StringComparison.OrdinalIgnoreCase) >= 0) return 'S';
            if (n.IndexOf("Research", StringComparison.OrdinalIgnoreCase) >= 0) return 'R';
            if (n.IndexOf("Shelf", StringComparison.OrdinalIgnoreCase) >= 0) return 'H';
            if (d.IsWorkTable) return 'W';
            if (n == "EndTable") return 'e';
            if (n == "Dresser") return 'd';
            return 'F';
        }

        static int WallContacts(CellRect footprint, CellRect interior)
        {
            int n = 0;
            if (footprint.minX == interior.minX) n++;
            if (footprint.maxX == interior.maxX) n++;
            if (footprint.minZ == interior.minZ) n++;
            if (footprint.maxZ == interior.maxZ) n++;
            return n;
        }

        // Places defs inside interior. doorInside: the cell just inside the main door (start of the walkability check);
        // keepFreeCells: other door insides, the cell in front of a cooler... strict: the first thing that doesn't fit
        // returns an error (build_room); otherwise it's skipped and named in skipped (plan_rooms).
        public static string Place(Map map, CellRect interior, IntVec3 doorInside, IEnumerable<IntVec3> keepFreeCells, List<ThingDef> defs,
                                   ThingDef reqStuff, List<BlueprintPlacer.Item> into, List<string> skipped, bool strict, string sizeText)
        {
            var blocked = new HashSet<IntVec3>();      // footprints (and cells that must stay free)
            var keepFree = new HashSet<IntVec3>();     // must stay walkable: door approaches, interaction cells
            if (doorInside.IsValid && interior.Contains(doorInside)) { blocked.Add(doorInside); keepFree.Add(doorInside); }
            if (keepFreeCells != null)
                foreach (var c in keepFreeCells)
                    if (interior.Contains(c)) { blocked.Add(c); keepFree.Add(c); }
            var start = doorInside.IsValid && interior.Contains(doorInside) ? doorInside : keepFree.Count > 0 ? keepFree.First() : interior.CenterCell;
            var impassable = new HashSet<IntVec3>();
            var tables = new List<CellRect>();
            var beds = new List<CellRect>();
            var lights = new List<IntVec3>();
            var interiorCells = interior.Cells.ToList();
            var center = interior.CenterCell;

            // big things first, chairs and bed-side furniture after tables and beds, lights last
            var order = defs.Where(d => d != null).Select((d, i) => new { d, i })
                .OrderBy(x => IsChair(x.d) || IsBedFacility(x.d) ? 2 : IsLight(x.d) ? 3 : 0)
                .ThenByDescending(x => x.d.Size.x * x.d.Size.z).ThenBy(x => x.i).Select(x => x.d).ToList();

            foreach (var def in order)
            {
                ThingDef stuff = null;
                if (def.MadeFromStuff)
                {
                    var req = reqStuff != null && GenStuff.AllowedStuffsFor(def).Contains(reqStuff) ? reqStuff : null;
                    stuff = BlueprintPlacer.PickStuff(def, map, req, out _);
                    if (stuff == null)
                    {
                        if (strict) return "No material available for " + Label(def) + ".";
                        skipped?.Add(Label(def)); continue;
                    }
                }
                if (BlueprintPlacer.IsInstant(def, stuff))
                {
                    if (strict) return Label(def) + " would appear instantly; it can't be planned.";
                    skipped?.Add(Label(def)); continue;
                }
                var rots = def.rotatable ? new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West } : new[] { Rot4.North };
                BlueprintPlacer.Item best = null;
                float bestScore = float.MinValue;
                foreach (var c in interiorCells)
                {
                    foreach (var rot in rots)
                    {
                        var fp = GenAdj.OccupiedRect(c, rot, def.Size);
                        if (!interior.Contains(new IntVec3(fp.minX, 0, fp.minZ)) || !interior.Contains(new IntVec3(fp.maxX, 0, fp.maxZ))) continue;
                        bool clash = false;
                        foreach (var x in fp) if (blocked.Contains(x) || keepFree.Contains(x)) { clash = true; break; }
                        if (clash) continue;
                        IntVec3 ic = IntVec3.Invalid;
                        if (def.hasInteractionCell)
                        {
                            ic = ThingUtility.InteractionCellWhenAt(def, c, rot, map);
                            if (!interior.Contains(ic) || blocked.Contains(ic)) continue;
                        }
                        float score = Score(def, fp, rot, interior, center, start, tables, beds, lights);
                        if (score <= bestScore) continue;
                        var it = new BlueprintPlacer.Item { def = def, stuff = stuff, cell = c, rot = rot };
                        if (!BlueprintPlacer.Check(it, map).Accepted) continue;
                        if (!StaysWalkable(interior, impassable, keepFree, fp, def, ic, start)) continue;
                        best = it; bestScore = score;
                    }
                }
                if (best == null)
                {
                    if (strict)
                        return "Not enough room for " + Label(def) + " in a " + sizeText + " room (inside " + interior.Width + "x" + interior.Height +
                               "). Make the room bigger or ask for less furniture.";
                    skipped?.Add(Label(def));
                    continue;
                }
                var bfp = best.Rect;
                foreach (var x in bfp) { blocked.Add(x); if (def.passability == Traversability.Impassable) impassable.Add(x); }
                if (def.hasInteractionCell) keepFree.Add(ThingUtility.InteractionCellWhenAt(def, best.cell, best.rot, map));
                if (IsTable(def)) tables.Add(bfp);
                if (def.IsBed) beds.Add(bfp);
                if (IsLight(def)) lights.Add(best.cell);
                into.Add(best);
            }
            return null;
        }

        static float Score(ThingDef def, CellRect fp, Rot4 rot, CellRect interior, IntVec3 center, IntVec3 doorInside,
                           List<CellRect> tables, List<CellRect> beds, List<IntVec3> lights)
        {
            float distDoor = fp.CenterCell.DistanceTo(doorInside);
            int walls = WallContacts(fp, interior);
            if (IsTable(def)) return -fp.CenterCell.DistanceTo(center) * 2f - (walls > 0 ? 1f : 0f);
            if (IsChair(def))
            {
                foreach (var t in tables)
                {
                    var dir = ChairFacing(fp.CenterCell, t);
                    if (dir.HasValue) return 100f + (dir.Value == rot ? 50f : 0f) - distDoor * 0.1f;
                }
                return walls * 5f + distDoor * 0.2f;
            }
            if (IsLight(def))
            {
                float spread = 0f;
                if (lights.Count > 0) spread = Mathf.Min(8f, lights.Min(l => l.DistanceTo(fp.CenterCell))) * 3f;
                return walls * 10f + distDoor * 0.1f + spread;
            }
            // beds, dressers, shelves, benches: hug walls, stay away from the door; beds prefer the head (rotation side) against a wall
            float s = walls * 10f + distDoor;
            if (def.IsBed)
            {
                var head = rot.FacingCell;
                bool headOnWall = (head.x > 0 && fp.maxX == interior.maxX) || (head.x < 0 && fp.minX == interior.minX) ||
                                  (head.z > 0 && fp.maxZ == interior.maxZ) || (head.z < 0 && fp.minZ == interior.minZ);
                if (headOnWall) s += 15f;
            }
            else if (IsBedFacility(def) && beds.Count > 0)
            {
                foreach (var b in beds)
                    if (fp.minX <= b.maxX + 1 && fp.maxX >= b.minX - 1 && fp.minZ <= b.maxZ + 1 && fp.maxZ >= b.minZ - 1) { s += 30f; break; }
            }
            return s;
        }

        // If a 1-cell chair touches the table rectangle, the direction it should face.
        static Rot4? ChairFacing(IntVec3 c, CellRect table)
        {
            if (c.z == table.minZ - 1 && c.x >= table.minX && c.x <= table.maxX) return Rot4.North;
            if (c.z == table.maxZ + 1 && c.x >= table.minX && c.x <= table.maxX) return Rot4.South;
            if (c.x == table.minX - 1 && c.z >= table.minZ && c.z <= table.maxZ) return Rot4.East;
            if (c.x == table.maxX + 1 && c.z >= table.minZ && c.z <= table.maxZ) return Rot4.West;
            return null;
        }

        // Flood fill from the door: every non-solid cell and every interaction cell must stay reachable.
        static bool StaysWalkable(CellRect interior, HashSet<IntVec3> impassable, HashSet<IntVec3> keepFree, CellRect fp, ThingDef def, IntVec3 ic, IntVec3 start)
        {
            var solid = new HashSet<IntVec3>(impassable);
            if (def.passability == Traversability.Impassable) foreach (var x in fp) solid.Add(x);
            if (solid.Contains(start)) return false;
            var seen = new HashSet<IntVec3> { start };
            var q = new Queue<IntVec3>();
            q.Enqueue(start);
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                for (int i = 0; i < 4; i++)
                {
                    var n = c + GenAdj.CardinalDirections[i];
                    if (!interior.Contains(n) || solid.Contains(n) || !seen.Add(n)) continue;
                    q.Enqueue(n);
                }
            }
            foreach (var c in interior)
            {
                if (solid.Contains(c)) continue;
                if (!seen.Contains(c)) return false;
            }
            foreach (var k in keepFree) if (interior.Contains(k) && !seen.Contains(k)) return false;
            if (ic.IsValid && !seen.Contains(ic)) return false;
            return true;
        }

        // A cooler goes into the room's wall where the outside is open ground: cold side into the room, hot side out.
        // outerRing: the room's wall rectangle; isOutside: the cell beyond the wall is not part of the building;
        // canStand: that cell is walkable ground. Returns null when no wall spot works.
        public static BlueprintPlacer.Item PlanCooler(Map map, ThingDef cooler, CellRect outer, IEnumerable<IntVec3> avoid, Func<IntVec3, bool> isOutside,
                                                      Func<IntVec3, bool> canStand, Func<IntVec3, bool> isNewWall)
        {
            var inner = outer.ContractedBy(1);
            var avoidList = avoid?.ToList() ?? new List<IntVec3>();
            var spots = new List<(IntVec3 cell, IntVec3 outward, float score)>();
            foreach (var c in outer.EdgeCells)
            {
                if (outer.IsCorner(c) || !isNewWall(c)) continue;
                IntVec3 outward;
                if (c.x == outer.minX) outward = IntVec3.West;
                else if (c.x == outer.maxX) outward = IntVec3.East;
                else if (c.z == outer.minZ) outward = IntVec3.South;
                else outward = IntVec3.North;
                var outside = c + outward;
                var inside = c - outward;
                if (!inner.Contains(inside) || !isOutside(outside) || !canStand(outside)) continue;
                float score = avoidList.Count > 0 ? avoidList.Min(a => a.DistanceTo(c)) : 0f;
                spots.Add((c, outward, score));
            }
            foreach (var s in spots.OrderByDescending(s => s.score))
            {
                var it = new BlueprintPlacer.Item { def = cooler, stuff = cooler.MadeFromStuff ? BlueprintPlacer.PickStuff(cooler, map, null, out _) : null, cell = s.cell, rot = Rot4.FromIntVec3(s.outward) };
                // the wall blueprint is not there yet, so the check sees the spot as it will be once the wall is replaced
                if (BlueprintPlacer.Check(it, map).Accepted) return it;
            }
            return null;
        }
    }
}
