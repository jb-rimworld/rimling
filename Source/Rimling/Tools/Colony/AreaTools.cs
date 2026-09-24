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
    // list_areas, manage_area, set_play_settings: the game's Areas menu (allowed areas, the home area, and the
    // roof/snow/pollution auxiliary areas AreaManager keeps per map) plus the harmless Find.PlaySettings toggles.
    // These are tools, not automation: Rimling decides if/when to use them.
    [RimlingToolProvider]
    public static class AreaTools
    {
        static readonly string[] Actions = { "create", "rename", "delete", "set", "add", "remove", "clear" };
        static readonly string[] Kinds = { "allowed", "home", "build_roof", "no_roof", "snow_clear", "pollution_clear" };

        // key (matches the PlaySettings field name), translation key for its player-facing label, English hint for the model.
        static readonly (string key, string labelKey, string hint, Func<PlaySettings, bool> get, Action<PlaySettings, bool> set)[] SettingsWhitelist =
        {
            ("autoHomeArea", "PS_autoHomeArea", "Automatically grow the home area outward whenever you build (off lets you curate it yourself).",
                p => p.autoHomeArea, (p, v) => p.autoHomeArea = v),
            ("autoRebuild", "PS_autoRebuild", "Automatically queue rebuilding of destroyed player structures.",
                p => p.autoRebuild, (p, v) => p.autoRebuild = v),
            ("useWorkPriorities", "PS_useWorkPriorities", "Numbered manual work priorities instead of simple on/off checkboxes on the Work tab.",
                p => p.useWorkPriorities, (p, v) => p.useWorkPriorities = v),
            ("showZones", "PS_showZones", "Show zone overlays on the map.", p => p.showZones, (p, v) => p.showZones = v),
            ("showRoofOverlay", "PS_showRoofOverlay", "Show the roofed/unroofed overlay.", p => p.showRoofOverlay, (p, v) => p.showRoofOverlay = v),
            ("showBeauty", "PS_showBeauty", "Show the beauty overlay.", p => p.showBeauty, (p, v) => p.showBeauty = v),
            ("showColonistBar", "PS_showColonistBar", "Show the colonist bar at the top of the screen.", p => p.showColonistBar, (p, v) => p.showColonistBar = v),
            ("showTemperatureOverlay", "PS_showTemperatureOverlay", "Show the temperature overlay.", p => p.showTemperatureOverlay, (p, v) => p.showTemperatureOverlay = v),
            ("showFertilityOverlay", "PS_showFertilityOverlay", "Show the soil fertility overlay.", p => p.showFertilityOverlay, (p, v) => p.showFertilityOverlay = v),
            ("showRoomStats", "PS_showRoomStats", "Show room role/stat labels.", p => p.showRoomStats, (p, v) => p.showRoomStats = v),
            ("showPollutionOverlay", "PS_showPollutionOverlay", "Show the pollution overlay.", p => p.showPollutionOverlay, (p, v) => p.showPollutionOverlay = v),
#if RW16
            ("showVacuumOverlay", "PS_showVacuumOverlay", "Show the vacuum overlay (space maps).", p => p.showVacuumOverlay, (p, v) => p.showVacuumOverlay = v),
#endif
            ("showLearningHelper", "PS_showLearningHelper", "Show the learning helper tips.", p => p.showLearningHelper, (p, v) => p.showLearningHelper = v),
            ("lockNorthUp", "PS_lockNorthUp", "Lock the map so north is always up (disables camera rotation).", p => p.lockNorthUp, (p, v) => p.lockNorthUp = v),
            ("showTerrainAffordanceOverlay", "PS_showTerrainAffordanceOverlay", "Show the terrain affordance overlay.",
                p => p.showTerrainAffordanceOverlay, (p, v) => p.showTerrainAffordanceOverlay = v),
        };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "list_areas",
                Category = ReadCategory,
                Description = "All areas on the current map: allowed areas (name, cell count, bounding box, which colonists/animals are restricted to them), " +
                              "the home area (what colonists clean/repair/firefight in, what auto-rebuild covers), and the built-in build-roof, no-roof, " +
                              "snow/sand-clear and pollution-clear areas the game maintains. Also returns the current play settings (see set_play_settings). " +
                              "Use it before manage_area to see what already exists.",
                ParametersSchema = Schema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => ListAreas()
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "manage_area",
                Category = Category,
                Description =
                    "Create, rename, delete, or edit the cells of an area on the current map, like the game's Areas menu. kind (default allowed): " +
                    "allowed = a player-made area pawns can be restricted to (see set_allowed_area); home = the home area (cleaning/repair/firefighting, " +
                    "auto-rebuild); build_roof/no_roof/snow_clear/pollution_clear = the built-in areas the game already maintains on every map (they always " +
                    "exist and can't be created or deleted). action: create (new allowed area; area = its name; fails politely if the map's allowed-area " +
                    "limit is reached) - can optionally take a shape (below) to fill it immediately; rename (area = current name, new_name = new name; " +
                    "allowed areas only); delete (area = name; allowed areas only - the built-in areas can't be deleted; undo recreates it with the same " +
                    "name, colour and cells where feasible); set (replace the area's cells with exactly the given shape); add/remove (add or remove cells " +
                    "from the current shape); clear (empty the area, no shape needed). set/add/remove need a shape; for kind=allowed give area = the " +
                    "area's name, for the built-in kinds area is not needed. " +
                    "Shape (for set/add/remove, and optionally create), combinable and clipped to the map (unexplored/fogged cells are skipped): " +
                    "rects = a list of rectangles; around = \"colony\" (bounding box of every player building, + margin, default 8), \"home\" (copies the " +
                    "home area's current cells), \"structures\" (every player building's own footprint, + margin, default 1), \"mining\" (cells currently " +
                    "designated for mining, + margin, default 3), \"thing:<id>\" or \"point:x,z\" (needs radius). All undoable. " +
                    "Suggestions from experienced play (you decide if/when to use them, not a rule): a generous 'Work' allowed area around the base " +
                    "(around=colony), not the whole map, keeps pawns from wandering off on their own - widen it when you designate mining or cutting " +
                    "further out. An 'Inside'/'Walls' allowed area just inside the defensive perimeter is handy to confine non-fighters during a raid. " +
                    "A 'Safe'/'Raid' allowed area (a panic room) helps during raids and toxic fallout. The home area should cover your structures (for " +
                    "repair and firefighting) and whatever should actually be cleaned - not the entire map, or cleaning jobs never end. Put the " +
                    "snow_clear area on the paths you want kept walkable.",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("What to do.", Actions), true)
                    .Prop("area", Schema.String("Allowed-area name: for create the new area's name; for rename/delete and for set/add/remove/clear on kind=allowed, the existing area's name."))
                    .Prop("kind", Schema.Enum("Which kind of area (default allowed).", Kinds))
                    .Prop("new_name", Schema.String("rename only: the new name."))
                    .Prop("rects", Schema.Array(Schema.Rect("A rectangle to add/remove/set (inclusive corners)."), "Rectangles for set/add/remove (and optionally create).", 20))
                    .Prop("around", Schema.String("Shape for set/add/remove (and optionally create): \"colony\", \"home\", \"structures\", \"mining\", \"thing:<id>\" or \"point:x,z\". Combinable with rects."))
                    .Prop("radius", Schema.Integer("Cell radius, required for around=\"thing:<id>\" or \"point:x,z\".", 1, 60))
                    .Prop("margin", Schema.Integer("Override the default margin/buffer for around=colony (8), structures (1) or mining (3). Ignored for home/thing/point.", 0, 60))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanArea(a, out var plan); return PreviewOrProblem(err, () => DescribeArea(plan)); },
                Execute = (ctx, a) => ExecuteArea(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_play_settings",
                Category = Category,
                Description =
                    "Toggle global play settings (the small icon buttons above the map/world view), not tied to any specific pawn or item: autoHomeArea " +
                    "(grow the home area automatically when you build), autoRebuild (rebuild destroyed player structures automatically), " +
                    "useWorkPriorities (numbered manual work priorities), plus harmless view-only overlays (showZones, showRoofOverlay, showBeauty, " +
                    "showColonistBar, showTemperatureOverlay, showFertilityOverlay, showRoomStats, showPollutionOverlay, showVacuumOverlay, " +
                    "showLearningHelper, lockNorthUp, showTerrainAffordanceOverlay). settings is an object of {key: true/false, ...}; give only the " +
                    "ones to change. Unknown keys fail with the list of allowed ones. Undoable. " +
                    "Suggestion (you decide, not a rule): experienced players often turn autoHomeArea off and set the home area manually with " +
                    "manage_area so it covers structures and cleaning areas instead of auto-following every new build outward; autoRebuild is usually left on.",
                ParametersSchema = Schema.Object()
                    .Prop("settings", SettingsSchema(), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.PreGame | ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanSettings(a, out var plan); return PreviewOrProblem(err, () => DescribeSettings(plan)); },
                Execute = (ctx, a) => ExecuteSettings(a)
            });
        }

        // ============================ list_areas ============================
        static JsonValue AreaJson(Map map, Area area, string kind)
        {
            var o = JsonValue.NewObject().Set("name", Strip(area.Label)).Set("kind", kind).Set("cells", area.TrueCount);
            if (area.TrueCount > 0)
            {
                CellRect bbox = CellRect.SingleCell(area.ActiveCells.First());
                foreach (var c in area.ActiveCells) bbox = bbox.Encapsulate(CellRect.SingleCell(c));
                o["bbox"] = RectJson(bbox);
            }
            if (kind == "allowed" || kind == "home")
            {
                var names = new List<string>();
                foreach (var p in map.mapPawns.AllPawns)
                {
                    if (p == null || p.Faction != Faction.OfPlayer || p.playerSettings == null || !p.playerSettings.SupportsAllowedAreas) continue;
#if RW15_OR_NEWER
                    if (p.playerSettings.AreaRestrictionInPawnCurrentMap == area) names.Add(Label(p));
#else
                    if (p.playerSettings.AreaRestriction == area) names.Add(Label(p));
#endif
                }
                if (names.Count > 0) o["assignedTo"] = StrArray(names);
            }
            return o;
        }

        static ToolResult ListAreas()
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var mgr = map.areaManager;
            var arr = JsonValue.NewArray();
            var allowedAreas = mgr.AllAreas.OfType<Area_Allowed>().OrderBy(x => Strip(x.Label)).ToList();
            foreach (var a in allowedAreas) arr.Add(AreaJson(map, a, "allowed"));
            if (mgr.Home != null) arr.Add(AreaJson(map, mgr.Home, "home"));
            if (mgr.BuildRoof != null) arr.Add(AreaJson(map, mgr.BuildRoof, "build_roof"));
            if (mgr.NoRoof != null) arr.Add(AreaJson(map, mgr.NoRoof, "no_roof"));
            if (GameCompat.SnowClearArea(mgr) != null) arr.Add(AreaJson(map, GameCompat.SnowClearArea(mgr), "snow_clear"));
            if (mgr.PollutionClear != null) arr.Add(AreaJson(map, mgr.PollutionClear, "pollution_clear"));

            var settingsJson = JsonValue.NewObject();
            var ps = Find.PlaySettings;
            if (ps != null) foreach (var s in SettingsWhitelist) settingsJson.Set(s.key, s.get(ps));

            var data = JsonValue.NewObject();
            data["areas"] = arr;
            data["playSettings"] = settingsJson;
            return ToolResult.Success(allowedAreas.Count + " allowed area(s), plus home/build-roof/no-roof/snow-clear/pollution-clear.", data);
        }

        // ============================ manage_area ============================
        sealed class AreaPlan
        {
            public string action;
            public string kind = "allowed";
            public Map map;
            public Area area;             // resolved existing area (rename/delete/set/add/remove/clear)
            public Area_Allowed allowed;  // non-null only when kind == allowed
            public string newAreaName;    // create: requested name; rename: requested new name
            public string oldLabel;
            public HashSet<IntVec3> shapeCells = new HashSet<IntVec3>();
            public int skipped;
        }

        static string NormalizeKind(string k)
        {
            k = (k ?? "allowed").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
            if (string.IsNullOrEmpty(k)) k = "allowed";
            if (k == "buildroof") k = "build_roof";
            if (k == "noroof") k = "no_roof";
            if (k == "snowclear" || k == "snow" || k == "snoworsandclear" || k == "snow_or_sand_clear") k = "snow_clear";
            if (k == "pollutionclear" || k == "pollution") k = "pollution_clear";
            return k;
        }

        static Area FixedArea(Map map, string kind)
        {
            switch (kind)
            {
                case "home": return map.areaManager.Home;
                case "build_roof": return map.areaManager.BuildRoof;
                case "no_roof": return map.areaManager.NoRoof;
                case "snow_clear": return GameCompat.SnowClearArea(map.areaManager);
                case "pollution_clear": return map.areaManager.PollutionClear;
                default: return null;
            }
        }

        static ToolResult FindAllowed(Map map, string q, out Area_Allowed found)
        {
            found = null;
            var all = map.areaManager.AllAreas.OfType<Area_Allowed>().ToList();
            if (string.IsNullOrEmpty(q)) return Invalid("area (the allowed area's name) is required.");
            q = q.Trim();
            found = all.FirstOrDefault(x => string.Equals(Strip(x.Label), q, StringComparison.OrdinalIgnoreCase));
            if (found != null) return null;
            var partial = all.Where(x => x.Label != null && x.Label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) { found = partial[0]; return null; }
            if (partial.Count > 1) return Invalid("Several allowed areas match '" + q + "': " + string.Join(", ", partial.Select(x => Strip(x.Label))) + ".");
            return NotFound("No allowed area called '" + q + "'. Areas on this map: " + (all.Count == 0 ? "none" : string.Join(", ", all.Select(x => Strip(x.Label)))) + ".");
        }

        static bool AddCell(HashSet<IntVec3> set, IntVec3 c, Map map, ref int skipped)
        {
            if (!c.InBounds(map) || c.Fogged(map)) { skipped++; return false; }
            set.Add(c);
            return true;
        }

        // Reads rects/around into cells (combinable). Returns an error ToolResult, or null on success (cells may still be empty).
        static ToolResult BuildShape(JsonValue a, Map map, HashSet<IntVec3> cells, ref int skipped)
        {
            foreach (var item in Items(a["rects"]))
            {
                if (!TryReadRect(item, map, out var rect, out var rerr)) return Invalid(rerr);
                foreach (var c in rect) AddCell(cells, c, map, ref skipped);
            }
            if (a.Has("around"))
            {
                string around = a.GetString("around")?.Trim();
                if (string.IsNullOrEmpty(around)) return Invalid("around must not be empty.");
                string al = around.ToLowerInvariant();
                if (al == "colony" || al == "base")
                {
                    int margin = Math.Max(0, a.GetInt("margin", 8));
                    var buildings = map.listerBuildings.allBuildingsColonist.Where(b => b != null && b.Spawned).ToList();
                    if (buildings.Count == 0) return Invalid("around=colony needs at least one player building on the map to build a bounding box from.");
                    CellRect bbox = GenAdj.OccupiedRect(buildings[0]);
                    for (int i = 1; i < buildings.Count; i++) bbox = bbox.Encapsulate(GenAdj.OccupiedRect(buildings[i]));
                    bbox = bbox.ExpandedBy(margin).ClipInsideMap(map);
                    foreach (var c in bbox) AddCell(cells, c, map, ref skipped);
                }
                else if (al == "home")
                {
                    foreach (var c in map.areaManager.Home.ActiveCells.ToList()) AddCell(cells, c, map, ref skipped);
                }
                else if (al == "structures")
                {
                    int margin = Math.Max(0, a.GetInt("margin", 1));
                    var buildings = map.listerBuildings.allBuildingsColonist.Where(b => b != null && b.Spawned).ToList();
                    if (buildings.Count == 0) return Invalid("around=structures needs at least one player building on the map.");
                    foreach (var b in buildings)
                    {
                        var rect = GenAdj.OccupiedRect(b).ExpandedBy(margin).ClipInsideMap(map);
                        foreach (var c in rect) AddCell(cells, c, map, ref skipped);
                    }
                }
                else if (al == "mining")
                {
                    int margin = Math.Max(0, a.GetInt("margin", 3));
                    var seeds = new HashSet<IntVec3>();
                    #if RW15_OR_NEWER
                    foreach (var def in new[] { DesignationDefOf.Mine, DesignationDefOf.MineVein })
#else
                    foreach (var def in new[] { DesignationDefOf.Mine })
#endif
                        foreach (var d in map.designationManager.SpawnedDesignationsOfDef(def).Take(500))
                            if (d != null && d.target.Cell.IsValid) seeds.Add(d.target.Cell);
                    if (seeds.Count == 0) return Invalid("around=mining needs at least one cell currently designated for mining.");
                    foreach (var s in seeds)
                        foreach (var c in GenRadial.RadialCellsAround(s, margin, true)) AddCell(cells, c, map, ref skipped);
                }
                else if (al.StartsWith("thing:", StringComparison.Ordinal) || al.StartsWith("point:", StringComparison.Ordinal))
                {
                    IntVec3 center;
                    if (al.StartsWith("thing:", StringComparison.Ordinal))
                    {
                        string idPart = around.Substring(around.IndexOf(':') + 1).Trim();
                        var refs = new Refs(map);
                        if (!refs.TryThing(JsonValue.Of(idPart), out var thing, out var terr)) return NotFound(terr);
                        center = thing.Position;
                    }
                    else
                    {
                        string coords = around.Substring(around.IndexOf(':') + 1).Trim();
                        var parts = coords.Split(',');
                        if (parts.Length != 2 || !int.TryParse(parts[0].Trim(), out int px) || !int.TryParse(parts[1].Trim(), out int pz))
                            return Invalid("around=\"point:x,z\" needs two numbers, e.g. \"point:120,95\".");
                        center = new IntVec3(px, 0, pz);
                        if (!center.InBounds(map)) return Invalid("point " + CellText(center) + " is outside the map.");
                    }
                    if (!a.Has("radius")) return Invalid("radius is required for around=\"thing:<id>\" or \"point:x,z\".");
                    int radius = Math.Max(1, a.GetInt("radius", 5));
                    foreach (var c in GenRadial.RadialCellsAround(center, radius, true)) AddCell(cells, c, map, ref skipped);
                }
                else return Invalid("around must be \"colony\", \"home\", \"structures\", \"mining\", \"thing:<id>\" or \"point:x,z\".");
            }
            return null;
        }

        static ToolResult PlanArea(JsonValue a, out AreaPlan plan)
        {
            plan = new AreaPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            plan.action = a.GetString("action")?.Trim().ToLowerInvariant();
            if (!Actions.Contains(plan.action)) return Invalid("action must be one of: " + string.Join(", ", Actions) + ".");
            plan.kind = NormalizeKind(a.GetString("kind"));
            if (!Kinds.Contains(plan.kind)) return Invalid("kind must be one of: " + string.Join(", ", Kinds) + ".");

            if (plan.action == "create")
            {
                if (plan.kind != "allowed")
                    return Invalid("Only kind=allowed areas can be created; the '" + plan.kind + "' area already exists on every map (use action=set/add/remove/clear on it).");
                plan.newAreaName = Str(a["area"]);
                if (string.IsNullOrEmpty(plan.newAreaName)) return Invalid("area (the new area's name) is required for create.");
                string wantName = plan.newAreaName;
                var dupe = map.areaManager.AllAreas.OfType<Area_Allowed>().FirstOrDefault(x => string.Equals(Strip(x.Label), wantName, StringComparison.OrdinalIgnoreCase));
                if (dupe != null) return Invalid("An allowed area called '" + plan.newAreaName + "' already exists. Use action=set/add on it, or pick a different name.");
                if (!map.areaManager.CanMakeNewAllowed())
                    return ToolResult.Fail("limit_reached", "This map already has the maximum number of allowed areas. Delete one first (action=delete) or reuse an existing one.");
                if (a.Has("rects") || a.Has("around"))
                {
                    var serr = BuildShape(a, map, plan.shapeCells, ref plan.skipped);
                    if (serr != null) return serr;
                }
                return null;
            }

            if (plan.action == "rename")
            {
                if (plan.kind != "allowed") return Invalid("Only allowed areas can be renamed (the built-in areas keep their name).");
                var err = FindAllowed(map, Str(a["area"]), out plan.allowed);
                if (err != null) return err;
                plan.area = plan.allowed;
                plan.oldLabel = Strip(plan.allowed.Label);
                plan.newAreaName = Str(a["new_name"]);
                if (string.IsNullOrEmpty(plan.newAreaName)) return Invalid("new_name is required for rename.");
                if (string.Equals(plan.newAreaName, plan.oldLabel, StringComparison.OrdinalIgnoreCase)) return Invalid("That is already its name.");
                var renaming = plan.allowed;
                string wantNewName = plan.newAreaName;
                var dup = map.areaManager.AllAreas.OfType<Area_Allowed>().FirstOrDefault(x => x != renaming && string.Equals(Strip(x.Label), wantNewName, StringComparison.OrdinalIgnoreCase));
                if (dup != null) return Invalid("Another allowed area is already called '" + plan.newAreaName + "'.");
                return null;
            }

            if (plan.action == "delete")
            {
                if (plan.kind != "allowed") return Invalid("The '" + plan.kind + "' area always exists on the map and can't be deleted.");
                var err = FindAllowed(map, Str(a["area"]), out plan.allowed);
                if (err != null) return err;
                plan.area = plan.allowed;
                plan.oldLabel = Strip(plan.allowed.Label);
                return null;
            }

            // set / add / remove / clear: resolve an area of any kind
            if (plan.kind == "allowed")
            {
                var err = FindAllowed(map, Str(a["area"]), out plan.allowed);
                if (err != null) return err;
                plan.area = plan.allowed;
            }
            else
            {
                plan.area = FixedArea(map, plan.kind);
                if (plan.area == null) return ToolResult.Fail("unavailable", "The '" + plan.kind + "' area is not available on this map.");
            }
            plan.oldLabel = Strip(plan.area.Label);

            if (plan.action != "clear")
            {
                if (!a.Has("rects") && !a.Has("around")) return Invalid("Give rects and/or around for action=" + plan.action + ".");
                var serr = BuildShape(a, map, plan.shapeCells, ref plan.skipped);
                if (serr != null) return serr;
                if (plan.shapeCells.Count == 0) return Invalid("No usable cells from the given shape (check it is on the map and not fully unexplored).");
            }
            return null;
        }

        static string DescribeArea(AreaPlan plan)
        {
            switch (plan.action)
            {
                case "create":
                    return Tx("PreviewAreaCreate", plan.newAreaName) + (plan.shapeCells.Count > 0 ? " " + Tx("PreviewAreaCreateCells", plan.shapeCells.Count) : "");
                case "rename": return Tx("PreviewAreaRename", plan.oldLabel, plan.newAreaName);
                case "delete": return Tx("PreviewAreaDelete", plan.oldLabel);
                case "set": return Tx("PreviewAreaSet", plan.oldLabel, plan.shapeCells.Count);
                case "add": return Tx("PreviewAreaAdd", plan.oldLabel, plan.shapeCells.Count);
                case "remove": return Tx("PreviewAreaRemove", plan.oldLabel, plan.shapeCells.Count);
                case "clear": return Tx("PreviewAreaClear", plan.oldLabel);
                default: return plan.action;
            }
        }

        static ToolResult ExecuteArea(JsonValue a)
        {
            var err = PlanArea(a, out var plan);
            if (err != null) return err;
            switch (plan.action)
            {
                case "create": return DoCreate(plan);
                case "rename": return DoRename(plan);
                case "delete": return DoDelete(plan);
                case "set": return DoSet(plan);
                case "add": return DoAdd(plan);
                case "remove": return DoRemove(plan);
                case "clear": return DoClear(plan);
                default: return ToolResult.Fail("failed", "Unknown action.");
            }
        }

        static ToolResult DoCreate(AreaPlan plan)
        {
            var manager = plan.map.areaManager;
            if (!manager.TryMakeNewAllowed(out var newArea))
                return ToolResult.Fail("limit_reached", "Could not create a new allowed area (the map's limit is reached).");
            GameCompat.AreaSetLabel(newArea, plan.newAreaName);
            foreach (var c in plan.shapeCells) newArea[c] = true;
            int placed = newArea.TrueCount;
            var r = ToolResult.Success("Created the allowed area '" + plan.newAreaName + "'" +
                                       (placed > 0 ? " with " + placed + " cells." : "; it has no cells yet (use action=set/add to give it an area)."));
            r.WithChange(Tx("ChangeAreaCreated", plan.newAreaName, placed));
            r.WithUndo(() => { if (newArea.areaManager != null && newArea.areaManager.AllAreas.Contains(newArea)) newArea.Delete(); }, Tx("UndoRemoveArea"));
            return r;
        }

        static ToolResult DoRename(AreaPlan plan)
        {
            var area = plan.allowed;
            string oldLabel = plan.oldLabel, newLabel = plan.newAreaName;
            GameCompat.AreaSetLabel(area, newLabel);
            var r = ToolResult.Success("Renamed the allowed area '" + oldLabel + "' to '" + newLabel + "'.");
            r.WithChange(Tx("ChangeAreaRenamed", oldLabel, newLabel));
            r.WithUndo(() => { if (area.areaManager != null && area.areaManager.AllAreas.Contains(area)) GameCompat.AreaSetLabel(area, oldLabel); }, Tx("UndoRestore"));
            return r;
        }

        // Vanilla tells every player pawn when the manual-priorities mode flips, so cached work-giver order is rebuilt.
        static void NotifyWorkPriorities()
        {
            var m = HarmonyLib.AccessTools.Method(typeof(Pawn_WorkSettings), "Notify_UseWorkPrioritiesChanged");
            if (m == null) return;
            foreach (var p in PawnsFinder.AllMaps_FreeColonistsSpawned.ToList())
                try { if (p.workSettings != null) m.Invoke(p.workSettings, null); } catch { }
        }

        static Area Restriction(Pawn p) =>
