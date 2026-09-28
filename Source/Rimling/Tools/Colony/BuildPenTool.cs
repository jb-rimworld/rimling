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
    // build_pen: plans one complete animal pen (fence, one gate and a pen marker) atomically. Existing walls,
    // natural rock and fences on the outline are reused. Without x/z, SiteGrid chooses passable ground near the
    // colony and gives fertile ground a small bonus so grazers have a better chance of finding grass.
    [RimlingToolProvider]
    public static class BuildPenTool
    {
        const string ToolName = "build_pen";
        static readonly Rot4[] Sides = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = ToolName,
                Category = Category,
                Description = "Plan ONE complete animal pen as blueprints: a fence ring around the outline (width x height INCLUDING the fence, default 9x9, min 5x5), " +
                              "one fence gate in the middle of gate_side, and an animal pen marker inside. Existing walls, natural rock and fences on the outline are reused. " +
                              "x,z = bottom-left (south-west) outer corner; leave them out to let the planner pick mostly passable, preferably fertile ground near 'near' " +
                              "(default: next to the colony), with the gate facing the colony when gate_side is not given. Pens do not need a roof. " +
                              "Nothing is placed unless the complete fence, gate and marker all fit. Use this instead of placing fences one by one.",
                ParametersSchema = Schema.Object()
                    .Prop("x", Schema.Integer("South-west outer corner x (optional; give x and z together)."))
                    .Prop("z", Schema.Integer("South-west outer corner z (optional; give x and z together)."))
                    .Prop("width", Schema.Integer("Outer width including the fence (default 9).", 5, 25))
                    .Prop("height", Schema.Integer("Outer height including the fence (default 9).", 5, 25))
                    .Prop("gate_side", Schema.Enum("Where the fence gate goes (default: the side facing the colony).", "north", "east", "south", "west"))
                    .Prop("fence_stuff", Schema.String("Fence and gate material (e.g. WoodLog or Steel). Default: the allowed material the colony has most of."))
                    .Prop("near", Schema.String("Where to look when x/z are omitted: 'colony' (default), 'camera', 'x,z', or a pawn/thing id or name."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan, true); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Build(ctx, a)
            });
        }

        sealed class MaterialRow
        {
            public ThingDef def;
            public int need, available;
        }

        sealed class PenPlan
        {
            public Map map;
            public CellRect rect;
            public Rot4 gateSide;
            public IntVec3 gate, marker;
            public ThingDef fenceDef, gateDef, markerDef;
            public ThingDef fenceStuff, gateStuff, markerStuff;
            public readonly List<BlueprintPlacer.Item> shell = new List<BlueprintPlacer.Item>();
            public BlueprintPlacer.Item markerItem;
            public int reused;
            public bool markerReused, autoPlaced;
            public readonly List<string> shortages = new List<string>();
            public readonly List<string> playerShortages = new List<string>();
            public readonly List<MaterialRow> materials = new List<MaterialRow>();
            public IEnumerable<BlueprintPlacer.Item> ToPlace => markerItem == null ? shell : shell.Concat(new[] { markerItem });
        }

        static ThingDef BuiltDef(Thing t)
        {
            if (t == null) return null;
            if (t is Blueprint_Build || t is Frame) return t.def.entityDefToBuild as ThingDef;
            return t.def;
        }

        static bool WallOrRock(ThingDef d) => d != null && d.category == ThingCategory.Building &&
            ((d.building != null && d.building.isNaturalRock) || (d.passability == Traversability.Impassable && d.holdsRoof));

        static bool Existing(Thing t) => t != null && !(t is Blueprint_Install) &&
            (!(t is Blueprint_Build || t is Frame) || t.Faction == Faction.OfPlayer);

        static bool HasExact(IntVec3 c, Map map, ThingDef def)
            => c.GetThingList(map).Any(t => Existing(t) && BuiltDef(t) == def);

        // Returns true for a barrier a pen can safely reuse. A second gate is rejected so the tool always makes one entrance.
        static bool ReusableBarrier(IntVec3 c, PenPlan plan, out bool extraGate)
        {
            extraGate = false;
            foreach (var t in c.GetThingList(plan.map))
            {
                if (!Existing(t)) continue;
                var d = BuiltDef(t);
                if (d == plan.gateDef) { extraGate = true; return false; }
                if (d == plan.fenceDef || WallOrRock(d)) return true;
            }
            return false;
        }

        static ToolResult Plan(JsonValue a, out PenPlan plan, bool forPreview)
        {
            plan = new PenPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            if (GodModeBlocks(out var gfail)) return gfail;

            int w = a.GetInt("width", 9), h = a.GetInt("height", 9);
            if (w < 5 || h < 5 || w > 25 || h > 25) return Invalid("width and height must be 5-25 (outer size including the fence; default 9x9).");
            bool hasX = a.Has("x"), hasZ = a.Has("z");
            if (hasX != hasZ) return Invalid("Give both x and z for an exact spot, or leave both out.");
            bool hasSide = !string.IsNullOrEmpty(a.GetString("gate_side"));
            if (!TryParseRot(a.GetString("gate_side"), Rot4.South, out plan.gateSide)) return Invalid("gate_side must be north, east, south or west.");

            plan.fenceDef = DefDatabase<ThingDef>.GetNamedSilentFail("Fence");
            plan.gateDef = DefDatabase<ThingDef>.GetNamedSilentFail("FenceGate");
            plan.markerDef = DefDatabase<ThingDef>.GetNamedSilentFail("PenMarker");
            var missing = new List<string>();
            if (plan.fenceDef == null) missing.Add("Fence");
            if (plan.gateDef == null) missing.Add("FenceGate");
            if (plan.markerDef == null) missing.Add("PenMarker");
            if (missing.Count > 0) return Invalid("Animal pens are unavailable: missing definition(s) " + string.Join(", ", missing) + ". This RimWorld version or active mod set does not provide the vanilla pen buildings.");
            foreach (var d in new[] { plan.fenceDef, plan.gateDef, plan.markerDef })
                if (!BlueprintPlacer.CanPlayerBuild(d, out var why)) return Invalid("Animal pen can't be built yet: " + why);

            ThingDef requested = null;
            if (a.Has("fence_stuff"))
            {
                requested = BlueprintPlacer.FindStuff(a.GetString("fence_stuff"), out var ferr);
                if (requested == null) return NotFound(ferr);
            }
            plan.fenceStuff = BlueprintPlacer.PickStuff(plan.fenceDef, map, requested, out var serr);
            if (plan.fenceDef.MadeFromStuff && plan.fenceStuff == null) return Invalid(serr ?? "No allowed material is available for fences.");
            plan.gateStuff = BlueprintPlacer.PickStuff(plan.gateDef, map, requested, out serr);
            if (plan.gateDef.MadeFromStuff && plan.gateStuff == null) return Invalid(serr ?? "The fence gate can't use that material.");
            plan.markerStuff = BlueprintPlacer.PickStuff(plan.markerDef, map, null, out serr);
            if (plan.markerDef.MadeFromStuff && plan.markerStuff == null) return Invalid(serr ?? "No allowed material is available for the pen marker.");

            if (hasX)
            {
                if (!TryGetInt(a, "x", out int x) || !TryGetInt(a, "z", out int z)) return Invalid("x and z must be numbers.");
                plan.rect = new CellRect(x, z, w, h);
                if (!plan.rect.InBounds(map)) return Invalid("The pen " + RectText(plan.rect) + " does not fit on the map (size " + map.Size.x + " x " + map.Size.z + ").");
                if (!hasSide) plan.gateSide = BestGateSide(map, plan.rect, SiteGrid.ColonyCenter(map));
                var err = PlanAt(plan);
                if (err != null) return err;
            }
            else
            {
                if (!SiteGrid.TryResolveNear(a["near"], map, out var origin, out bool explicitNear, out var nerr)) return NotFound(nerr);
                var shapes = new List<SiteGrid.Shape>();
                for (int i = 0; i < Sides.Length; i++)
                {
                    if (hasSide && Sides[i] != plan.gateSide) continue;
                    var outer = new CellRect(0, 0, w, h);
                    var shape = new SiteGrid.Shape { w = w, h = h, tag = i, allExitsRequired = true, penFence = true };
                    shape.outers.Add(outer);
                    shape.inners.Add(outer.ContractedBy(1));
                    shape.exits.Add(new SiteGrid.Exit { cell = outer.GetCenterCellOnEdge(Sides[i]), outward = Sides[i].FacingCell });
                    shapes.Add(shape);
                }
                var grid = SiteGrid.Build(map, origin, Math.Max(w, h) + (explicitNear ? 38 : 52));
                var tries = new List<SiteGrid.Candidate>();
                if (SiteGrid.Recall(ToolName, a, map, out int mt, out int mx, out int mz))
                {
                    var remembered = shapes.FirstOrDefault(s => s.tag == mt);
                    var again = remembered == null ? null : grid.Evaluate(remembered, mx, mz, origin, 1f);
                    if (again != null) tries.Add(again);
                }
                var found = grid.Search(shapes, origin, explicitNear ? 1.5f : 1f, explicitNear ? 35f : 50f, 40);
                tries.AddRange(found.OrderByDescending(c => c.score + FertilityScore(c.Bounds, map)));
                SiteGrid.Candidate chosen = null;
                ToolResult lastErr = null;
                foreach (var cand in tries)
                {
                    plan.rect = cand.Bounds;
                    plan.gateSide = Sides[cand.shape.tag & 3];
                    var err = PlanAt(plan);
                    if (err != null) { lastErr = lastErr ?? err; continue; }
                    chosen = cand;
                    break;
                }
                if (chosen == null)
                    return NotFound("No free " + w + "x" + h + " pen site found near " + CellText(origin) + (lastErr != null ? " (" + lastErr.Text + ")" : "") +
                                    ". Give x and z, another 'near', or a smaller size.");
                plan.autoPlaced = true;
                SiteGrid.Remember(ToolName, a, map, chosen);
            }

            BlueprintPlacer.Shortages(plan.ToPlace, map, plan.shortages, plan.playerShortages);
            CollectMaterials(plan);
            if (forPreview && plan.autoPlaced)
            {
                try { HighlightService.Add(new GlobalTargetInfo(plan.rect.CenterCell, map), plan.rect.Cells.ToList(), map, 40f); }
                catch (Exception e) { LogOnce("pen highlight", e); }
            }
            return null;
        }

        static ToolResult PlanAt(PenPlan plan)
        {
            plan.shell.Clear();
            plan.markerItem = null;
            plan.markerReused = false;
            plan.reused = 0;
            plan.gate = plan.rect.GetCenterCellOnEdge(plan.gateSide);
            var problems = new List<string>();
            foreach (var c in plan.rect.EdgeCells)
            {
                if (c.InNoBuildEdgeArea(plan.map)) { problems.Add(CellText(c) + " too close to the map edge"); continue; }
                if (c == plan.gate)
                {
                    if (HasExact(c, plan.map, plan.gateDef)) { plan.reused++; continue; }
                    AddChecked(plan, new BlueprintPlacer.Item { def = plan.gateDef, stuff = plan.gateStuff, cell = c, rot = Rot4.North }, problems);
                }
                else
                {
                    if (ReusableBarrier(c, plan, out bool extraGate)) { plan.reused++; continue; }
                    if (extraGate) { problems.Add(CellText(c) + " already has another fence gate"); continue; }
                    AddChecked(plan, new BlueprintPlacer.Item { def = plan.fenceDef, stuff = plan.fenceStuff, cell = c, rot = Rot4.North }, problems);
                }
            }
            if (problems.Count > 0) return Invalid("The pen outline " + RectText(plan.rect) + " is blocked: " + string.Join("; ", problems.Take(5)) + (problems.Count > 5 ? "; …" : "") + ".");

            var interior = plan.rect.ContractedBy(1);
            int passable = 0, total = 0;
            foreach (var c in interior)
            {
                total++;
                if (!c.Fogged(plan.map) && c.Walkable(plan.map)) passable++;
            }
            if (passable < Math.Ceiling(total * 0.8)) return Invalid("The pen inside at " + RectText(interior) + " is not mostly passable ground (" + passable + "/" + total + " cells passable).");

            foreach (var c in interior)
                if (HasExact(c, plan.map, plan.markerDef))
                {
                    plan.marker = c;
                    plan.markerReused = true;
                    plan.reused++;
                    return null;
                }

            string markerWhy = null;
            foreach (var c in interior.OrderBy(c => c.DistanceToSquared(interior.CenterCell)).ThenBy(c => Fertility(c, plan.map)))
            {
                if (c.Fogged(plan.map) || !c.Walkable(plan.map)) continue;
                var item = new BlueprintPlacer.Item { def = plan.markerDef, stuff = plan.markerStuff, cell = c, rot = Rot4.North };
                var rep = BlueprintPlacer.Check(item, plan.map);
                if (rep.Accepted)
                {
                    plan.marker = c;
                    plan.markerItem = item;
                    return null;
                }
                if (markerWhy == null && !string.IsNullOrEmpty(rep.Reason)) markerWhy = Strip(rep.Reason);
            }
            return Invalid("No cell inside the pen can hold the animal pen marker" + (markerWhy == null ? "." : ": " + markerWhy + "."));
        }

        static void AddChecked(PenPlan plan, BlueprintPlacer.Item item, List<string> problems)
        {
            var rep = BlueprintPlacer.Check(item, plan.map);
            if (!rep.Accepted) problems.Add(CellText(item.cell) + ": " + (string.IsNullOrEmpty(rep.Reason) ? "blocked" : Strip(rep.Reason)));
            else plan.shell.Add(item);
        }

        static Rot4 BestGateSide(Map map, CellRect rect, IntVec3 colony)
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

        static float Fertility(IntVec3 c, Map map)
        {
            try { return Math.Max(0f, c.GetTerrain(map)?.fertility ?? 0f); } catch { return 0f; }
        }

        static float FertilityScore(CellRect rect, Map map)
        {
            var inside = rect.ContractedBy(1);
            float sum = 0f;
            int n = 0;
            foreach (var c in inside) { sum += Fertility(c, map); n++; }
            return n == 0 ? 0f : 3f * sum / n; // soft bonus: distance, obstacles and reuse still dominate
        }

        static int Available(Map map, ThingDef def)
        {
            int have = 0;
            try { have = map.resourceCounter.GetCount(def); } catch { }
            try
            {
                int loose = 0;
                foreach (var t in map.listerThings.ThingsOfDef(def))
                    if (t.Spawned && !t.IsForbidden(Faction.OfPlayer) && !t.Position.Fogged(map)) loose += t.stackCount;
                have = Math.Max(have, loose);
            }
            catch { }
            return have;
        }

        static void CollectMaterials(PenPlan plan)
        {
            plan.materials.Clear();
            var needs = new Dictionary<ThingDef, int>();
            foreach (var item in plan.ToPlace)
            {
                List<ThingDefCountClass> cost = null;
                try { cost = item.def.CostListAdjusted(item.stuff, false); } catch { }
                if (cost == null) continue;
                foreach (var c in cost)
                    if (c?.thingDef != null) needs[c.thingDef] = (needs.TryGetValue(c.thingDef, out int old) ? old : 0) + c.count;
            }
            foreach (var kv in needs.OrderBy(k => k.Key.defName))
                plan.materials.Add(new MaterialRow { def = kv.Key, need = kv.Value, available = Available(plan.map, kv.Key) });
        }

        static string MaterialText(PenPlan plan, bool labels = true)
        {
            if (plan.materials.Count == 0) return "none";
            return string.Join(", ", plan.materials.Select(m => labels ? Tx("MaterialNeedAvailable", Label(m.def), m.need, m.available)
                                                                       : m.def.defName + " need " + m.need + ", available " + m.available));
        }

        static string Describe(PenPlan plan)
        {
            var s = Tx("PreviewPen", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), Label(plan.fenceStuff),
                       RotLabel(plan.gateSide), CellText(plan.gate), CellText(plan.marker), MaterialText(plan));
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
            var placed = new List<BlueprintPlacer.Placed>();
            var ours = new HashSet<Thing>();
            foreach (var item in plan.ToPlace)
            {
                var rep = BlueprintPlacer.Check(item, plan.map);
                Thing bp = null;
                var replaced = new List<BlueprintPlacer.Memo>();
                if (rep.Accepted)
                {
                    try { bp = BlueprintPlacer.Place(item, plan.map, replaced, ours); }
                    catch (Exception e) { LogOnce("pen blueprint", e); }
                }
                if (bp == null)
                {
                    if (replaced.Count > 0) placed.Add(BlueprintPlacer.Record(item, plan.map, replaced));
                    BlueprintPlacer.Remove(placed);
                    return ToolResult.Fail("failed", "Placing " + Label(item.def) + " at " + CellText(item.cell) + " failed" +
                                           (rep.Accepted ? "" : ": " + Strip(rep.Reason)) + "; nothing was placed.");
                }
                placed.Add(BlueprintPlacer.Record(item, plan.map, replaced));
                ours.Add(bp);
            }

            var data = JsonValue.NewObject();
            data["rect"] = RectJson(plan.rect);
            data["gate"] = Pos(plan.gate);
            data["marker"] = Pos(plan.marker);
            var mats = JsonValue.NewArray();
            foreach (var m in plan.materials)
                mats.Add(JsonValue.NewObject().Set("def", m.def.defName).Set("need", m.need).Set("available", m.available));
            data["materials"] = mats;
            var result = ToolResult.Success("Planned a " + plan.rect.Width + "x" + plan.rect.Height + " animal pen at " + RectText(plan.rect) +
                                            (plan.autoPlaced ? " (spot chosen automatically)" : "") + "; gate " + CellText(plan.gate) + " on the " + RotName(plan.gateSide) +
                                            " side; pen marker " + CellText(plan.marker) + (plan.markerReused ? " (reused)" : "") + "; " +
                                            placed.Count + " blueprints, " + plan.reused + " existing barrier/marker cells reused. Materials: " + MaterialText(plan, false) + "." +
                                            (plan.shortages.Count > 0 ? " Warning: " + string.Join("; ", plan.shortages) + "." : "") +
                                            " Colonists will build it; no roof is needed.", data);
            result.WithChange(Tx("ChangePen", plan.rect.Width, plan.rect.Height, CellText(new IntVec3(plan.rect.minX, 0, plan.rect.minZ)), placed.Count));
            result.WithUndo(() => BlueprintPlacer.Remove(placed), Tx("UndoBlueprints"));
            return result;
        }
    }
}
