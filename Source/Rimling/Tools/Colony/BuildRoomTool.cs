using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // build_room: plans ONE room (walls + door + optional furniture) as blueprints in one step. Without x/z the spot
    // is chosen by the same site search as plan_rooms (buildable ground near the colony, existing walls/rock reused,
    // door facing the colony). Everything is planned and validated first; nothing is placed unless it all fits.
    [RimlingToolProvider]
    public static class BuildRoomTool
    {
        const string ToolName = "build_room";
        static readonly Rot4[] Sides = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = ToolName,
                Category = Category,
                Description = "Plan ONE room as blueprints: walls around the outline (width x height INCLUDING the walls, min 3x3), one door in the middle of door_side, " +
                              "and optional furniture placed sensibly inside (beds against walls, table in the middle, chairs at the table, lights spread out; " +
                              "a cooler goes into an outer wall). For two or more rooms use plan_rooms instead: it shares walls and adds a corridor, which is much cheaper. " +
                              "Furniture keywords: " + RoomFurnisher.KeywordList + ", or any buildable defName. x,z = bottom-left (south-west) outer corner; " +
                              "leave them out to let the planner pick a spot near 'near' (default: next to the colony) on buildable ground, reusing existing walls/rock " +
                              "and facing the door towards the colony when door_side is not given. Nothing is placed unless everything fits. Undo removes the unbuilt blueprints.",
                ParametersSchema = Schema.Object()
                    .Prop("x", Schema.Integer("South-west outer corner x (optional)."))
                    .Prop("z", Schema.Integer("South-west outer corner z (optional)."))
                    .Prop("width", Schema.Integer("Outer width including walls.", 3, 30), true)
                    .Prop("height", Schema.Integer("Outer height including walls.", 3, 30), true)
                    .Prop("wall_stuff", Schema.String("Wall material (e.g. WoodLog, Steel, BlocksGranite). Default: the one you have most of."))
                    .Prop("furniture_stuff", Schema.String("Material for furniture that needs one (default: the one you have most of)."))
                    .Prop("door_side", Schema.Enum("Where the door goes (default: the side facing the colony).", "north", "east", "south", "west"))
                    .Prop("furniture", Schema.Array(Schema.String("Furniture keyword or defName."), "Furniture to place inside (max 12).", 12))
                    .Prop("near", Schema.String("Where to look for a spot when x/z are not given: 'colony' (default), 'camera', 'x,z', or a pawn/thing id or name."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan, true); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Build(ctx, a)
            });
        }

        sealed class RoomPlan
        {
            public Map map;
            public CellRect rect;
            public Rot4 doorSide;
            public IntVec3 door;
            public ThingDef wallStuff, doorStuff;
            public List<BlueprintPlacer.Item> shell = new List<BlueprintPlacer.Item>();
            public List<BlueprintPlacer.Item> furniture = new List<BlueprintPlacer.Item>();
            public BlueprintPlacer.Item cooler;
            public int reused;
            public bool autoPlaced;
            public List<string> shortages = new List<string>();
            public List<string> playerShortages = new List<string>();
            public List<string> notes = new List<string>();
            public IEnumerable<BlueprintPlacer.Item> ToPlace
            {
                get
                {
                    var items = shell.Where(i => !i.reuse);
                    if (cooler != null) items = items.Concat(new[] { cooler });
                    return items.Concat(furniture);
                }
            }
        }

        static bool WallLike(Thing t) => t != null && t.def.passability == Traversability.Impassable && t.def.holdsRoof && t.def.category == ThingCategory.Building;

        // An unbuilt wall or door (blueprint or frame) already planned on this cell.
        static bool PlannedWallOrDoor(IntVec3 c, Map map)
        {
            foreach (var t in c.GetThingList(map))
                if ((t is Blueprint_Build || t is Frame) && t.def.entityDefToBuild is ThingDef td && (td.IsDoor || (td.passability == Traversability.Impassable && td.holdsRoof))) return true;
            return false;
        }

        static bool PlannedDoor(IntVec3 c, Map map)
        {
            foreach (var t in c.GetThingList(map))
                if ((t is Blueprint_Build || t is Frame) && t.def.entityDefToBuild is ThingDef td && td.IsDoor) return true;
            return false;
        }

        // ---------------- planning ----------------
        static ToolResult Plan(JsonValue a, out RoomPlan plan, bool forPreview)
        {
            plan = new RoomPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            if (GodModeBlocks(out var gfail)) return gfail;
            if (!TryGetInt(a, "width", out int w) || !TryGetInt(a, "height", out int h)) return Invalid("width and height (outer size including walls) are required.");
            if (w < 3 || h < 3 || w > 30 || h > 30) return Invalid("width and height must be 3-30 (including walls).");
            bool hasSide = !string.IsNullOrEmpty(a.GetString("door_side"));
            if (!TryParseRot(a.GetString("door_side"), Rot4.South, out plan.doorSide)) return Invalid("door_side must be north, east, south or west.");

            var wallDef = ThingDefOf.Wall;
            var doorDef = ThingDefOf.Door;
            if (!BlueprintPlacer.CanPlayerBuild(wallDef, out var why) || !BlueprintPlacer.CanPlayerBuild(doorDef, out why)) return Invalid(why);
            ThingDef reqWall = null, reqFurn = null;
            if (a.Has("wall_stuff")) { reqWall = BlueprintPlacer.FindStuff(a.GetString("wall_stuff"), out var e1); if (reqWall == null) return NotFound(e1); }
            if (a.Has("furniture_stuff")) { reqFurn = BlueprintPlacer.FindStuff(a.GetString("furniture_stuff"), out var e2); if (reqFurn == null) return NotFound(e2); }
            plan.wallStuff = BlueprintPlacer.PickStuff(wallDef, map, reqWall, out var serr);
            if (plan.wallStuff == null) return Invalid(serr ?? "No material for walls.");
            plan.doorStuff = GenStuff.AllowedStuffsFor(doorDef).Contains(plan.wallStuff) ? plan.wallStuff : BlueprintPlacer.PickStuff(doorDef, map, null, out _);

            var furnDefs = new List<ThingDef>();
            ThingDef coolerDef = null;
            foreach (var f in Items(a["furniture"]).Take(12))
            {
                var d = RoomFurnisher.Resolve(f.AsString(), map, out var ferr, out bool locked);
                if (d == null) return locked ? Invalid("Furniture '" + f.AsString() + "': " + ferr) : NotFound("Furniture '" + f.AsString() + "': " + ferr);
                if (RoomFurnisher.IsCooler(d)) { coolerDef = d; continue; }
                furnDefs.Add(d);
            }

            // location
            IntVec3 origin;
            bool explicitNear = false;
            if (a.Has("x") && a.Has("z"))
            {
                if (!TryGetInt(a, "x", out int x) || !TryGetInt(a, "z", out int z)) return Invalid("x and z must be numbers.");
                plan.rect = new CellRect(x, z, w, h);
                if (!plan.rect.InBounds(map)) return Invalid("The room " + RectText(plan.rect) + " does not fit on the map (size " + map.Size.x + " x " + map.Size.z + ").");
                if (!hasSide) plan.doorSide = BestDoorSide(map, plan.rect, SiteGrid.ColonyCenter(map));
                var err = PlanShell(plan, plan.doorStuff);
                if (err != null) return err;
                var cerr = PlanCoolerFor(plan, coolerDef);
                if (cerr != null) return Invalid(cerr + " Pick another spot or leave the cooler out.");
            }
            else
            {
                if (!SiteGrid.TryResolveNear(a["near"], map, out origin, out explicitNear, out var nerr)) return NotFound(nerr);
                var shapes = new List<SiteGrid.Shape>();
                for (int i = 0; i < 4; i++)
                {
                    if (hasSide && Sides[i] != plan.doorSide) continue;
                    var outer = new CellRect(0, 0, w, h);
                    var s = new SiteGrid.Shape { w = w, h = h, tag = i, allExitsRequired = true };
                    s.outers.Add(outer);
                    s.inners.Add(outer.ContractedBy(1));
                    s.exits.Add(new SiteGrid.Exit { cell = outer.GetCenterCellOnEdge(Sides[i]), outward = Sides[i].FacingCell });
                    shapes.Add(s);
                }
                var grid = SiteGrid.Build(map, origin, Math.Max(w, h) + (explicitNear ? 38 : 52));
                var tries = new List<SiteGrid.Candidate>();
                if (SiteGrid.Recall(ToolName, a, map, out int mt, out int mx, out int mz))
                {
                    var s = shapes.FirstOrDefault(x => x.tag == mt);
                    var again = s != null ? grid.Evaluate(s, mx, mz, origin, 1f) : null;
                    if (again != null) tries.Add(again);
                }
                tries.AddRange(grid.Search(shapes, origin, explicitNear ? 1.5f : 1f, explicitNear ? 35f : 50f, 12));
                SiteGrid.Candidate chosen = null;
                ToolResult lastErr = null;
                foreach (var cand in tries)
                {
                    plan.rect = cand.Bounds;
                    plan.doorSide = Sides[cand.shape.tag & 3];
                    plan.shell.Clear();
                    plan.reused = 0;
                    plan.cooler = null;
                    var err = PlanShell(plan, plan.doorStuff);
                    if (err == null)
                    {
                        var cerr = PlanCoolerFor(plan, coolerDef);
                        if (cerr != null) err = Invalid(cerr);
                    }
                    if (err != null) { lastErr = lastErr ?? err; continue; }
                    chosen = cand;
                    break;
                }
                if (chosen == null)
                    return NotFound("No free " + w + "x" + h + " spot found near " + CellText(origin) + (lastErr != null ? " (" + lastErr.Text + ")" : "") +
                                    ". Give x and z, another 'near', or a smaller size.");
                plan.autoPlaced = true;
                SiteGrid.Remember(ToolName, a, map, chosen);
            }

            var interior = plan.rect.ContractedBy(1);
            var doorInside = plan.door + plan.doorSide.Opposite.FacingCell;
            if (furnDefs.Count > 0)
            {
                var keep = new List<IntVec3>();
                if (plan.cooler != null) keep.Add(plan.cooler.cell - plan.cooler.rot.FacingCell);
                foreach (var c in plan.rect.EdgeCells)
                {
                    if (c == plan.door || !(c.GetEdifice(map) is Building b && b.def.IsDoor)) continue;
                    for (int i = 0; i < 4; i++) { var n = c + GenAdj.CardinalDirections[i]; if (interior.Contains(n)) keep.Add(n); }
                }
                var ferr = RoomFurnisher.Place(map, interior, doorInside, keep, furnDefs, reqFurn, plan.furniture, null, true, plan.rect.Width + "x" + plan.rect.Height);
                if (ferr != null) return Invalid(ferr);
            }
            BlueprintPlacer.Shortages(plan.ToPlace, map, plan.shortages, plan.playerShortages);
            if (forPreview && plan.autoPlaced)
            {
                try { HighlightService.Add(new GlobalTargetInfo(plan.rect.CenterCell, map), plan.rect.Cells.ToList(), map, 40f); }
                catch (Exception e) { LogOnce("room highlight", e); }
            }
            return null;
        }

        // A cooler goes into a new wall piece with open ground behind it (cold side inside). null = done or not asked for.
        static string PlanCoolerFor(RoomPlan plan, ThingDef coolerDef)
        {
            if (coolerDef == null) return null;
            var map = plan.map;
            var newWalls = new HashSet<IntVec3>(plan.shell.Where(i => !i.reuse && i.def == ThingDefOf.Wall).Select(i => i.cell));
            var rect = plan.rect;
            var it = RoomFurnisher.PlanCooler(map, coolerDef, rect, new[] { plan.door }, c => !rect.Contains(c),
                                              c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null, c => newWalls.Contains(c));
            if (it == null) return "There is no wall spot for " + Label(coolerDef) + " with open ground behind it.";
            plan.shell.RemoveAll(i => i.cell == it.cell);
            plan.cooler = it;
            return null;
        }

        // With x/z but no door_side: the side whose outside cell is open ground closest to the colony.
        static Rot4 BestDoorSide(Map map, CellRect rect, IntVec3 colony)
        {
            Rot4 best = Rot4.South;
            float bestDist = float.MaxValue;
            foreach (var side in Sides)
            {
                var outside = rect.GetCenterCellOnEdge(side) + side.FacingCell;
                if (!outside.InBounds(map) || !outside.Standable(map)) continue;
                float d = outside.DistanceTo(colony);
                if (d < bestDist) { bestDist = d; best = side; }
            }
            return best;
        }

        // Walls + door on the outline (existing walls, rock and doors are kept) and a solid-free inside.
        static ToolResult PlanShell(RoomPlan plan, ThingDef doorStuff)
        {
            var map = plan.map;
            var wallDef = ThingDefOf.Wall;
            var doorDef = ThingDefOf.Door;
            plan.door = plan.rect.GetCenterCellOnEdge(plan.doorSide);
            var problems = new List<string>();
            foreach (var c in plan.rect.EdgeCells)
            {
                if (c.InNoBuildEdgeArea(map)) { problems.Add(CellText(c) + " too close to the map edge"); continue; }
                bool isDoor = c == plan.door;
                var ed = c.GetEdifice(map);
                if (ed != null && ed.def.IsDoor) { plan.reused++; continue; }            // any existing door on the outline stays
                // The entrance keeps only a planned door; a planned wall there is replaced by the door (else no way in).
                if (isDoor ? PlannedDoor(c, map) : PlannedWallOrDoor(c, map)) { plan.reused++; continue; }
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
            return null;
        }

        // ---------------- preview / execute ----------------
        static string Describe(RoomPlan plan)
        {
            var s = Tx("PreviewRoom", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), Label(plan.wallStuff), RotLabel(plan.doorSide));
            var furn = plan.furniture.Select(f => Label(f.def)).ToList();
            if (plan.cooler != null) furn.Add(Label(plan.cooler.def));
            if (furn.Count > 0) s += " " + Tx("PreviewRoomFurniture", JoinLimited(furn, 8));
            if (plan.autoPlaced) s += " " + Tx("PreviewSpotShown");
            if (plan.playerShortages.Count > 0) s += " " + string.Join(" ", plan.playerShortages);
            return s;
        }

        static ToolResult Build(ToolContext ctx, JsonValue a)
        {
            var err = Plan(a, out var plan, false);
            if (err != null) return err;
            var capacity = WorkCapacity.Check(ctx, plan.map, plan.ToPlace);
            if (capacity != null) return capacity;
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
            if (plan.cooler != null) furn.Add(JsonValue.NewObject().Set("def", plan.cooler.def.defName).Set("pos", Pos(plan.cooler.cell)).Set("rot", RotName(plan.cooler.rot)));
            data["furniture"] = furn;
            var labels = plan.furniture.Select(f => Label(f.def)).ToList();
            if (plan.cooler != null) labels.Add(Label(plan.cooler.def) + " (in the wall)");
            bool needsPower = plan.ToPlace.Any(i => RoomFurnisher.NeedsPower(i.def as ThingDef));
            var r = ToolResult.Success("Planned a " + plan.rect.Width + "x" + plan.rect.Height + " room at " + RectText(plan.rect) + (plan.autoPlaced ? " (spot chosen automatically)" : "") +
                                       " with " + Label(plan.wallStuff) + " walls and the door on the " + RotName(plan.doorSide) + " side: " + placed.Count + " blueprints" +
                                       (plan.reused > 0 ? ", " + plan.reused + " existing wall cells reused" : "") +
                                       (labels.Count > 0 ? "; furniture: " + string.Join(", ", labels) : "") + "." +
                                       (plan.shortages.Count > 0 ? " Warning: " + string.Join("; ", plan.shortages) + "." : "") +
                                       (needsPower ? (RoomFurnisher.HasPower(map) ? " Connect the powered things to electricity." : " Some things need electricity and the colony has no generator yet.") : "") +
                                       " Colonists will build it; roofs appear automatically once the walls stand.", data);
            r.WithChange(Tx("ChangeRoom", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), placed.Count));
            r.WithUndo(() => BlueprintPlacer.Remove(placed), Tx("UndoBlueprints"));
            return r;
        }
    }
}