#if RW15_OR_NEWER
            p.playerSettings.AreaRestrictionInPawnCurrentMap;
#else
            p.playerSettings.AreaRestriction;
#endif

        static void SetRestriction(Pawn p, Area a)
        {
#if RW15_OR_NEWER
            p.playerSettings.AreaRestrictionInPawnCurrentMap = a;
#else
            p.playerSettings.AreaRestriction = a;
#endif
        }

        static ToolResult DoDelete(AreaPlan plan)
        {
            var area = plan.allowed;
            var manager = area.areaManager;
            string name = plan.oldLabel;
            Color color = area.Color;
            var cells = area.ActiveCells.ToList();
            // Deleting clears every restriction to this area; remember them so undo can restore them.
            var restricted = new List<Pawn>();
            try
            {
                foreach (var p in manager.map.mapPawns.AllPawns)
                    if (p?.playerSettings != null && Restriction(p) == area) restricted.Add(p);
            }
            catch { }
            area.Delete();
            var r = ToolResult.Success("Deleted the allowed area '" + name + "' (" + cells.Count + " cells).");
            r.WithChange(Tx("ChangeAreaDeleted", name));
            r.WithUndo(() =>
            {
                if (manager == null || !manager.CanMakeNewAllowed()) return;
                if (!manager.TryMakeNewAllowed(out var recreated)) return;
                GameCompat.AreaSetLabel(recreated, name);
                try { GameCompat.AreaSetColor(recreated, color); } catch { }
                foreach (var c in cells) if (c.InBounds(manager.map)) recreated[c] = true;
                foreach (var p in restricted)
                    if (p != null && !p.Destroyed && p.playerSettings != null && p.Map == manager.map && Restriction(p) == null) SetRestriction(p, recreated);
            }, Tx("UndoRestore"));
            return r;
        }

        // Build-roof and no-roof must not overlap (vanilla designators clear the other one), or constructors build and
        // remove the same roof forever. Returns the opposite area and the cells taken out of it (for undo).
        static Area ClearOppositeRoof(Area area, IEnumerable<IntVec3> cells, List<IntVec3> cleared)
        {
            var m = area?.areaManager;
            if (m == null) return null;
            Area opp = area == m.BuildRoof ? m.NoRoof : area == m.NoRoof ? m.BuildRoof : null;
            if (opp == null) return null;
            foreach (var c in cells) if (opp[c]) { opp[c] = false; cleared.Add(c); }
            return opp;
        }

        static ToolResult DoSet(AreaPlan plan)
        {
            var area = plan.area;
            var old = area.ActiveCells.ToList();
            GameCompat.AreaClear(area);
            foreach (var c in plan.shapeCells) area[c] = true;
            var oppCleared = new List<IntVec3>();
            var opp = ClearOppositeRoof(area, plan.shapeCells, oppCleared);
            var r = ToolResult.Success("Set '" + plan.oldLabel + "' to " + plan.shapeCells.Count + " cells" +
                                       (plan.skipped > 0 ? " (" + plan.skipped + " cells skipped: out of map or unexplored)" : "") + ".");
            r.WithChange(Tx("ChangeAreaSet", plan.oldLabel, plan.shapeCells.Count));
            r.WithUndo(() =>
            {
                if (area.areaManager == null || !area.areaManager.AllAreas.Contains(area)) return;
                GameCompat.AreaClear(area);
                foreach (var c in old) if (c.InBounds(area.Map)) area[c] = true;
                if (opp != null) foreach (var c in oppCleared) if (c.InBounds(area.Map)) opp[c] = true;
            }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult DoAdd(AreaPlan plan)
        {
            var area = plan.area;
            var changed = new List<IntVec3>();
            foreach (var c in plan.shapeCells) if (!area[c]) { area[c] = true; changed.Add(c); }
            var oppCleared = new List<IntVec3>();
            var opp = ClearOppositeRoof(area, plan.shapeCells, oppCleared);
            if (changed.Count == 0) return ToolResult.Success("Every cell in that shape was already in '" + plan.oldLabel + "'; nothing changed.");
            var r = ToolResult.Success("Added " + changed.Count + " cells to '" + plan.oldLabel + "'" +
                                       (plan.skipped > 0 ? " (" + plan.skipped + " skipped: out of map or unexplored)" : "") + ".");
            r.WithChange(Tx("ChangeAreaAdd", plan.oldLabel, changed.Count));
            r.WithUndo(() =>
            {
                if (area.areaManager == null || !area.areaManager.AllAreas.Contains(area)) return;
                foreach (var c in changed) if (c.InBounds(area.Map)) area[c] = false;
                if (opp != null) foreach (var c in oppCleared) if (c.InBounds(area.Map)) opp[c] = true;
            }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult DoRemove(AreaPlan plan)
        {
            var area = plan.area;
            var changed = new List<IntVec3>();
            foreach (var c in plan.shapeCells) if (area[c]) { area[c] = false; changed.Add(c); }
            if (changed.Count == 0) return ToolResult.Success("None of that shape was in '" + plan.oldLabel + "'; nothing changed.");
            var r = ToolResult.Success("Removed " + changed.Count + " cells from '" + plan.oldLabel + "'.");
            r.WithChange(Tx("ChangeAreaRemove", plan.oldLabel, changed.Count));
            r.WithUndo(() =>
            {
                if (area.areaManager == null || !area.areaManager.AllAreas.Contains(area)) return;
                foreach (var c in changed) if (c.InBounds(area.Map)) area[c] = true;
            }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult DoClear(AreaPlan plan)
        {
            var area = plan.area;
            var old = area.ActiveCells.ToList();
            if (old.Count == 0) return ToolResult.Success("'" + plan.oldLabel + "' was already empty; nothing changed.");
            GameCompat.AreaClear(area);
            var r = ToolResult.Success("Cleared '" + plan.oldLabel + "' (" + old.Count + " cells removed).");
            r.WithChange(Tx("ChangeAreaClear", plan.oldLabel, old.Count));
            r.WithUndo(() =>
            {
                if (area.areaManager == null || !area.areaManager.AllAreas.Contains(area)) return;
                foreach (var c in old) if (c.InBounds(area.Map)) area[c] = true;
            }, Tx("UndoRestore"));
            return r;
        }

        // ============================ set_play_settings ============================
        static JsonValue SettingsSchema()
        {
            var s = Schema.Object();
            foreach (var e in SettingsWhitelist) s.Prop(e.key, Schema.Boolean(e.hint));
            var built = s.Build();
            built.Set("description", "Which settings to change, as {key: true/false, ...}. Give only the ones you want to change.");
            return built;
        }

        sealed class SettingsPlan { public List<(string key, string labelKey, bool value, bool oldValue, Action<PlaySettings, bool> set)> items = new List<(string, string, bool, bool, Action<PlaySettings, bool>)>(); }

        static bool RequireGame(out ToolResult fail)
        {
            fail = null;
            if (Current.Game == null || Find.PlaySettings == null)
            {
                fail = ToolResult.Fail("unavailable", "No game is loaded right now.");
                return false;
            }
            return true;
        }

        static ToolResult PlanSettings(JsonValue a, out SettingsPlan plan)
        {
            plan = new SettingsPlan();
            if (!RequireGame(out var fail)) return fail;
            var settings = a["settings"];
            if (settings == null || !settings.IsObject || settings.Count == 0) return Invalid("settings ({key: true/false, ...}) is required.");
            var ps = Find.PlaySettings;
            var unknown = new List<string>();
            foreach (var key in settings.Keys)
            {
                var entry = SettingsWhitelist.FirstOrDefault(s => string.Equals(s.key, key, StringComparison.OrdinalIgnoreCase));
                if (entry.key == null) { unknown.Add(key); continue; }
                bool value = settings[key].AsBool();
                bool old = entry.get(ps);
                plan.items.Add((entry.key, entry.labelKey, value, old, entry.set));
            }
            if (unknown.Count > 0) return Invalid("Unknown setting(s): " + string.Join(", ", unknown) + ". Allowed: " + string.Join(", ", SettingsWhitelist.Select(s => s.key)) + ".");
            if (plan.items.Count == 0) return Invalid("settings is empty.");
            return null;
        }

        static string DescribeSettings(SettingsPlan plan)
        {
            var parts = plan.items.Select(i => Tx("PreviewSettingLine", Tx(i.labelKey), i.value ? Tx("On") : Tx("Off")));
            return Tx("PreviewPlaySettings", string.Join(", ", parts));
        }

        static ToolResult ExecuteSettings(JsonValue a)
        {
            var err = PlanSettings(a, out var plan);
            if (err != null) return err;
            var ps = Find.PlaySettings;
            var changed = new List<(string labelKey, bool old, bool val, Action<PlaySettings, bool> set)>();
            var r = ToolResult.Success("");
            foreach (var i in plan.items)
            {
                if (i.oldValue == i.value) continue;
                i.set(ps, i.value);
                changed.Add((i.labelKey, i.oldValue, i.value, i.set));
                r.WithChange(Tx("ChangePlaySetting", Tx(i.labelKey), i.oldValue ? Tx("On") : Tx("Off"), i.value ? Tx("On") : Tx("Off")));
            }
            if (changed.Any(c => c.labelKey == "PS_useWorkPriorities")) NotifyWorkPriorities();
            r.Text = changed.Count == 0 ? "Those settings already had those values; nothing changed."
                : "Changed " + changed.Count + " setting(s): " + string.Join(", ", changed.Select(c => Tx(c.labelKey) + "=" + (c.val ? "on" : "off"))) + ".";
            if (changed.Count > 0) r.WithUndo(() => { foreach (var c in changed) c.set(ps, c.old); if (changed.Any(c => c.labelKey == "PS_useWorkPriorities")) NotifyWorkPriorities(); }, Tx("UndoRestore"));
            return r;
        }
    }
}
