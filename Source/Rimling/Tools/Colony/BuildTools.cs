using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // place_blueprints: put construction blueprints on the map exactly like the Architect menu would.
    [RimlingToolProvider]
    public static class BuildTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "place_blueprints",
                Category = Category,
                Description = "Place construction blueprints (like the Architect menu) that colonists will then build: walls, doors, furniture, production benches, floors... " +
                              "Each item: def (defName or name), optional stuff (material, e.g. WoodLog, Steel, BlocksGranite; default = the allowed material you have most of), " +
                              "x, z and optional rot (north/east/south/west). All items are checked first; if any spot is invalid nothing is placed and the error says why. " +
                              "For rooms use plan_rooms (several rooms as one building) or build_room (a single room); for an animal pen use build_pen instead. Undo removes blueprints that are not built yet.",
                ParametersSchema = Schema.Object()
                    .Prop("items", Schema.Array(Schema.Object()
                        .Prop("def", Schema.String("What to build (defName or name)."), true)
                        .Prop("stuff", Schema.String("Material defName or name (only for things made of a material)."))
                        .Prop("x", Schema.Integer("Cell x."), true)
                        .Prop("z", Schema.Integer("Cell z."), true)
                        .Prop("rot", Schema.Enum("Rotation (default north).", "north", "east", "south", "west"))
                        .Build(), "Blueprints to place (max 80).", 80), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Place(ctx, a)
            });
        }

        sealed class Plan_ { public Map map; public List<BlueprintPlacer.Item> items = new List<BlueprintPlacer.Item>(); public int wipes; public List<string> shortages = new List<string>(); public List<string> playerShortages = new List<string>(); }

        static string ItemLabel(BlueprintPlacer.Item it) => it.stuff != null ? Label(it.def) + " (" + Label(it.stuff) + ")" : Label(it.def);

        static ToolResult Plan(JsonValue a, out Plan_ plan)
        {
            plan = new Plan_();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            if (GodModeBlocks(out var gfail)) return gfail;
            var list = Items(a["items"]);
            if (list.Count == 0) return Invalid("items must list at least one {def, x, z}.");
            if (list.Count > 80) return Invalid("At most 80 blueprints per call.");
            var thingCells = new HashSet<IntVec3>();
            var floorCells = new HashSet<IntVec3>();
            int n = 0;
            foreach (var e in list)
            {
                n++;
                if (!e.IsObject) return Invalid("Item " + n + " must be an object {def, x, z}.");
                var def = BlueprintPlacer.FindBuildable(e.GetString("def"), out var derr);
                if (def == null) return NotFound("Item " + n + ": " + derr);
                if (!BlueprintPlacer.CanPlayerBuild(def, out var why)) return Invalid("Item " + n + ": " + why);
                ThingDef requested = null;
                if (e.Has("stuff") && def.MadeFromStuff)
                {
                    requested = BlueprintPlacer.FindStuff(e.GetString("stuff"), out var serr);
                    if (requested == null) return NotFound("Item " + n + ": " + serr);
                }
                var stuff = BlueprintPlacer.PickStuff(def, map, requested, out var perr);
                if (def.MadeFromStuff && stuff == null) return Invalid("Item " + n + ": " + (perr ?? "no material available for " + Label(def)));
                if (!TryReadCell(e, map, out var cell, out var cerr)) return Invalid("Item " + n + ": " + cerr);
                if (!TryParseRot(e.GetString("rot"), Rot4.North, out var rot)) return Invalid("Item " + n + ": rot must be north, east, south or west.");
                if (def is ThingDef td && !td.rotatable) rot = Rot4.North;
                var it = new BlueprintPlacer.Item { def = def, stuff = stuff, cell = cell, rot = rot };
                if (BlueprintPlacer.IsInstant(def, stuff) && !BlueprintPlacer.IsFreeSpot(def, stuff)) return Invalid("Item " + n + ": " + Label(def) + " would appear instantly (no build work), which this tool doesn't do.");
                var rep = BlueprintPlacer.Check(it, map);
                if (!rep.Accepted) return Invalid("Item " + n + " (" + Label(def) + " at " + CellText(cell) + "): " + (string.IsNullOrEmpty(rep.Reason) ? "can't be placed there" : Strip(rep.Reason)) + ".");
                var set = def is TerrainDef ? floorCells : thingCells;
                foreach (var c in it.Rect)
                {
                    if (!set.Add(c)) return Invalid("Item " + n + " (" + Label(def) + ") overlaps another item of this request at " + CellText(c) + ".");
                }
                it.wipes = BlueprintPlacer.CountWipes(it, map);
                plan.wipes += it.wipes;
                plan.items.Add(it);
            }
            BlueprintPlacer.Shortages(plan.items, map, plan.shortages, plan.playerShortages);
            return null;
        }

        static string Describe(Plan_ plan)
        {
            var labels = plan.items.GroupBy(ItemLabel).Select(g => g.Count() > 1 ? g.Count() + "x " + g.Key : g.Key).ToList();
            var s = Tx("PreviewBlueprints", plan.items.Count, JoinLimited(labels, 5));
            if (plan.wipes > 0) s += " " + Tx("PreviewReplaces", plan.wipes);
            if (plan.playerShortages.Count > 0) s += " " + string.Join(" ", plan.playerShortages);
            return s;
        }

        static ToolResult Place(ToolContext ctx, JsonValue a)
        {
            var err = Plan(a, out var plan);
            if (err != null) return err;
            var capacity = WorkCapacity.Check(ctx, plan.map, plan.items);
            if (capacity != null) return capacity;
            var map = plan.map;
            var placed = new List<BlueprintPlacer.Placed>();
            var ours = new HashSet<Thing>();
            var ids = JsonValue.NewArray();
            foreach (var it in plan.items)
            {
                var rep = BlueprintPlacer.Check(it, map);
                Thing bp = null;
                var replaced = new List<BlueprintPlacer.Memo>();
                if (rep.Accepted)
                {
                    try { bp = BlueprintPlacer.Place(it, map, replaced, ours); }
                    catch (Exception e) { LogOnce("place blueprint", e); }
                }
                if (bp == null)
                {
                    if (replaced.Count > 0) placed.Add(BlueprintPlacer.Record(it, map, replaced));   // plans this attempt already replaced come back too
                    BlueprintPlacer.Remove(placed);
                    return ToolResult.Fail("failed", "Placing " + Label(it.def) + " at " + CellText(it.cell) + " failed" + (rep.Accepted ? "" : ": " + Strip(rep.Reason)) + "; nothing was placed.");
                }
                placed.Add(BlueprintPlacer.Record(it, map, replaced));
                ours.Add(bp);
                ids.Add(JsonValue.NewObject().Set("id", bp.thingIDNumber).Set("def", it.def.defName).Set("pos", Pos(it.cell)));
            }
            var r = ToolResult.Success("Placed " + placed.Count + " blueprint(s): " + string.Join(", ", plan.items.GroupBy(ItemLabel).Select(g => g.Count() + "x " + g.Key)) + "." +
                                       (plan.wipes > 0 ? " Replaced " + plan.wipes + " existing plan(s)/thing(s)." : "") +
                                       (plan.shortages.Count > 0 ? " Warning: " + string.Join("; ", plan.shortages) + "." : "") +
                                       " Colonists with Construction enabled will build them.");
            r.Data = JsonValue.NewObject().Set("blueprints", ids);
            if (plan.items.Count <= 5) foreach (var it in plan.items) r.WithChange(Tx("ChangeBlueprint", ItemLabel(it), CellText(it.cell)));
            else r.WithChange(Tx("ChangeBlueprints", plan.items.Count));
            r.WithUndo(() => BlueprintPlacer.Remove(placed), Tx("UndoBlueprints"));
            return r;
        }
    }
}
