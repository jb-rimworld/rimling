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
    // create_zone (stockpile / growing) and set_home_area. Zones are built directly through the ZoneManager
    // (the zone designator would change the player's selection), with the designators' cell rules.
    [RimlingToolProvider]
    public static class ZoneTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "create_zone",
                Category = Category,
                Description = "Create a stockpile or growing zone in a rectangle on the current map. Only valid free cells are used (no walls, no other zone; growing needs " +
                              "fertile soil); separate patches become separate zones. Stockpile: optional priority and allow_categories (thing category defNames or names " +
                              "like Foods, Meals, Medicine, Weapons, Apparel, ResourcesRaw, Manufactured, Textiles, StoneBlocks, Corpses, Chunks; omit = allow everything). " +
                              "Growing: plant = what to sow (defName or name, e.g. Plant_Rice or rice; default potatoes).",
                ParametersSchema = Schema.Object()
                    .Prop("type", Schema.Enum("Zone type.", "stockpile", "growing"), true)
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."), true)
                    .Prop("plant", Schema.String("growing: plant to sow."))
                    .Prop("priority", Schema.Enum("stockpile: storage priority (default normal).", "low", "normal", "preferred", "important", "critical"))
                    .Prop("allow_categories", Schema.Array(Schema.String("Thing category defName or name."), "stockpile: only store these categories.", 30))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanZone(a, out var plan); return PreviewOrProblem(err, () => DescribeZone(plan)); },
                Execute = (ctx, a) => CreateZone(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_home_area",
                Category = Category,
                Description = "Add cells to (add=true) or remove them from (add=false) the home area. Colonists only fight fires, clean and repair inside the home area.",
                ParametersSchema = Schema.Object()
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."), true)
                    .Prop("add", Schema.Boolean("true = add to home area (default), false = remove."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanHome(a, out var plan); return PreviewOrProblem(err, () => Tx(plan.add ? "PreviewHomeAdd" : "PreviewHomeRemove", plan.cells.Count)); },
                Execute = (ctx, a) => SetHome(a)
            });
        }

        // ============================ create_zone ============================
        sealed class ZonePlan
        {
            public bool growing;
            public Map map;
            public CellRect rect;
            public List<List<IntVec3>> patches = new List<List<IntVec3>>();
            public ThingDef plant;
            public StoragePriority? priority;
            public List<ThingCategoryDef> categories;
            public int skippedCells;
            public int CellCount => patches.Sum(p => p.Count);
        }

        static float MinGrowFertility()
        {
            float num = ModsConfig.BiotechActive ? 0.5f : ThingDefOf.Plant_Potato.plant.fertilityMin;
            try
            {
                if (ModsConfig.IdeologyActive && ThingDefOf.Plant_Nutrifungus != null && BuildCopyCommandUtility.FindAllowedDesignator(TerrainDefOf.FungalGravel) != null)
                    num = Mathf.Min(num, ThingDefOf.Plant_Nutrifungus.plant.fertilityMin);
            }
            catch { }
            return num;
        }

        static ToolResult PlanZone(JsonValue a, out ZonePlan plan)
        {
            plan = new ZonePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            string type = a.GetString("type")?.Trim().ToLowerInvariant();
            if (type == "grow" || type == "farm" || type == "field") type = "growing";
            if (type == "storage") type = "stockpile";
            if (type != "stockpile" && type != "growing") return Invalid("type must be stockpile or growing.");
            plan.growing = type == "growing";
            if (!TryReadRectArg(a, map, out plan.rect, out var rerr)) return Invalid(rerr);
            if (plan.rect.Area > 10000) return Invalid("That rectangle is huge (" + plan.rect.Area + " cells); keep zones below 10000 cells.");

            float minFert = 0f;
            if (plan.growing)
            {
                if (a.Has("plant"))
                {
                    plan.plant = Refs.FindDef<ThingDef>(a.GetString("plant"), d => d.plant != null && d.plant.Sowable, out var perr, "plant");
                    if (plan.plant == null) return NotFound(perr);
                    if (!plan.plant.plant.sowTags.Contains("Ground")) return Invalid(Label(plan.plant) + " can't be sown in a growing zone (it needs a hydroponics basin or similar).");
                    if (!Command_SetPlantToGrow.IsPlantAvailable(plan.plant, map)) return Invalid(Label(plan.plant) + " can't be planted yet (research, darkness or wild-only).");
                }
                minFert = Math.Max(MinGrowFertility(), plan.plant?.plant.fertilityMin ?? 0f);
                if (a.Has("priority") || a.Has("allow_categories")) return Invalid("priority and allow_categories are for stockpiles only.");
            }
            else
            {
                if (a.Has("plant")) return Invalid("plant is only for growing zones.");
                if (a.Has("priority"))
                {
                    switch (a.GetString("priority").Trim().ToLowerInvariant())
                    {
                        case "low": plan.priority = StoragePriority.Low; break;
                        case "normal": plan.priority = StoragePriority.Normal; break;
                        case "preferred": plan.priority = StoragePriority.Preferred; break;
                        case "important": plan.priority = StoragePriority.Important; break;
                        case "critical": plan.priority = StoragePriority.Critical; break;
                        default: return Invalid("priority must be low, normal, preferred, important or critical.");
                    }
                }
                var cats = Items(a["allow_categories"]);
                if (cats.Count > 0)
                {
                    plan.categories = new List<ThingCategoryDef>();
                    foreach (var c in cats)
                    {
                        var cd = Refs.FindDef<ThingCategoryDef>(c.AsString(), null, out var cerr, "thing category");
                        if (cd == null) return NotFound(cerr);
                        plan.categories.Add(cd);
                    }
                }
            }

            // valid cells: same rules as the zone designators
            var valid = new HashSet<IntVec3>();
            foreach (var c in plan.rect)
            {
#if RW15_OR_NEWER
                bool ok = Designator_ZoneAdd.IsZoneableCell(c, map).Accepted && map.zoneManager.ZoneAt(c) == null;
#else
                bool ok = GameCompat.IsZoneableCell(c, map).Accepted && map.zoneManager.ZoneAt(c) == null;
#endif
                if (ok && !plan.growing && c.GetTerrain(map).passability == Traversability.Impassable) ok = false;
                if (ok && plan.growing && c.GetFertility(map) < minFert) ok = false;
                if (ok) valid.Add(c); else plan.skippedCells++;
            }
            if (valid.Count == 0)
                return Invalid("No usable cells in " + RectText(plan.rect) + (plan.growing ? " (needs fertile, unzoned, explored ground without buildings)" : " (needs unzoned, explored, walkable cells without walls)") + ".");

            // split into 4-connected patches (a zone must be contiguous)
            var todo = new HashSet<IntVec3>(valid);
            while (todo.Count > 0 && plan.patches.Count < 12)
            {
                var start = todo.First();
                var patch = new List<IntVec3>();
                var queue = new Queue<IntVec3>();
                queue.Enqueue(start); todo.Remove(start);
                while (queue.Count > 0)
                {
                    var c = queue.Dequeue();
                    patch.Add(c);
                    for (int i = 0; i < 4; i++)
                    {
                        var n = c + GenAdj.CardinalDirections[i];
                        if (todo.Remove(n)) queue.Enqueue(n);
                    }
                }
                plan.patches.Add(patch);
            }
            plan.skippedCells += todo.Count;
            plan.patches = plan.patches.OrderByDescending(p => p.Count).ToList();
            return null;
        }

        static string DescribeZone(ZonePlan plan)
        {
            string where = RectText(plan.rect);
            if (plan.growing)
                return Tx("PreviewGrowing", plan.CellCount, where, plan.plant != null ? Label(plan.plant) : Label(ThingDefOf.Plant_Potato));
            return Tx("PreviewStockpile", plan.CellCount, where);
        }

        static ToolResult CreateZone(ToolContext ctx, JsonValue a)
        {
            var err = PlanZone(a, out var plan);
            if (err != null) return err;
            if (plan.growing)
            {
                var capacity = WorkCapacity.CheckGrowing(ctx, plan.map, plan.patches.Sum(x => x.Count));
                if (capacity != null) return capacity;
            }
            var map = plan.map;
            var zm = map.zoneManager;
            var created = new List<Zone>();
            try
            {
                foreach (var patch in plan.patches)
                {
                    Zone zone = plan.growing ? (Zone)new Zone_Growing(zm) : new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, zm);
                    zm.RegisterZone(zone);
                    created.Add(zone);
                    foreach (var c in patch)
                        if (zm.ZoneAt(c) == null) zone.AddCell(c);
                    if (zone is Zone_Stockpile sp)
                    {
                        if (plan.categories != null)
                        {
                            sp.settings.filter.SetDisallowAll();
                            foreach (var cat in plan.categories) sp.settings.filter.SetAllow(cat, true);
                        }
                        if (plan.priority.HasValue) sp.settings.Priority = plan.priority.Value;
                        try { sp.slotGroup.RemoveHaulDesignationOnStoredThings(); } catch (Exception e) { LogOnce("stockpile haul designations", e); }
                    }
                    else if (zone is Zone_Growing gz && plan.plant != null)
                    {
                        if (!PlantUtility.CanSowOnGrower(plan.plant, gz))
                        {
                            foreach (var z in created) if (zm.AllZones.Contains(z)) z.Delete(false);
                            return Invalid(Label(plan.plant) + " can't be sown here (polluted or unsuitable ground).");
                        }
                        gz.SetPlantDefToGrow(plan.plant);
                    }
                }
            }
            catch (Exception e)
            {
                foreach (var z in created) { try { if (zm.AllZones.Contains(z)) z.Delete(false); } catch { } }
                LogOnce("create zone", e);
                return ToolResult.Fail("failed", "Creating the zone failed: " + e.Message);
            }
            created = created.Where(z => zm.AllZones.Contains(z)).ToList();
            if (created.Count == 0) return ToolResult.Fail("failed", "No zone could be created there.");

            var r = ToolResult.Success("Created " + string.Join(", ", created.Select(z => "'" + z.label + "' (" + z.CellCount + " cells)")) + " in " + RectText(plan.rect) + "." +
                                       (plan.skippedCells > 0 ? " " + plan.skippedCells + " cells were skipped (walls, other zones, unexplored" + (plan.growing ? ", infertile" : "") + ")." : "") +
                                       (plan.growing ? " Sowing: " + Label(plan.plant ?? ThingDefOf.Plant_Potato) + "." : ""));
            foreach (var z in created) r.WithChange(Tx("ChangeZoneCreated", z.label, z.CellCount));
            try
            {
                if (plan.growing && plan.plant != null && plan.plant.plant.interferesWithRoof && created.Any(z => z.Cells.Any(c => c.Roofed(map))))
                    r.Text += " Warning: some cells are roofed and this plant needs open sky.";
            }
            catch { }
            var zones = created.ToList();
            r.WithUndo(() =>
            {
                foreach (var z in zones)
                {
                    try { if (z.zoneManager != null && z.zoneManager.AllZones.Contains(z)) z.Delete(false); }
                    catch (Exception e) { LogOnce("undo zone", e); }
                }
            }, Tx("UndoZone"));
            return r;
        }

        // ============================ home area ============================
        sealed class HomePlan { public bool add; public Area area; public List<IntVec3> cells = new List<IntVec3>(); }

        static ToolResult PlanHome(JsonValue a, out HomePlan plan)
        {
            plan = new HomePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.add = a.GetBool("add", true);
            plan.area = map.areaManager.Home;
            if (plan.area == null) return ToolResult.Fail("unavailable", "This map has no home area.");
            if (!TryReadRectArg(a, map, out var rect, out var rerr)) return Invalid(rerr);
            foreach (var c in rect)
                if (plan.area[c] != plan.add) plan.cells.Add(c);
            if (plan.cells.Count == 0) return Invalid("Every cell in " + RectText(rect) + " is already " + (plan.add ? "in" : "outside") + " the home area.");
            return null;
        }

        static ToolResult SetHome(JsonValue a)
        {
            var err = PlanHome(a, out var plan);
            if (err != null) return err;
            var area = plan.area;
            var cells = plan.cells;
            bool value = plan.add;
            foreach (var c in cells) area[c] = value;
            var r = ToolResult.Success((value ? "Added " : "Removed ") + cells.Count + " cells " + (value ? "to" : "from") + " the home area.");
            r.WithChange(Tx(value ? "ChangeHomeAdd" : "ChangeHomeRemove", cells.Count));
            r.WithUndo(() =>
            {
                if (area.areaManager == null || !area.areaManager.AllAreas.Contains(area)) return;
                foreach (var c in cells) if (c.InBounds(area.Map)) area[c] = !value;
            }, Tx("UndoRestore"));
            return r;
        }
    }
}
