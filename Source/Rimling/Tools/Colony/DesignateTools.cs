using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // forbid and designate: the "Orders" a player drags over the map (harvest, cut, chop, mine, deconstruct, haul, hunt, tame, cancel).
    // Uses the game's own designators on the current map, so every vanilla rule and warning applies.
    [RimlingToolProvider]
    public static class DesignateTools
    {
        static readonly string[] Actions = { "harvest", "cut", "chop_wood", "mine", "deconstruct", "haul", "hunt", "tame", "cancel" };
        static readonly string[] Scopes = { "home", "near_colonists", "map" };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "forbid",
                Category = Category,
                Description = "Forbid (forbidden=true) or allow (forbidden=false) things so colonists do or don't touch them. Give things (ids/names), a rect or a scope; " +
                              "a rect affects loose items and corpses only unless include_buildings=true (forbidding doors blocks colonists!). " +
                              "scope (loose items only, skips fogged cells and items near active enemies): home (home area), near_colonists (25 cells around free colonists), map (everything reachable). " +
                              "At the start of a new game the starting items are forbidden: allow them (forbidden=false, scope=near_colonists). Loot after raids stays forbidden until allowed. Undoable.",
                ParametersSchema = Schema.Object()
                    .Prop("things", Schema.Array(Schema.Ref("Thing"), "Specific things.", 200))
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."))
                    .Prop("forbidden", Schema.Boolean("true = forbid, false = allow."), true)
                    .Prop("include_buildings", Schema.Boolean("With rect: also doors and other forbiddable buildings (default false)."))
                    .Prop("scope", Schema.Enum("Instead of things/rect: all loose items in an area.", Scopes))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanForbid(a, out var plan); return PreviewOrProblem(err, () => Tx(plan.forbid ? "PreviewForbid" : "PreviewAllow", ThingsText(plan.targets))); },
                Execute = (ctx, a) => Forbid(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "designate",
                Category = Category,
                Description = "Work orders on the current map like the Orders menu: harvest (ripe crops), cut (plants, not grown trees), chop_wood (grown trees), mine, " +
                              "deconstruct, haul (to storage), hunt, tame, cancel (removes orders and unbuilt blueprints). Target a rect or things. " +
                              "Deconstruct skips things that would vanish instantly (frames, zero-work items) unless allow_instant=true. Undo removes the orders. " +
                              "mine + resource (steel, gold, plasteel, component, jade, uranium...; \"ore\" = all valuable ores, \"stone\" = normal rock; modded ores too): " +
                              "without rect/things marks the nearest reachable veins (max_cells, default 60) near the colony or near x,z; with a rect only that resource. " +
                              "Mining gives steel/components/stone chunks; prefer compact ore veins. Auto-picking skips thick 'overhead mountain' roof unless allow_thick_roof=true " +
                              "(unsupported roof collapses, infestations come from overhead mountain).",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("The order.", Actions), true)
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."))
                    .Prop("things", Schema.Array(Schema.Ref("Thing or animal"), "Specific targets instead of a rect.", 200))
                    .Prop("allow_instant", Schema.Boolean("deconstruct only: also remove things that vanish instantly (default false)."))
                    .Prop("resource", Schema.String("mine only: which rock to mine (defName/label, \"ore\" or \"stone\")."))
                    .Prop("max_cells", Schema.Integer("mine with resource and no rect: how many cells (default 60).", 1, 500))
                    .Prop("near", Schema.String("mine with resource and no rect: \"colony\" (default) or \"x,z\"."))
                    .Prop("allow_thick_roof", Schema.Boolean("mine with resource and no rect: also pick cells under thick mountain roof (default false)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanDesignate(a, out var plan); return PreviewOrProblem(err, () => DescribeDesignate(plan)); },
                Execute = (ctx, a) => Designate(ctx, a)
            });
        }

        static string ThingsText(List<Thing> things)
        {
            if (things.Count <= 3) return string.Join(", ", things.Select(t => Label(t)));
            return Tx("ThingsCount", things.Count);
        }

        // ============================ forbid ============================
        sealed class ForbidPlan { public bool forbid; public List<Thing> targets = new List<Thing>(); public int already; }

