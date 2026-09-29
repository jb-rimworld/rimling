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
    // find_things: locate things on the current map by def or broad category, nearest first. Never reveals fogged cells.
    [RimlingToolProvider]
    public static class FindThingsTool
    {
        static readonly string[] Categories = { "food", "medicine", "weapons", "apparel", "resources", "items", "buildings", "plants", "animals", "corpses" };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "find_things",
                Category = ReadCategory,
                Description = "Find things on the current map by thing def (defName or name, e.g. 'Steel', 'simple meal', 'Muffalo') or by category. " +
                              "Returns totals per kind plus the nearest matches with id, position [x,z], stack/label and flags (forbidden, stored). " +
                              "Nearest to near_pawn, to x/z, or else to where the player's camera is. Use the ids with forbid, order_pawn or highlight. Examples: {category: weapons, near_pawn: 1163}; {def: Steel}. query is an alias for one category or an unambiguous def, never a free-text multi-filter.",
                ParametersSchema = Schema.Object()
                    .Prop("def", Schema.String("defName or name of the thing to find."))
                    .Prop("query", Schema.String("Alias for a single category or unambiguous def/name; omit when def/category is supplied."))
                    .Prop("category", Schema.Enum("Broad category (used when def is not given).", Categories))
                    .Prop("near_pawn", Schema.Ref("Optional pawn to sort by distance from"))
                    .Prop("x", Schema.Integer("Optional x of a cell to sort by distance from."))
                    .Prop("z", Schema.Integer("Optional z of a cell to sort by distance from."))
                    .Prop("include_forbidden", Schema.Boolean("Include forbidden things (default true)."))
                    .Prop("limit", Schema.Integer("Max individual things to list (default 20).", 1, 50))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Find_(a)
            });
        }

        static IEnumerable<Thing> Candidates(Map map, string category)
        {
            switch (category)
            {
                case "food":
                    return map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree)
                        .Where(t => t.def.category == ThingCategory.Item && !t.def.IsCorpse && t.def.IsNutritionGivingIngestible);
                case "medicine": return map.listerThings.ThingsInGroup(ThingRequestGroup.Medicine);
                case "weapons": return map.listerThings.ThingsInGroup(ThingRequestGroup.Weapon).Where(t => t.def.category == ThingCategory.Item);
                case "apparel": return map.listerThings.ThingsInGroup(ThingRequestGroup.Apparel).Where(t => t.def.category == ThingCategory.Item);
                case "resources":
                    return map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
                        .Where(t => t.def.category == ThingCategory.Item && t.def.CountAsResource && !t.def.IsCorpse);
                case "items":
                    return map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver).Where(t => t.def.category == ThingCategory.Item && !t.def.IsCorpse);
                case "buildings": return map.listerBuildings.allBuildingsColonist.Cast<Thing>();
                case "plants": return map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                case "animals": return map.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal).Cast<Thing>();
                case "corpses": return map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse);
            }
            return Enumerable.Empty<Thing>();
        }

        static readonly System.Collections.Generic.HashSet<string> ConstructionWords = new System.Collections.Generic.HashSet<string> { "blueprint", "blueprints", "frame", "frames", "construction", "construction site", "construction sites", "site", "sites" };

        static ToolResult Find_(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            int limit = Mathf.Clamp(a.GetInt("limit", 20), 1, 50);
            bool inclForbidden = a.GetBool("include_forbidden", true);
            string defQ = a.GetString("def");
            string cat = a.GetString("category")?.Trim().ToLowerInvariant();
            string query = a.GetString("query")?.Trim();
            string nameFilter = null;
            if (!string.IsNullOrEmpty(query))
            {
                // query together with def/category: the query only narrows a category by name (models often send both).
                if (!string.IsNullOrEmpty(defQ)) { }
                else if (!string.IsNullOrEmpty(cat)) nameFilter = query.ToLowerInvariant();
                else if (Categories.Contains(query.ToLowerInvariant())) cat = query.ToLowerInvariant();
                else defQ = query; // the existing resolver rejects ambiguous names and lists candidates
            }

            IEnumerable<Thing> source;
            string what;
            if (!string.IsNullOrEmpty(defQ) && ConstructionWords.Contains(defQ.Trim().ToLowerInvariant()))
            {
                // planned or half-built construction: blueprints and frames of the colony
                source = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                    .Where(t => t.Faction == Faction.OfPlayer);
                what = "construction sites (blueprints and frames)";
            }
            else if (!string.IsNullOrEmpty(defQ))
            {
                var def = Refs.FindDef<ThingDef>(defQ, d => d.category != ThingCategory.Mote && d.category != ThingCategory.Ethereal && d.category != ThingCategory.Projectile, out var err, "thing");
                if (def == null) return NotFound(err);
                source = map.listerThings.ThingsOfDef(def);
                what = Label(def);
            }
            else if (!string.IsNullOrEmpty(cat))
            {
                if (!Categories.Contains(cat)) return Invalid("Unknown category '" + cat + "'. Use one of: " + string.Join(", ", Categories) + ".");
                source = Candidates(map, cat);
                what = cat;
            }
            else return Invalid("Give either def or category.");

            // origin for sorting
            IntVec3 origin = IntVec3.Invalid;
            string originText = "camera";
            if (a.Has("near_pawn"))
            {
                var refs = new Refs(map);
                if (!refs.TryPawn(a["near_pawn"], out var p, out var perr)) return NotFound(perr);
                if (!p.Spawned) return Invalid(Label(p) + " is not on the map right now.");
                origin = p.Position; originText = Label(p);
            }
            else if (a.Has("x") && a.Has("z"))
            {
                if (!TryReadCell(a, map, out origin, out var cerr)) return Invalid(cerr);
                originText = CellText(origin);
            }
            else
            {
                try { origin = Find.CameraDriver.MapPosition; } catch { }
                if (!origin.IsValid || !origin.InBounds(map)) { origin = map.Center; originText = "map center"; }
            }

            var list = new List<Thing>();
            foreach (var t in source.ToList())
            {
                if (t == null || t.Destroyed || !t.Spawned || t.Map != map) continue;
                if (nameFilter != null && (t.def.defName ?? "").ToLowerInvariant().IndexOf(nameFilter, StringComparison.Ordinal) < 0 && (t.def.label ?? "").ToLowerInvariant().IndexOf(nameFilter, StringComparison.Ordinal) < 0) continue;
                if (t.Position.Fogged(map)) continue;
                if (!inclForbidden && t.IsForbidden(Faction.OfPlayer)) continue;
                list.Add(t);
            }

            var groups = list.GroupBy(t => t.def)
                .Select(g => new { def = g.Key, things = g.Count(), total = g.Sum(t => t.stackCount) })
                .OrderByDescending(g => g.total).ToList();
            var garr = JsonValue.NewArray();
            foreach (var g in groups.Take(15))
            {
                var go = JsonValue.NewObject().Set("def", g.def.defName).Set("label", Label(g.def)).Set("count", g.total);
                if (g.things != g.total) go.Set("stacks", g.things);
                garr.Add(go);
            }

            var items = JsonValue.NewArray();
            int used = garr.ToJson().Length;
            foreach (var t in list.OrderBy(t => t.Position.DistanceToSquared(origin)).Take(limit))
                if (!AddWithBudget(items, ThingJson(t, origin), ref used)) break;

            var data = JsonValue.NewObject();
            data["kinds"] = garr;
            data["nearest"] = items;
            data.Set("sortedFrom", originText);
            int total = list.Sum(t => t.stackCount);
            string text = list.Count == 0
                ? "No " + what + " found on the visible map" + (inclForbidden ? "" : " (forbidden things excluded)") + "."
                : "Found " + list.Count + " " + what + " thing(s)" + (total != list.Count ? " (" + total + " units in total)" : "") + "; nearest " + items.Count + " listed.";
            return ToolResult.Success(text, data);
        }

        public static JsonValue ThingJson(Thing t, IntVec3 origin)
        {
            var o = JsonValue.NewObject().Set("id", t.thingIDNumber).Set("label", Label(t)).Set("pos", Pos(t.Position));
            if (origin.IsValid) o.Set("dist", (int)Math.Round(t.Position.DistanceTo(origin)));
            var flags = new List<string>();
            try { if (t.def.HasComp(typeof(CompForbiddable)) && t.IsForbidden(Faction.OfPlayer)) flags.Add("forbidden"); } catch { }
            try { if (t.def.category == ThingCategory.Item && t.IsInAnyStorage()) flags.Add("stored"); } catch { }
            try
            {
                if (t is Plant pl)
                {
                    o.Set("growth", Pct(pl.Growth));
                    if (pl.HarvestableNow) flags.Add("harvestable");
                }
                else if (t is Pawn p)
                {
                    o.Set("status", PawnInfo.Status(p));
                    if (p.Downed) flags.Add("downed");
                }
                var des = t.Map?.designationManager.AllDesignationsOn(t);
                if (des != null && des.Count > 0) flags.Add("marked: " + string.Join("/", des.Select(d => d.def.defName.ToLowerInvariant())));
            }
            catch { }
            if (flags.Count > 0) o["flags"] = StrArray(flags);
            return o;
        }
    }
}
