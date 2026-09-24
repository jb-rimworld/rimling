using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // build_room: plans a complete room (walls + door + optional furniture) as blueprints in one step.
    // Everything is planned and validated first; existing walls/natural rock on the outline are reused.
    [RimlingToolProvider]
    public static class BuildRoomTool
    {
        static readonly Dictionary<string, string[]> Furniture = new Dictionary<string, string[]>
        {
            { "bed", new[] { "Bed" } }, { "double_bed", new[] { "DoubleBed" } }, { "table", new[] { "Table1x2c", "Table2x2c" } },
            { "big_table", new[] { "Table2x2c", "Table2x4c" } }, { "chair", new[] { "DiningChair" } }, { "stool", new[] { "Stool" } },
            { "armchair", new[] { "Armchair" } }, { "torch", new[] { "TorchLamp" } }, { "lamp", new[] { "StandingLamp" } },
            { "dresser", new[] { "Dresser" } }, { "end_table", new[] { "EndTable" } }, { "shelf", new[] { "Shelf" } },
            { "campfire", new[] { "Campfire" } }, { "heater", new[] { "Heater" } }, { "stove", new[] { "ElectricStove", "FueledStove" } },
            { "fueled_stove", new[] { "FueledStove" } }, { "butcher_table", new[] { "TableButcher" } }, { "research_bench", new[] { "SimpleResearchBench" } },
            { "plant_pot", new[] { "PlantPot" } },
        };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "build_room",
                Category = Category,
                Description = "Plan a whole room as blueprints: walls around the outline (width x height INCLUDING the walls, min 3x3), one door in the middle of door_side, " +
                              "and optional furniture placed sensibly inside (beds against walls, table in the middle, chairs at the table, torches in corners). " +
                              "Furniture keywords: bed, double_bed, table, big_table, chair, stool, armchair, torch, lamp, dresser, end_table, shelf, campfire, heater, stove, " +
                              "fueled_stove, butcher_table, research_bench, plant_pot, or any buildable defName. x,z = bottom-left (south-west) outer corner; " +
                              "leave them out to search a free spot near 'near' (pawn/thing) or the camera. Existing walls and rock on the outline are reused. " +
                              "Nothing is placed unless everything fits. Undo removes the unbuilt blueprints.",
                ParametersSchema = Schema.Object()
                    .Prop("x", Schema.Integer("South-west outer corner x (optional)."))
                    .Prop("z", Schema.Integer("South-west outer corner z (optional)."))
                    .Prop("width", Schema.Integer("Outer width including walls.", 3, 30), true)
                    .Prop("height", Schema.Integer("Outer height including walls.", 3, 30), true)
                    .Prop("wall_stuff", Schema.String("Wall material (e.g. WoodLog, Steel, BlocksGranite). Default: the one you have most of."))
                    .Prop("furniture_stuff", Schema.String("Material for furniture that needs one (default: the one you have most of)."))
                    .Prop("door_side", Schema.Enum("Where the door goes (default south).", "north", "east", "south", "west"))
                    .Prop("furniture", Schema.Array(Schema.String("Furniture keyword or defName."), "Furniture to place inside (max 12).", 12))
                    .Prop("near", Schema.Ref("Pawn or thing to build near when x/z are not given"))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Build(a)
            });
        }

        sealed class RoomPlan
        {
            public Map map;
            public CellRect rect;
            public Rot4 doorSide;
            public IntVec3 door;
            public ThingDef wallStuff;
            public List<BlueprintPlacer.Item> shell = new List<BlueprintPlacer.Item>();
            public List<BlueprintPlacer.Item> furniture = new List<BlueprintPlacer.Item>();
            public int reused;
            public bool autoPlaced;
            public List<string> shortages = new List<string>();
            public List<string> playerShortages = new List<string>();
            public IEnumerable<BlueprintPlacer.Item> ToPlace => shell.Where(i => !i.reuse).Concat(furniture);
        }

        static bool WallLike(Thing t) => t != null && t.def.passability == Traversability.Impassable && t.def.holdsRoof && t.def.category == ThingCategory.Building;

        // An unbuilt wall or door (blueprint or frame) already planned on this cell.
        static bool PlannedWallOrDoor(IntVec3 c, Map map)
        {
            foreach (var t in c.GetThingList(map))
                if ((t is Blueprint_Build || t is Frame) && t.def.entityDefToBuild is ThingDef td && (td.IsDoor || (td.passability == Traversability.Impassable && td.holdsRoof))) return true;
            return false;
        }

        static ThingDef ResolveFurniture(string q, out string error)
        {
            error = null;
            var key = (q ?? "").Trim().ToLowerInvariant().Replace(' ', '_');
            if (Furniture.TryGetValue(key, out var names))
            {
                foreach (var n in names)
                {
                    var d = DefDatabase<ThingDef>.GetNamedSilentFail(n);
                    if (d != null && BlueprintPlacer.CanPlayerBuild(d, out _)) return d;
                }
                var any = names.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).FirstOrDefault(d => d != null);
                if (any == null) { error = "'" + q + "' is not available in this game."; return null; }
                BlueprintPlacer.CanPlayerBuild(any, out error);
                return null;
            }
            var bd = BlueprintPlacer.FindBuildable(q, out error) as ThingDef;
            if (bd == null) { error = error ?? "'" + q + "' is not furniture."; return null; }
            if (!BlueprintPlacer.CanPlayerBuild(bd, out error)) return null;
            return bd;
        }

        // ---------------- planning ----------------
        static ToolResult Plan(JsonValue a, out RoomPlan plan)
        {
            plan = new RoomPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            if (GodModeBlocks(out var gfail)) return gfail;
            if (!TryGetInt(a, "width", out int w) || !TryGetInt(a, "height", out int h)) return Invalid("width and height (outer size including walls) are required.");
            if (w < 3 || h < 3 || w > 30 || h > 30) return Invalid("width and height must be 3-30 (including walls).");
            if (!TryParseRot(a.GetString("door_side"), Rot4.South, out plan.doorSide)) return Invalid("door_side must be north, east, south or west.");

            var wallDef = ThingDefOf.Wall;
            var doorDef = ThingDefOf.Door;
            if (!BlueprintPlacer.CanPlayerBuild(wallDef, out var why) || !BlueprintPlacer.CanPlayerBuild(doorDef, out why)) return Invalid(why);
            ThingDef reqWall = null, reqFurn = null;
            if (a.Has("wall_stuff")) { reqWall = BlueprintPlacer.FindStuff(a.GetString("wall_stuff"), out var e1); if (reqWall == null) return NotFound(e1); }
            if (a.Has("furniture_stuff")) { reqFurn = BlueprintPlacer.FindStuff(a.GetString("furniture_stuff"), out var e2); if (reqFurn == null) return NotFound(e2); }
            plan.wallStuff = BlueprintPlacer.PickStuff(wallDef, map, reqWall, out var serr);
            if (plan.wallStuff == null) return Invalid(serr ?? "No material for walls.");
            var doorStuff = GenStuff.AllowedStuffsFor(doorDef).Contains(plan.wallStuff) ? plan.wallStuff : BlueprintPlacer.PickStuff(doorDef, map, null, out _);

            var furnDefs = new List<ThingDef>();
            foreach (var f in Items(a["furniture"]).Take(12))
            {
                var d = ResolveFurniture(f.AsString(), out var ferr);
                if (d == null) return NotFound("Furniture '" + f.AsString() + "': " + ferr);
                furnDefs.Add(d);
            }

            // location
            if (a.Has("x") && a.Has("z"))
            {
                if (!TryGetInt(a, "x", out int x) || !TryGetInt(a, "z", out int z)) return Invalid("x and z must be numbers.");
                plan.rect = new CellRect(x, z, w, h);
                if (!plan.rect.InBounds(map)) return Invalid("The room " + RectText(plan.rect) + " does not fit on the map (size " + map.Size.x + " x " + map.Size.z + ").");
            }
            else
            {
                IntVec3 origin = IntVec3.Invalid;
                if (a.Has("near"))
                {
                    var refs = new Refs(map);
                    if (!refs.TryThing(a["near"], out var t, out var nerr)) return NotFound(nerr);
                    origin = t.PositionHeld;
                }
                else { try { origin = Find.CameraDriver.MapPosition; } catch { } }
                if (!origin.IsValid || !origin.InBounds(map)) origin = map.Center;
                if (!TryFindFreeRect(map, origin, w, h, out plan.rect)) return NotFound("No free " + w + "x" + h + " spot found near " + CellText(origin) + ". Give x and z, or a smaller size.");
                plan.autoPlaced = true;
            }

            // shell: walls + door
            plan.door = plan.rect.GetCenterCellOnEdge(plan.doorSide);
            var problems = new List<string>();
            foreach (var c in plan.rect.EdgeCells)
            {
                if (c.InNoBuildEdgeArea(map)) { problems.Add(CellText(c) + " too close to the map edge"); continue; }
                bool isDoor = c == plan.door;
                var ed = c.GetEdifice(map);
                if (ed != null && ed.def.IsDoor) { plan.reused++; continue; }            // any existing door on the outline stays
                if (PlannedWallOrDoor(c, map)) { plan.reused++; continue; }
                if (!isDoor && WallLike(ed)) { plan.reused++; continue; }
                var it = new BlueprintPlacer.Item { def = isDoor ? (BuildableDef)doorDef : wallDef, stuff = isDoor ? doorStuff : plan.wallStuff, cell = c, rot = Rot4.North };
                var rep = BlueprintPlacer.Check(it, map);
                if (!rep.Accepted) { problems.Add(CellText(c) + ": " + (string.IsNullOrEmpty(rep.Reason) ? "blocked" : Strip(rep.Reason))); continue; }
                plan.shell.Add(it);
            }
            if (problems.Count > 0) return Invalid("The outline " + RectText(plan.rect) + " is blocked: " + string.Join("; ", problems.Take(5)) + (problems.Count > 5 ? "; …" : "") + ".");

            var interior = plan.rect.ContractedBy(1);
            foreach (var c in interior)
            {
                if (c.Fogged(map)) return Invalid("Part of the inside is unexplored (" + CellText(c) + ").");
                var ed = c.GetEdifice(map);
                if (ed != null && ed.def.passability == Traversability.Impassable) return Invalid("Something solid is inside the room at " + CellText(c) + " (" + Label(ed) + "): mine or deconstruct it first, or pick another spot.");
            }

            // furniture
            if (furnDefs.Count > 0)
            {
                var ferr = PlanFurniture(plan, interior, furnDefs, reqFurn);
                if (ferr != null) return ferr;
            }
            BlueprintPlacer.Shortages(plan.ToPlace, map, plan.shortages, plan.playerShortages);
            return null;
        }

        static bool TryFindFreeRect(Map map, IntVec3 near, int w, int h, out CellRect found)
        {
            found = default(CellRect);
            float maxR = Mathf.Min(35f, GenRadial.MaxRadialPatternRadius - 1f);
            foreach (var c in GenRadial.RadialCellsAround(near, maxR, true))
            {
                var cand = new CellRect(c.x - w / 2, c.z - h / 2, w, h);
                if (!cand.InBounds(map)) continue;
                bool Free(IntVec3 x) =>
                    !x.Fogged(map) && !x.InNoBuildEdgeArea(map) && x.GetEdifice(map) == null && map.zoneManager.ZoneAt(x) == null && x.Standable(map)
                    && !x.GetThingList(map).Any(t => t is Blueprint || t is Frame || t is Pawn)
                    && GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, x, map, Rot4.North);
                // cheap rejection on corners and centre before scanning every cell
                if (!Free(new IntVec3(cand.minX, 0, cand.minZ)) || !Free(new IntVec3(cand.maxX, 0, cand.maxZ)) ||
                    !Free(new IntVec3(cand.minX, 0, cand.maxZ)) || !Free(new IntVec3(cand.maxX, 0, cand.minZ)) || !Free(cand.CenterCell)) continue;
                bool ok = true;
                foreach (var x in cand) if (!Free(x)) { ok = false; break; }
                if (ok) { found = cand; return true; }
            }
            return false;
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

        static bool IsChair(ThingDef d) => d.building != null && d.building.isSittable;
        static bool IsTable(ThingDef d) => d.surfaceType == SurfaceType.Eat;
        static bool IsLight(ThingDef d) => d.HasComp(typeof(CompGlower)) && d.Size.x == 1 && d.Size.z == 1;

        static ToolResult PlanFurniture(RoomPlan plan, CellRect interior, List<ThingDef> defs, ThingDef reqStuff)
        {
            var map = plan.map;
            var inward = plan.doorSide.Opposite.FacingCell;
            var doorInside = plan.door + inward;
            var blocked = new HashSet<IntVec3> { doorInside };      // footprints (and the cell behind the door)
            var keepFree = new HashSet<IntVec3> { doorInside };     // must stay walkable (door approach, interaction cells)
            var impassable = new HashSet<IntVec3>();
            var tables = new List<CellRect>();
            var interiorCells = interior.Cells.ToList();
            var center = interior.CenterCell;

            // big things first, chairs after tables, lights last
            var order = defs.Select((d, i) => new { d, i })
                .OrderBy(x => IsChair(x.d) ? 2 : IsLight(x.d) ? 3 : 0)
                .ThenByDescending(x => x.d.Size.x * x.d.Size.z).ThenBy(x => x.i).Select(x => x.d).ToList();

            foreach (var def in order)
            {
                ThingDef stuff = null;
                if (def.MadeFromStuff)
                {
                    var req = reqStuff != null && GenStuff.AllowedStuffsFor(def).Contains(reqStuff) ? reqStuff : null;
                    stuff = BlueprintPlacer.PickStuff(def, map, req, out _);
                    if (stuff == null) return Invalid("No material available for " + Label(def) + ".");
                }
                if (BlueprintPlacer.IsInstant(def, stuff)) return Invalid(Label(def) + " would appear instantly; it can't be planned.");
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
                        float score = Score(def, fp, rot, interior, center, doorInside, tables);
                        if (score <= bestScore) continue;
                        var it = new BlueprintPlacer.Item { def = def, stuff = stuff, cell = c, rot = rot };
                        if (!BlueprintPlacer.Check(it, map).Accepted) continue;
                        if (!StaysWalkable(interior, blocked, impassable, keepFree, fp, def, ic, doorInside)) continue;
                        best = it; bestScore = score;
                    }
                }
                if (best == null)
                    return Invalid("Not enough room for " + Label(def) + " in a " + plan.rect.Width + "x" + plan.rect.Height + " room (inside " + interior.Width + "x" + interior.Height +
                                   "). Make the room bigger or ask for less furniture.");
                var bfp = best.Rect;
                foreach (var x in bfp) { blocked.Add(x); if (def.passability == Traversability.Impassable) impassable.Add(x); }
                if (def.hasInteractionCell) keepFree.Add(ThingUtility.InteractionCellWhenAt(def, best.cell, best.rot, map));
                if (IsTable(def)) tables.Add(bfp);
                plan.furniture.Add(best);
            }
            return null;
        }

        static float Score(ThingDef def, CellRect fp, Rot4 rot, CellRect interior, IntVec3 center, IntVec3 doorInside, List<CellRect> tables)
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
            if (IsLight(def)) return walls * 10f + distDoor * 0.1f;
            // beds, dressers, shelves, benches: hug walls, stay away from the door; beds prefer the head (rotation side) against a wall
            float s = walls * 10f + distDoor;
            if (def.IsBed)
            {
                var head = rot.FacingCell;
                bool headOnWall = (head.x > 0 && fp.maxX == interior.maxX) || (head.x < 0 && fp.minX == interior.minX) ||
                                  (head.z > 0 && fp.maxZ == interior.maxZ) || (head.z < 0 && fp.minZ == interior.minZ);
                if (headOnWall) s += 15f;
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

        // Flood fill from the door: every non-furniture cell and every interaction cell must stay reachable.
        static bool StaysWalkable(CellRect interior, HashSet<IntVec3> blocked, HashSet<IntVec3> impassable, HashSet<IntVec3> keepFree, CellRect fp, ThingDef def, IntVec3 ic, IntVec3 start)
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

        // ---------------- preview / execute ----------------
        static string Describe(RoomPlan plan)
        {
            var s = Tx("PreviewRoom", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), Label(plan.wallStuff), RotLabel(plan.doorSide));
            if (plan.furniture.Count > 0) s += " " + Tx("PreviewRoomFurniture", JoinLimited(plan.furniture.Select(f => Label(f.def)).ToList(), 8));
            if (plan.playerShortages.Count > 0) s += " " + string.Join(" ", plan.playerShortages);
            return s;
        }

        static ToolResult Build(JsonValue a)
        {
            var err = Plan(a, out var plan);
            if (err != null) return err;
            var map = plan.map;
            var placed = new List<BlueprintPlacer.Placed>();
            var ours = new HashSet<Thing>();
            foreach (var it in plan.ToPlace)
            {
                var rep = BlueprintPlacer.Check(it, map);
                Thing bp = null;
                var replaced = new List<BlueprintPlacer.Memo>();
                if (rep.Accepted)
                {
                    try { bp = BlueprintPlacer.Place(it, map, replaced, ours); } catch (Exception e) { LogOnce("room blueprint", e); }
                }
                if (bp == null)
                {
                    if (replaced.Count > 0) placed.Add(BlueprintPlacer.Record(it, map, replaced));   // plans this attempt already replaced come back too
                    BlueprintPlacer.Remove(placed);
                    return ToolResult.Fail("failed", "Placing " + Label(it.def) + " at " + CellText(it.cell) + " failed" + (rep.Accepted ? "" : ": " + Strip(rep.Reason)) + "; nothing was placed.");
                }
                placed.Add(BlueprintPlacer.Record(it, map, replaced));
                ours.Add(bp);
            }
            var data = JsonValue.NewObject();
            data["rect"] = RectJson(plan.rect);
            data["door"] = Pos(plan.door);
            var furn = JsonValue.NewArray();
            foreach (var f in plan.furniture) furn.Add(JsonValue.NewObject().Set("def", f.def.defName).Set("pos", Pos(f.cell)).Set("rot", RotName(f.rot)));
            data["furniture"] = furn;
            var r = ToolResult.Success("Planned a " + plan.rect.Width + "x" + plan.rect.Height + " room at " + RectText(plan.rect) + (plan.autoPlaced ? " (free spot found automatically)" : "") +
                                       " with " + Label(plan.wallStuff) + " walls and the door on the " + RotName(plan.doorSide) + " side: " + placed.Count + " blueprints" +
                                       (plan.reused > 0 ? ", " + plan.reused + " existing wall cells reused" : "") +
                                       (plan.furniture.Count > 0 ? "; furniture: " + string.Join(", ", plan.furniture.Select(f => Label(f.def))) : "") + "." +
                                       (plan.shortages.Count > 0 ? " Warning: " + string.Join("; ", plan.shortages) + "." : "") +
                                       " Colonists will build it; roofs appear automatically once the walls stand.", data);
            r.WithChange(Tx("ChangeRoom", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), placed.Count));
            r.WithUndo(() => BlueprintPlacer.Remove(placed), Tx("UndoBlueprints"));
            return r;
        }
    }
}