#if RW16
        static bool Forbiddable(Thing t) => t is ThingWithComps twc && twc.compForbiddable != null && t.Spawned;
#else
        static bool Forbiddable(Thing t) => t is ThingWithComps twc && twc.GetComp<CompForbiddable>() != null && t.Spawned;
#endif

        static ToolResult PlanForbid(JsonValue a, out ForbidPlan plan)
        {
            plan = new ForbidPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!a.Has("forbidden")) return Invalid("forbidden (true/false) is required.");
            plan.forbid = a.GetBool("forbidden");
            var set = new HashSet<Thing>();
            var refs = new Refs(map);
            foreach (var it in Items(a["things"]))
            {
                if (!refs.TryThing(it, out var t, out var err)) return NotFound(err);
                if (!Forbiddable(t)) return Invalid(Refs.Describe(t) + " can't be forbidden.");
                set.Add(t);
            }
            if (a.Has("rect"))
            {
                if (!TryReadRect(a["rect"], map, out var rect, out var rerr)) return Invalid(rerr);
                bool buildings = a.GetBool("include_buildings");
                foreach (var c in rect)
                {
                    if (c.Fogged(map)) continue;
                    foreach (var t in map.thingGrid.ThingsListAt(c))
                    {
                        if (!Forbiddable(t)) continue;
                        if (t.def.category != ThingCategory.Item && !(buildings && t.def.category == ThingCategory.Building && t.Faction == Faction.OfPlayer)) continue;
                        set.Add(t);
                    }
                }
            }
            string scope = a.GetString("scope")?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(scope))
            {
                if (scope == "near" || scope == "colonists") scope = "near_colonists";
                if (!Scopes.Contains(scope)) return Invalid("scope must be one of: " + string.Join(", ", Scopes) + ".");
                foreach (var t in ScopeItems(map, scope)) set.Add(t);
            }
            else if (!a.Has("rect") && Items(a["things"]).Count == 0) return Invalid("Give things, a rect or a scope.");
            foreach (var t in set)
            {
                if (t.IsForbidden(Faction.OfPlayer) == plan.forbid) plan.already++;
                else plan.targets.Add(t);
            }
            if (plan.targets.Count == 0 && plan.already == 0) return NotFound("Nothing forbiddable there.");
            return null;
        }

        // Loose items (never buildings) in a scope: not fogged, not next to active enemies, reachable for the colony.
        static List<Thing> ScopeItems(Map map, string scope)
        {
            var res = new List<Thing>();
            var enemies = new List<IntVec3>();
            foreach (var p in map.mapPawns.AllPawnsSpawned)
                if (p != null && !p.Dead && !p.Downed && p.HostileTo(Faction.OfPlayer) && !p.Position.Fogged(map)) enemies.Add(p.Position);
            var colonists = map.mapPawns.FreeColonistsSpawned.Select(p => p.Position).ToList();
            var home = map.areaManager.Home;
            const float nearR = 25f, enemyR = 12f;
            foreach (var t in map.listerThings.AllThings)
            {
                if (t == null || !t.Spawned || t.def.category != ThingCategory.Item || !Forbiddable(t)) continue;
                var c = t.Position;
                if (c.Fogged(map)) continue;
                if (scope == "home" && (home == null || !home[c])) continue;
                if (scope == "near_colonists" && !colonists.Any(x => x.InHorDistOf(c, nearR))) continue;
                if (enemies.Any(x => x.InHorDistOf(c, enemyR))) continue;
                if (scope == "map")
                {
                    bool reach = true;
                    try { reach = map.reachability.CanReachColony(c); } catch { }
                    if (!reach) continue;
                }
                res.Add(t);
            }
            return res;
        }

        static ToolResult Forbid(JsonValue a)
        {
            var err = PlanForbid(a, out var plan);
            if (err != null) return err;
            if (plan.targets.Count == 0) return ToolResult.NoChange("All " + plan.already + " things already were " + (plan.forbid ? "forbidden" : "allowed") + "; nothing changed.");
            var changed = new List<Thing>();
            foreach (var t in plan.targets)
            {
                t.SetForbidden(plan.forbid, warnOnFail: false);
                if (t.IsForbidden(Faction.OfPlayer) == plan.forbid) changed.Add(t);
            }
            var r = ToolResult.Success((plan.forbid ? "Forbade " : "Allowed ") + changed.Count + " thing(s)" +
                                       (changed.Count <= 6 ? ": " + string.Join(", ", changed.Select(Refs.Describe)) : "") + ".");
            r.WithChange(Tx(plan.forbid ? "ChangeForbid" : "ChangeAllow", ThingsText(changed)));
            if (plan.forbid && changed.Any(t => t.def.IsDoor)) r.Text += " Warning: forbidden doors block your colonists.";
            bool value = plan.forbid;
            r.WithUndo(() => { foreach (var t in changed) if (t != null && !t.Destroyed && Forbiddable(t)) t.SetForbidden(!value, warnOnFail: false); }, Tx("UndoRestore"));
            return r;
        }

        // ============================ designate ============================
        sealed class DesignatePlan
        {
            public string action;
            public Designator des;
            public Map map;
            public List<IntVec3> cells = new List<IntVec3>();      // cell-based actions (mine, cancel in rect)
            public List<Thing> things = new List<Thing>();         // thing-based actions
            public int skippedInstant;
            public string sampleReason;
            public List<string> warnings = new List<string>();      // English, for the model
            public List<string> playerWarnings = new List<string>(); // translated, for the plan card
            public string resourceLabel;                            // mine with resource
            public int skippedThickRoof;
            public int Count => cells.Count + things.Count;
        }

        static Designator GetDesignator(string action)
        {
            var db = Find.ReverseDesignatorDatabase;
            if (db == null) return null;
            switch (action)
            {
                case "harvest": return db.Get<Designator_PlantsHarvest>();
                case "cut": return db.Get<Designator_PlantsCut>();
                case "chop_wood": return db.Get<Designator_PlantsHarvestWood>();
                case "mine": return db.Get<Designator_Mine>();
                case "deconstruct": return db.Get<Designator_Deconstruct>();
                case "haul": return db.Get<Designator_Haul>();
                case "hunt": return db.Get<Designator_Hunt>();
                case "tame": return db.Get<Designator_Tame>();
                case "cancel": return db.Get<Designator_Cancel>();
            }
            return null;
        }

        static bool CellBased(string action) => action == "mine" || action == "cancel";

        static string ActionLabel(string action) => Tx("Act_" + action);

        static void NoteReason(DesignatePlan plan, AcceptanceReport rep)
        {
            if (plan.sampleReason == null && !rep.Accepted && !string.IsNullOrEmpty(rep.Reason)) plan.sampleReason = Strip(rep.Reason);
        }

        static bool InstantDestroy(Thing t)
        {
            try { return t.def.IsFrame || t.GetInnerIfMinified().GetStatValue(StatDefOf.WorkToBuild) <= 0f; } catch { return false; }
        }

        static void AddThing(DesignatePlan plan, Thing t, bool allowInstant, HashSet<Thing> seen)
        {
            if (t == null || !seen.Add(t)) return;
            var rep = plan.des.CanDesignateThing(t);
            if (!rep.Accepted) { NoteReason(plan, rep); return; }
            if (plan.action == "deconstruct" && !allowInstant && InstantDestroy(t)) { plan.skippedInstant++; return; }
            plan.things.Add(t);
        }

        static ToolResult PlanDesignate(JsonValue a, out DesignatePlan plan)
        {
            plan = new DesignatePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            // Native designators always act on Find.CurrentMap, whatever map_id selected: refuse rather than order on the wrong map.
            if (map != Find.CurrentMap)
                return ToolResult.Fail("wrong_scope", "designate uses the game's native order tools, which only act on the map the player is viewing. Omit map_id to act on the visible map; map " + map.uniqueID + " needs the player to switch to it first.");
            plan.map = map;
            plan.action = a.GetString("action")?.Trim().ToLowerInvariant();
            if (plan.action == "chop" || plan.action == "chop_trees" || plan.action == "harvest_wood") plan.action = "chop_wood";
            if (!Actions.Contains(plan.action)) return Invalid("action must be one of: " + string.Join(", ", Actions) + ".");
            if ((plan.action == "mine" || plan.action == "deconstruct") && GodModeBlocks(out var gfail)) return gfail;
            plan.des = GetDesignator(plan.action);
            if (plan.des == null) return ToolResult.Fail("unavailable", "The '" + plan.action + "' order is not available in this game (scenario rules).");
            bool allowInstant = a.GetBool("allow_instant");
            var refs = new Refs(map);
            var seen = new HashSet<Thing>();
            var things = Items(a["things"]);
            bool hasRect = a.Has("rect");
            Func<ThingDef, bool> mineFilter = null;
            bool allowThick = a.GetBool("allow_thick_roof");
            if (!string.IsNullOrEmpty(a.GetString("resource")?.Trim()))
            {
                if (plan.action != "mine") return Invalid("resource only works with action=mine.");
                var ferr = ResolveMineFilter(map, a.GetString("resource"), out mineFilter, out plan.resourceLabel);
                if (ferr != null) return ferr;
            }
            if (!hasRect && things.Count == 0)
            {
                if (mineFilter == null) return Invalid("Give a rect or things" + (plan.action == "mine" ? " (or a resource to mine)" : "") + ".");
                var aerr = AutoMine(a, map, plan, mineFilter, allowThick);
                if (aerr != null) return aerr;
            }

            foreach (var it in things)
            {
                if (!refs.TryThing(it, out var t, out var err)) return NotFound(err);
                if (!t.Spawned || t.Map != map) return Invalid(Refs.Describe(t) + " is not on this map.");
                var rep = plan.des.CanDesignateThing(t);
                if (!rep.Accepted)
                    return Invalid("Can't order '" + plan.action + "' on " + Refs.Describe(t) + (string.IsNullOrEmpty(rep.Reason) ? "" : ": " + Strip(rep.Reason)) + "." +
                        (plan.action == "haul" ? " " + HaulGuidance(t, map) : ""));
                AddThing(plan, t, allowInstant, seen);
            }

            if (hasRect)
            {
                if (!TryReadRect(a["rect"], map, out var rect, out var rerr)) return Invalid(rerr);
                foreach (var c in rect)
                {
                    if (plan.Count >= 3000) break;
                    if (CellBased(plan.action))
                    {
                        if (plan.action == "cancel" && c.Fogged(map)) continue;
                        if (plan.action == "mine")
                        {
                            var rock = c.GetFirstMineable(map);
                            if (mineFilter != null && (rock == null || !mineFilter(rock.def))) continue;
                        }
                        var rep = plan.des.CanDesignateCell(c);
                        if (rep.Accepted) plan.cells.Add(c); else NoteReason(plan, rep);
                        continue;
                    }
                    if (c.Fogged(map)) continue;
                    switch (plan.action)
                    {
                        case "harvest": case "cut": case "chop_wood":
                            AddThing(plan, c.GetPlant(map), allowInstant, seen);
                            break;
                        case "deconstruct":
                            // like the vanilla tool: only the top-most deconstructible thing per cell
                            foreach (var t in c.GetThingList(map).OrderByDescending(x => (int)x.def.altitudeLayer))
                            {
                                if (seen.Contains(t)) break;
                                var rep = plan.des.CanDesignateThing(t);
                                if (rep.Accepted) { AddThing(plan, t, allowInstant, seen); break; }
                                NoteReason(plan, rep);
                            }
                            break;
                        default: // haul, hunt, tame
                            foreach (var t in c.GetThingList(map).ToList()) AddThing(plan, t, allowInstant, seen);
                            break;
                    }
                }
            }

            if (plan.skippedThickRoof > 0)
                plan.warnings.Add("skipped " + plan.skippedThickRoof + " cell(s) under thick mountain roof (allow_thick_roof=true includes them)");
            if (plan.action == "mine" && plan.cells.Any(c => ThickRoof(map, c)))
            {
                plan.warnings.Add("some cells are under thick mountain roof: keep the roof supported (walls/pillars within ~6 cells, or it collapses) and expect infestations under overhead mountain");
                plan.playerWarnings.Add(Tx("WarnThickRoof"));
            }
            if (plan.Count == 0)
            {
                if (plan.skippedThickRoof > 0) return NotFound("Every matching cell is under thick mountain roof; use allow_thick_roof=true if you really want to mine there.");
                if (plan.resourceLabel != null) return NotFound("No reachable, visible " + plan.resourceLabel + " left to mine" + (hasRect ? " in that rect" : "") + ".");
                string why = plan.skippedInstant > 0 ? plan.skippedInstant + " target(s) would be destroyed instantly (use cancel for unfinished frames, or allow_instant=true)."
                    : (plan.sampleReason ?? "no valid targets");
                return NotFound("Nothing there can be ordered to " + plan.action.Replace('_', ' ') + ": " + why +
                    (plan.action == "haul" ? ". Native next path: allow the target, provide reachable storage whose filter accepts it, keep Hauling enabled, then use designate haul once and order_pawn action=prioritize_work on that target" : ""));
            }

            if (plan.action == "hunt")
            {
                foreach (var kind in plan.things.OfType<Pawn>().GroupBy(p => p.kindDef))
                {
                    float chance = 0f;
                    try { chance = PawnUtility.GetManhunterOnDamageChance(kind.First()); } catch { }
                    if (chance >= 0.015f)
                    {
                        plan.warnings.Add(Strip(kind.First().KindLabel) + " may turn manhunter when hurt (" + Pct(chance) + "% chance)");
                        plan.playerWarnings.Add(Tx("WarnManhunter", Strip(kind.First().KindLabel), Pct(chance) + "%"));
                    }
                }
            }
            return null;
        }

        static string HaulGuidance(Thing t, Map map)
        {
            if (t == null || map == null) return "Check that the target is allowed, reachable, accepted by storage and that a pawn has Hauling enabled; then use order_pawn action=prioritize_work.";
            if (t.IsForbidden(Faction.OfPlayer)) return "Native next path: allow this target with forbid forbidden=false, then ensure a reachable corpse/item stockpile accepts it and prioritize Hauling.";
            var hauler = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Downed && !p.InMentalState && !p.Drafted &&
                !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling) && p.CanReach(t, Verse.AI.PathEndMode.ClosestTouch, Danger.Deadly));
            if (hauler == null) return "Native next path: no free colonist with enabled Hauling can currently reach this target. Fix access/work assignment, then designate haul once and use order_pawn action=prioritize_work.";
            try
            {
                if (!StoreUtility.TryFindBestBetterStorageFor(t, hauler, map, StoragePriority.Unstored, Faction.OfPlayer, out var cell, out var destination))
                    return "Native next path: no reachable enabled storage currently accepts this target. Create/adjust a corpse or item stockpile, allow the target, then designate haul once and use order_pawn action=prioritize_work.";
                string where = cell.IsValid ? CellText(cell) : destination is Thing dt ? Refs.Describe(dt) : "an accepting haul destination";
                return "Native next path exists via " + Label(hauler) + " to " + where + ": allow the target if needed, keep Hauling enabled, designate haul once, then use order_pawn action=prioritize_work target=" + t.thingIDNumber + ".";
            }
            catch
            {
                return "Native next path: verify an allowed target, reachable accepting storage and enabled Hauling; then designate haul once and use order_pawn action=prioritize_work.";
            }
        }

        static string DescribeDesignate(DesignatePlan plan)
        {
            var s = plan.resourceLabel != null ? Tx("PreviewMineResource", plan.resourceLabel, plan.Count) : Tx("PreviewDesignate", ActionLabel(plan.action), plan.Count);
            if (plan.playerWarnings.Count > 0) s += " " + string.Join(" ", plan.playerWarnings);
            return s;
        }

        // ---------- mine by resource ----------
        static bool ThickRoof(Map map, IntVec3 c)
        {
            var roof = map.roofGrid.RoofAt(c);
            return roof != null && roof.isThickRoof;
        }

        static string MineLabel(ThingDef rock)
        {
            var prod = rock.building?.mineableThing;
            return prod != null && rock.building.isResourceRock ? Label(prod) : Label(rock);
        }

        static ToolResult ResolveMineFilter(Map map, string q, out Func<ThingDef, bool> filter, out string label)
        {
            filter = null;
            label = null;
            q = q.Trim();
            var ql = q.ToLowerInvariant();
            if (ql == "ore" || ql == "ores" || ql == "valuable" || ql == "resources")
            { filter = d => d.building != null && d.building.isResourceRock; label = "ore"; return null; }
            if (ql == "stone" || ql == "rock" || ql == "stones")
            { filter = d => d.building != null && d.building.isNaturalRock && !d.building.isResourceRock; label = "stone"; return null; }
            if (ql == "any" || ql == "all")
            { filter = d => true; label = "rock"; return null; }
            var mineables = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.mineable && d.building != null).ToList();
            bool Eq(string x) => !string.IsNullOrEmpty(x) && string.Equals(x.Trim(), q, StringComparison.OrdinalIgnoreCase);
            bool Has(string x) => !string.IsNullOrEmpty(x) && q.Length >= 3 && x.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
            var hits = mineables.Where(d => Eq(d.defName) || Eq(d.label) || (d.building.mineableThing != null && (Eq(d.building.mineableThing.defName) || Eq(d.building.mineableThing.label)))).ToList();
            if (hits.Count == 0)
                hits = mineables.Where(d => Has(d.defName) || Has(d.label) || (d.building.mineableThing != null && (Has(d.building.mineableThing.defName) || Has(d.building.mineableThing.label)))).ToList();
            if (hits.Count == 0)
            {
                var onMap = new HashSet<string>();
                foreach (var t in map.listerThings.AllThings)
                    if (t.def.mineable && t.def.building != null && t.def.building.isResourceRock && !t.Position.Fogged(map)) onMap.Add(t.def.defName + " (" + MineLabel(t.def) + ")");
                return NotFound("No mineable rock matches '" + q + "'. Use \"ore\", \"stone\" or one of the visible ores: " + (onMap.Count == 0 ? "none" : string.Join(", ", onMap.Take(15))) + ".");
            }
            var set = new HashSet<ThingDef>(hits);
            filter = d => set.Contains(d);
            label = string.Join("/", hits.Select(MineLabel).Distinct().Take(3));
            return null;
        }

        static ToolResult AutoMine(JsonValue a, Map map, DesignatePlan plan, Func<ThingDef, bool> filter, bool allowThick)
        {
            int max = Math.Max(1, Math.Min(500, a.GetInt("max_cells", 60)));
            // origin: "x,z" or the colonists' centre (map centre as fallback)
            IntVec3 origin = IntVec3.Invalid;
            var nearArg = a["near"];
            if (nearArg != null && !nearArg.IsNull)
            {
                if (nearArg.IsObject)
                {
                    if (!TryReadCell(nearArg, map, out origin, out var cerr)) return Invalid(cerr);
                }
                else
                {
                    var ns = nearArg.AsString()?.Trim() ?? "";
                    if (!string.Equals(ns, "colony", StringComparison.OrdinalIgnoreCase) && ns.Length > 0)
                    {
                        var parts = ns.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length != 2 || !int.TryParse(parts[0], out int nx) || !int.TryParse(parts[1], out int nz)) return Invalid("near must be \"colony\" or \"x,z\".");
                        origin = new IntVec3(nx, 0, nz);
                        if (!origin.InBounds(map)) return Invalid("near " + CellText(origin) + " is outside the map.");
                    }
                }
            }
            var colonists = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Downed).ToList();
            if (!origin.IsValid)
                origin = colonists.Count > 0 ? new IntVec3((int)colonists.Average(p => p.Position.x), 0, (int)colonists.Average(p => p.Position.z)) : map.Center;
            var reacher = colonists.OrderBy(p => p.Position.DistanceToSquared(origin)).FirstOrDefault();

            var cand = new Dictionary<IntVec3, ThingDef>();
            foreach (var t in map.listerThings.AllThings)
            {
                if (t == null || !t.Spawned || !t.def.mineable || !filter(t.def)) continue;
                var c = t.Position;
                if (c.Fogged(map) || cand.ContainsKey(c)) continue;
                if (!allowThick && ThickRoof(map, c)) { plan.skippedThickRoof++; continue; }
                cand[c] = t.def;
            }
            var taken = new HashSet<IntVec3>();
            var queue = new Queue<IntVec3>();
            foreach (var seed in cand.Keys.OrderBy(c => c.DistanceToSquared(origin)).ToList())
            {
                if (plan.cells.Count >= max) break;
                if (taken.Contains(seed)) continue;
                if (!plan.des.CanDesignateCell(seed).Accepted) continue;
                if (reacher != null)
                {
                    bool ok = true;
                    try { ok = reacher.CanReach(seed, Verse.AI.PathEndMode.Touch, Danger.Deadly); } catch { }
                    if (!ok) continue;
                }
                // take the whole vein of this rock type (4-connected) before moving on
                queue.Clear();
                queue.Enqueue(seed);
                taken.Add(seed);
                var def = cand[seed];
                while (queue.Count > 0 && plan.cells.Count < max)
                {
                    var c = queue.Dequeue();
                    if (!plan.des.CanDesignateCell(c).Accepted) continue;
                    plan.cells.Add(c);
                    foreach (var dir in GenAdj.CardinalDirections)
                    {
                        var n = c + dir;
                        if (taken.Contains(n) || !cand.TryGetValue(n, out var nd) || nd != def) continue;
                        taken.Add(n);
                        queue.Enqueue(n);
                    }
                }
            }
            // only mention the thick-roof skips when they matter (nothing found nearby, or it is ore)
            if (plan.cells.Count >= max && plan.resourceLabel == "stone") plan.skippedThickRoof = 0;
            return null;
        }

        sealed class BlueprintMemo { public BuildableDef def; public ThingDef stuff; public IntVec3 cell; public Rot4 rot; }

        static ToolResult Designate(ToolContext ctx, JsonValue a)
        {
            var err = PlanDesignate(a, out var plan);
            if (err != null) return err;
            var map = plan.map;
            if (ctx.IsAutopilot && plan.action != "cancel")
            {
                int workers = map.mapPawns.FreeColonistsSpawned.Count(p => !p.Downed && !p.InMentalState && !p.Drafted);
                int existing = map.designationManager.AllDesignations.Count();
                int limit = Math.Max(80, workers * 80);
                if (existing + plan.Count > limit)
                    return ToolResult.Fail("blocked", "Too much pending designation work (" + (existing + plan.Count) + "/" + limit + "). Stage a smaller nearby task and verify completion before expanding.");
            }
            var dm = map.designationManager;
            var before = new HashSet<Designation>(dm.AllDesignations);

            // forbid states (AddDesignation silently unforbids targets) and blueprints the cancel order will destroy
            var forbidBefore = new Dictionary<Thing, bool>();
            var memos = new List<BlueprintMemo>();
            void Remember(Thing t)
            {
                if (t == null || t.Destroyed) return;
                if (Forbiddable(t) && !forbidBefore.ContainsKey(t)) forbidBefore[t] = t.IsForbidden(Faction.OfPlayer);
                if (plan.action == "cancel" && t.Faction == Faction.OfPlayer && (t is Blueprint_Build || t is Frame))
                {
                    var bd = t.def.entityDefToBuild;
                    if (bd != null && !memos.Any(m => m.cell == t.Position && m.def == bd))
                        memos.Add(new BlueprintMemo { def = bd, stuff = t is Blueprint_Build b ? b.stuffToUse : t.Stuff, cell = t.Position, rot = t.Rotation });
                }
            }
            foreach (var t in plan.things) Remember(t);
            foreach (var c in plan.cells) foreach (var t in c.GetThingList(map).ToList()) Remember(t);

            int done = 0;
            foreach (var c in plan.cells)
            {
                if (!plan.des.CanDesignateCell(c).Accepted) continue;
                plan.des.DesignateSingleCell(c);
                done++;
            }
            foreach (var t in plan.things)
            {
                if (t.Destroyed || !t.Spawned || !plan.des.CanDesignateThing(t).Accepted) continue;
                plan.des.DesignateThing(t);
                done++;
            }
            if (done > 0)
            {
                try { plan.des.Finalize(true); } catch (Exception e) { LogOnce("designator finalize", e); }
            }

            var after = dm.AllDesignations.ToList();
            var afterSet = new HashSet<Designation>(after);
            var added = after.Where(d => !before.Contains(d)).ToList();
            var removed = before.Where(d => !afterSet.Contains(d)).ToList();
            var r = ToolResult.Success("Order '" + plan.action.Replace('_', ' ') + "' given for " + done + " target(s)" +
                                       (plan.skippedInstant > 0 ? "; skipped " + plan.skippedInstant + " that would vanish instantly" : "") + ".");
            if (plan.warnings.Count > 0) r.Text += " Warning: " + string.Join("; ", plan.warnings) + ".";
            if (plan.action == "cancel" && memos.Count > 0) r.Text += " Removed " + memos.Count + " unbuilt blueprint(s)/frame(s).";
            r.WithChange(Tx("ChangeDesignate", ActionLabel(plan.action), done));
            r.Data = JsonValue.NewObject().Set("targets", done).Set("ordersAdded", added.Count).Set("ordersRemoved", removed.Count);

            r.WithUndo(() =>
            {
                var cur = new HashSet<Designation>(dm.AllDesignations);
                foreach (var d in added) if (cur.Contains(d)) dm.RemoveDesignation(d);
                foreach (var d in removed)
                {
                    try
                    {
                        if (!d.target.IsValid) continue;
                        if (d.target.HasThing && (d.target.Thing.Destroyed || !d.target.Thing.Spawned || d.target.Thing.Map != map)) continue;
                        bool exists = d.target.HasThing ? dm.DesignationOn(d.target.Thing, d.def) != null : dm.DesignationAt(d.target.Cell, d.def) != null;
                        if (!exists) dm.AddDesignation(new Designation(d.target, d.def, d.colorDef));
                    }
                    catch (Exception e) { LogOnce("undo designation", e); }
                }
                foreach (var kv in forbidBefore)
                    if (kv.Key != null && !kv.Key.Destroyed && Forbiddable(kv.Key)) kv.Key.SetForbidden(kv.Value, warnOnFail: false);
                foreach (var m in memos)
                {
                    try
                    {
                        var item = new BlueprintPlacer.Item { def = m.def, stuff = m.stuff, cell = m.cell, rot = m.rot };
                        if (m.cell.InBounds(map) && BlueprintPlacer.Check(item, map).Accepted) BlueprintPlacer.Place(item, map);
                    }
                    catch (Exception e) { LogOnce("undo re-place blueprint", e); }
                }
            }, Tx("UndoDesignate"));
            return r;
        }
    }
}
