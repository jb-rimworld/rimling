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

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "forbid",
                Category = Category,
                Description = "Forbid (forbidden=true) or allow (forbidden=false) things so colonists do or don't touch them. Give things (ids/names) or a rect; " +
                              "a rect affects loose items and corpses only unless include_buildings=true (forbidding doors blocks colonists!). Undoable.",
                ParametersSchema = Schema.Object()
                    .Prop("things", Schema.Array(Schema.Ref("Thing"), "Specific things.", 200))
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."))
                    .Prop("forbidden", Schema.Boolean("true = forbid, false = allow."), true)
                    .Prop("include_buildings", Schema.Boolean("With rect: also doors and other forbiddable buildings (default false)."))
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
                Description = "Give work orders on the current map like the Orders menu: harvest (ripe crops), cut (plants, not grown trees), chop_wood (grown trees), mine, " +
                              "deconstruct, haul (to storage), hunt, tame, cancel (removes orders and unbuilt blueprints). Target a rect or specific things. " +
                              "Deconstruct skips things that would be destroyed instantly (unfinished frames, zero-work items) unless allow_instant=true. " +
                              "Colonists still have to do the work. Undo removes the orders (resources already gathered stay).",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("The order.", Actions), true)
                    .Prop("rect", Schema.Rect("Area on the current map (inclusive corners)."))
                    .Prop("things", Schema.Array(Schema.Ref("Thing or animal"), "Specific targets instead of a rect.", 200))
                    .Prop("allow_instant", Schema.Boolean("deconstruct only: also remove things that vanish instantly (default false)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanDesignate(a, out var plan); return PreviewOrProblem(err, () => DescribeDesignate(plan)); },
                Execute = (ctx, a) => Designate(a)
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
            if (!a.Has("rect") && Items(a["things"]).Count == 0) return Invalid("Give things or a rect.");
            foreach (var t in set)
            {
                if (t.IsForbidden(Faction.OfPlayer) == plan.forbid) plan.already++;
                else plan.targets.Add(t);
            }
            if (plan.targets.Count == 0 && plan.already == 0) return NotFound("Nothing forbiddable there.");
            return null;
        }

        static ToolResult Forbid(JsonValue a)
        {
            var err = PlanForbid(a, out var plan);
            if (err != null) return err;
            if (plan.targets.Count == 0) return ToolResult.Success("All " + plan.already + " things already were " + (plan.forbid ? "forbidden" : "allowed") + "; nothing changed.");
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
            if (!hasRect && things.Count == 0) return Invalid("Give a rect or things.");

            foreach (var it in things)
            {
                if (!refs.TryThing(it, out var t, out var err)) return NotFound(err);
                if (!t.Spawned || t.Map != map) return Invalid(Refs.Describe(t) + " is not on this map.");
                var rep = plan.des.CanDesignateThing(t);
                if (!rep.Accepted)
                    return Invalid("Can't order '" + plan.action + "' on " + Refs.Describe(t) + (string.IsNullOrEmpty(rep.Reason) ? "" : ": " + Strip(rep.Reason)) + ".");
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

            if (plan.Count == 0)
            {
                string why = plan.skippedInstant > 0 ? plan.skippedInstant + " target(s) would be destroyed instantly (use cancel for unfinished frames, or allow_instant=true)."
                    : (plan.sampleReason ?? "no valid targets");
                return NotFound("Nothing there can be ordered to " + plan.action.Replace('_', ' ') + ": " + why);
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

        static string DescribeDesignate(DesignatePlan plan)
        {
            var s = Tx("PreviewDesignate", ActionLabel(plan.action), plan.Count);
            if (plan.playerWarnings.Count > 0) s += " " + string.Join(" ", plan.playerWarnings);
            return s;
        }

        sealed class BlueprintMemo { public BuildableDef def; public ThingDef stuff; public IntVec3 cell; public Rot4 rot; }

        static ToolResult Designate(JsonValue a)
        {
            var err = PlanDesignate(a, out var plan);
            if (err != null) return err;
            var map = plan.map;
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
