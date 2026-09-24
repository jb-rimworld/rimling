using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using static Rimling.Tools.Adventure.AdvUtil;

namespace Rimling.Tools.Adventure
{
    // get_caravan_options, form_caravan, list_caravans, send_caravan_to. form_caravan follows the vanilla "Form caravan"
    // window's send path (Dialog_FormCaravan.TryFormAndSendCaravan): the same checks (a free colonist, mass, reachable items,
    // roped animals), exit spot at the closest map edge, packing spot, then CaravanFormingUtility.StartFormingCaravan →
    // LordJob_FormAndSendCaravan. The colonists pack and leave on their own; undo cancels while they are still packing.
    [RimlingToolProvider]
    public static class CaravanTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_caravan_options",
                Category = ReadCategory,
                Description = "What a caravan from the current colony map could take: sendable colonists, animals (pack animals, carry capacity), prisoners, " +
                              "items the colonists can reach (grouped by kind, with mass and value; food, medicine and silver first), and nearby settlements " +
                              "as destinations (id, faction, hostile, distance, can trade). Use it before form_caravan.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("filter", AdvSchema.String("Only items whose name or defName contains this text (optional)."))
                    .Prop("include_items", AdvSchema.Boolean("List items (default true)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Options(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "form_caravan",
                Category = Category,
                Description = "Form and send a caravan from the current colony map, like the vanilla Form Caravan window: the chosen pawns pack the items, gather at a " +
                              "packing spot and leave the map together (this takes a while). Needs at least one free colonist who is not downed; animals that must be " +
                              "led on a rope need a colonist too; the load must fit the carry capacity. destination: a settlement name, a world object/settlement id or a " +
                              "tile number (see get_caravan_options); on arrival the game picks its default action there, like right-clicking it on the world map (e.g. trade or " +
                              "visit); without a destination the caravan waits on the world map next to the colony. Use it when the player wants to send people " +
                              "to trade, visit, do a quest site or move away. Pack enough food (the result shows days of food). To change the route or what " +
                              "happens on arrival later, use send_caravan_to. Undo cancels while they are still packing.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Array(AdvSchema.Ref("Colonist or prisoner"), "People who go (ids or names).", 30), true)
                    .Prop("animals", AdvSchema.Array(AdvSchema.Ref("Animal or mech"), "Animals/mechs that go (pack animals carry a lot).", 30))
                    .Prop("items", AdvSchema.Array(AdvSchema.Object()
                        .Prop("def", AdvSchema.String("Item defName or name, e.g. MealSurvivalPack, MedicineIndustrial, Silver."), true)
                        .Prop("count", AdvSchema.Integer("How many.", 1), true)
                        .Prop("stuff", AdvSchema.String("Only items made of this material (optional)."))
                        .Build(), "Items to take.", 40))
                    .Prop("destination", AdvSchema.String("Settlement name, world object id or tile number (optional)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanForm(a, out var plan); return PreviewOrProblem(err, () => FormPreview(plan)); },
                Execute = (ctx, a) => Form(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "list_caravans",
                Category = ReadCategory,
                Description = "List the player's caravans on the world map (id, name, where, members, mass, days of food, destination, what happens on arrival, " +
                              "days until arrival) and caravans still packing on colony maps. Use it before send_caravan_to or when the player asks about caravans.",
                ParametersSchema = AdvSchema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => ListCaravans()
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "send_caravan_to",
                Category = Category,
                Description = "Send a caravan that is already on the world map to a destination: a settlement name, a world object id, a tile number, or \"home\" " +
                              "(the nearest own colony). arrival: none (just travel there, default), trade (trade with that settlement), visit (visit a settlement or " +
                              "a quest site), enter (enter a map there, e.g. your own colony). Use list_caravans for caravan ids. Can be undone (restores the old route).",
                ParametersSchema = AdvSchema.Object()
                    .Prop("caravan", AdvSchema.String("Caravan id or name from list_caravans (optional when there is only one)."))
                    .Prop("destination", AdvSchema.String("Settlement name, world object id, tile number or \"home\"."), true)
                    .Prop("arrival", AdvSchema.Enum("What to do there (default none).", "none", "trade", "visit", "enter"))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanSend(a, out var plan); return PreviewOrProblem(err, () => SendPreview(plan)); },
                Execute = (ctx, a) => Send(a)
            });
        }

        // ---------------- shared ----------------
        static bool RequireHomeMap(out Map map, out ToolResult fail)
        {
            if (!RequireMap(out map, out fail)) return false;
            if (!map.IsPlayerHome)
            {
                fail = Unavailable("The current map is not one of your colonies. Caravans are formed from a colony map (on other maps use the game's own 'reform caravan' button).");
                return false;
            }
            return true;
        }

        static List<Pawn> Sendable(Map map)
        {
            try { return CaravanFormingUtility.AllSendablePawns(map, allowEvenIfDowned: true); }
            catch (Exception e) { LogOnce("sendable pawns", e); return new List<Pawn>(); }
        }

        static bool IsPerson(Pawn p) => p.RaceProps != null && p.RaceProps.Humanlike;

        static string PawnKind(Pawn p)
        {
            if (IsPerson(p)) return p.IsPrisonerOfColony ? "prisoner" : (p.IsSlaveOfColony ? "slave" : "colonist");
            if (p.RaceProps != null && p.RaceProps.IsMechanoid) return "mech";
            return "animal";
        }

        static float Mass(Thing t)
        {
            try { return t.GetStatValue(StatDefOf.Mass); } catch { return 0f; }
        }

        static bool IsFood(ThingDef d)
        {
            try { return d.IsNutritionGivingIngestible && ThingDefOf.Human.race.CanEverEat(d) && !d.IsDrug; } catch { return false; }
        }

        static string ItemKey(Thing t) => t.def.defName + "|" + (t.Stuff?.defName ?? "");

        static IEnumerable<string> ItemNames(Thing t)
        {
            yield return t.def.defName;
            yield return t.def.label;
            string l = null;
            try { l = t.LabelNoCount; } catch { }
            yield return l;
        }

        static string WorldLabel(WorldObject w)
        {
            try { return Strip(w.LabelCap); } catch { return w?.Label ?? "?"; }
        }

        static string TileLabel(PlanetTile tile)
        {
            try
            {
                var s = Find.WorldObjects.SettlementAt(tile);
                if (s != null) return WorldLabel(s);
                var mp = Find.WorldObjects.MapParentAt(tile);
                if (mp != null) return WorldLabel(mp);
            }
            catch { }
            return "tile " + tile.tileId;
        }

        static float Distance(PlanetTile a, PlanetTile b)
        {
            try { return Find.WorldGrid.ApproxDistanceInTiles(a, b); } catch { return -1f; }
        }

        // Settlement name / world object id / tile number / "home". from = where the caravan starts (for "home" and layers).
        static ToolResult ParseDestination(string raw, PlanetTile from, out PlanetTile tile, out WorldObject target)
        {
            tile = PlanetTile.Invalid;
            target = null;
            if (string.IsNullOrEmpty(raw)) return Invalid("destination is required.");
            raw = raw.Trim();
            var wo = Find.WorldObjects;
            if (string.Equals(raw, "home", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "colony", StringComparison.OrdinalIgnoreCase))
            {
                var homes = Find.Maps.Where(m => m != null && m.IsPlayerHome && m.Parent != null).ToList();
                if (homes.Count == 0) return NotFound("You have no colony map to return to.");
                var best = homes.OrderBy(m => Distance(from, m.Tile)).First();
                tile = best.Tile;
                target = best.Parent;
                return null;
            }
            if (raw.StartsWith("#")) raw = raw.Substring(1).Trim();
            if (raw.StartsWith("tile", StringComparison.OrdinalIgnoreCase) && int.TryParse(raw.Substring(4).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tileOnly))
                return TileFromNumber(tileOnly, from, out tile, out target);
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
            {
                // A world object id wins (ids from get_caravan_options/list_caravans); otherwise it's a tile number.
                var byId = wo.AllWorldObjects.FirstOrDefault(w => w != null && w.ID == num && (w is MapParent) && !w.Destroyed);
                if (byId != null) { target = byId; tile = byId.Tile; return null; }
                return TileFromNumber(num, from, out tile, out target);
            }
            var named = wo.AllWorldObjects.Where(w => w is MapParent && !w.Destroyed).ToList();
            var hits = MatchByNames(named, raw, w => new[] { (w as Settlement)?.Name, w.Label });
            if (hits.Count == 1) { target = hits[0]; tile = target.Tile; return null; }
            if (hits.Count > 1)
                return Invalid("Several places match '" + raw + "': " + string.Join(", ", hits.Take(8).Select(w => WorldLabel(w) + " (id " + w.ID + ", tile " + ((PlanetTile)w.Tile).tileId + ")")) + ". Use the id.");
            return NotFound("No settlement or site called '" + raw + "'. get_caravan_options lists nearby settlements.");
        }

        static ToolResult TileFromNumber(int num, PlanetTile from, out PlanetTile tile, out WorldObject target)
        {
            tile = PlanetTile.Invalid;
            target = null;
#if RW16
            var layer = from.Valid ? from.Layer : Find.WorldGrid.Surface;
            if (num < 0 || layer == null || num >= layer.TilesCount) return Invalid("Tile " + num + " does not exist.");
            tile = new PlanetTile(num, layer);
#else
            if (num < 0 || num >= Find.WorldGrid.TilesCount) return Invalid("Tile " + num + " does not exist.");
            tile = new PlanetTile(num);
#endif
            try { target = Find.WorldObjects.MapParentAt(tile); } catch { }
            return null;
        }

        // ---------------- get_caravan_options ----------------
        static ToolResult Options(JsonValue a)
        {
            if (!RequireHomeMap(out var map, out var fail)) return fail;
            var data = JsonValue.NewObject();
            var pawns = JsonValue.NewArray();
            int used = 0;
            foreach (var p in Sendable(map).OrderBy(p => PawnKind(p)).ThenBy(p => p.LabelShort))
            {
                var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p)).Set("kind", PawnKind(p));
                try { o.Set("carry_kg", Math.Round(MassUtility.Capacity(p), 1)); } catch { }
                if (p.Downed) o.Set("downed", true);
                if (p.InMentalState) o.Set("mental_break", true);
                try { if (p.RaceProps.packAnimal) o.Set("pack_animal", true); } catch { }
                try { if (AnimalPenUtility.NeedsToBeManagedByRope(p)) o.Set("needs_rope", true); } catch { }
                try { if (p.IsFormingCaravan()) o.Set("already_forming", true); } catch { }
                try { o.Set("health_pct", Pct(p.health.summaryHealth.SummaryHealthPercent)); } catch { }
                AddWithBudget(pawns, o, ref used, 3500);
            }
            data["pawns"] = pawns;

            if (a.GetBool("include_items", true))
            {
                string filter = a.GetString("filter", null)?.Trim();
                List<Thing> things;
                try { things = CaravanFormingUtility.AllReachableColonyItems(map).ToList(); }
                catch (Exception e) { LogOnce("caravan items", e); things = new List<Thing>(); }
                var groups = things.Where(t => t != null && t.def != null)
                    .Where(t => string.IsNullOrEmpty(filter) || ItemNames(t).Any(n => n != null && n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                    .GroupBy(ItemKey)
                    .Select(g => new { first = g.First(), count = g.Sum(t => t.stackCount) })
                    .OrderByDescending(g => IsFood(g.first.def) || g.first.def.IsMedicine || g.first.def == ThingDefOf.Silver)
                    .ThenByDescending(g => g.count * SafeValue(g.first))
                    .ToList();
                var items = JsonValue.NewArray();
                int iused = 0, shown = 0;
                foreach (var g in groups)
                {
                    var t = g.first;
                    var o = JsonValue.NewObject().Set("def", t.def.defName).Set("item", Label(t.def)).Set("count", g.count);
                    if (t.Stuff != null) o.Set("stuff", t.Stuff.defName);
                    o.Set("kg_each", Math.Round(Mass(t), 2));
                    o.Set("value_each", Math.Round(SafeValue(t), 1));
                    if (IsFood(t.def)) o.Set("food", true);
                    if (t.def.IsMedicine) o.Set("medicine", true);
                    if (!AddWithBudget(items, o, ref iused, 4500)) break;
                    shown++;
                }
                data["items"] = items;
                if (shown < groups.Count) data.Set("items_truncated", "showing " + shown + " of " + groups.Count + " item kinds; use filter");
            }

            var dest = JsonValue.NewArray();
            try
            {
                foreach (var s in Find.WorldObjects.Settlements.Where(s => s != null && s.Faction != null && !s.Faction.IsPlayer)
                             .OrderBy(s => Distance(map.Tile, s.Tile)).Take(12))
                {
                    var o = JsonValue.NewObject().Set("id", s.ID).Set("name", WorldLabel(s)).Set("tile", ((PlanetTile)s.Tile).tileId)
                        .Set("faction", Strip(s.Faction.Name)).Set("distance_tiles", Math.Round(Distance(map.Tile, s.Tile), 1));
                    if (s.Faction.HostileTo(Faction.OfPlayer)) o.Set("hostile", true);
                    try { if (s.CanTradeNow) o.Set("can_trade", true); } catch { }
                    dest.Add(o);
                }
            }
            catch (Exception e) { LogOnce("caravan destinations", e); }
            data["nearby_settlements"] = dest;
            return ToolResult.Success(pawns.Count + " pawns can go; " + dest.Count + " nearby settlements listed. form_caravan sends them.", data);
        }

        static float SafeValue(Thing t)
        {
            try { return t.MarketValue; } catch { return 0f; }
        }

        // ---------------- form_caravan ----------------
        sealed class FormPlan
        {
            public Map map;
            public List<Pawn> pawns = new List<Pawn>();
            public List<TransferableOneWay> transferables = new List<TransferableOneWay>();
            public List<string> itemLines = new List<string>();
            public PlanetTile destination = PlanetTile.Invalid;
            public PlanetTile startingTile = PlanetTile.Invalid;
            public WorldObject target;
            public IntVec3 exitSpot, meetingPoint;
            public float mass, capacity, daysOfFood;
            public List<string> notes = new List<string>();
        }

        static ToolResult PlanForm(JsonValue a, out FormPlan plan)
        {
            plan = new FormPlan();
            if (!RequireHomeMap(out var map, out var fail)) return fail;
            plan.map = map;
            var sendable = Sendable(map);
            var refs = new AdvRefs(map);
            foreach (var key in new[] { "pawns", "animals" })
            {
                foreach (var it in Items(a[key]))
                {
                    if (!refs.TryPawn(it, p => sendable.Contains(p), "the pawns that can join a caravan (see get_caravan_options)", out var p, out var perr)) return NotFound(perr);
                    if (!plan.pawns.Contains(p)) plan.pawns.Add(p);
                }
            }
            if (plan.pawns.Count == 0) return Invalid("pawns is required: at least one colonist.");
            foreach (var p in plan.pawns)
            {
                if (p.IsFormingCaravan()) return Invalid(Label(p) + " is already packing for another caravan.");
                if (!p.Spawned || p.Map != map) return Invalid(Label(p) + " is not on this map.");
            }
            if (!plan.pawns.Any(p => CaravanUtility.IsOwner(p, Faction.OfPlayer) && !p.Downed))
                return Invalid("A caravan needs at least one free colonist who is not downed" + (ModsConfig.IdeologyActive ? " (slaves don't count)" : "") + ".");

            // pawns as transferables (the mass/capacity calculators count them); StartFormingCaravan ignores these rows.
            foreach (var p in plan.pawns)
            {
                var tr = new TransferableOneWay();
                tr.things.Add(p);
                tr.ForceTo(1);
                plan.transferables.Add(tr);
            }

            // items
            var itemArgs = Items(a["items"]);
            if (itemArgs.Count > 0)
            {
                List<Thing> things;
                try { things = CaravanFormingUtility.AllReachableColonyItems(map).ToList(); }
                catch (Exception e) { LogOnce("caravan items", e); things = new List<Thing>(); }
                var itemRows = new List<TransferableOneWay>();
                foreach (var t in things)
                {
                    if (t == null || t.Destroyed) continue;
                    var row = TransferableUtility.TransferableMatching(t, itemRows, TransferAsOneMode.PodsOrCaravanPacking);
                    if (row == null) { row = new TransferableOneWay(); itemRows.Add(row); }
                    if (!row.things.Contains(t)) row.things.Add(t);
                }
                foreach (var it in itemArgs)
                {
                    if (!it.IsObject) return Invalid("Each item must be an object like {\"def\":\"MealSurvivalPack\",\"count\":10}.");
                    string q = it.GetString("def", null) ?? it.GetString("label", null);
                    if (string.IsNullOrEmpty(q)) return Invalid("Each item needs def.");
                    if (!TryGetInt(it, "count", out int count) || count < 1) return Invalid("Each item needs count ≥ 1.");
                    string stuffQ = it.GetString("stuff", null)?.Trim();
                    var candidates = itemRows.Where(r => r.HasAnyThing).ToList();
                    var hits = MatchByNames(candidates, q.Trim(), r => ItemNames(r.AnyThing));
                    if (!string.IsNullOrEmpty(stuffQ))
                        hits = hits.Where(r => r.AnyThing.Stuff != null && (Matches(r.AnyThing.Stuff.defName, stuffQ, false) || Matches(r.AnyThing.Stuff.label, stuffQ, false) || Matches(r.AnyThing.Stuff.label, stuffQ, true))).ToList();
                    if (hits.Count == 0) return NotFound("The colonists can't reach any '" + q + "'" + (stuffQ != null ? " made of " + stuffQ : "") + " (only items in the home area or in storage count). get_caravan_options lists what is available.");
                    int defs = hits.Select(r => r.ThingDef).Distinct().Count();
                    if (defs > 1) return Invalid("'" + q + "' matches different items: " + string.Join(", ", hits.Select(r => r.ThingDef.defName).Distinct().Take(8)) + ". Use the defName.");
                    int remaining = count;
                    foreach (var row in hits.OrderByDescending(r => r.CountToTransfer < r.MaxCount))
                    {
                        if (remaining <= 0) break;
                        int free = row.MaxCount - row.CountToTransfer;
                        if (free <= 0) continue;
                        int take = Math.Min(free, remaining);
                        row.ForceTo(row.CountToTransfer + take);
                        remaining -= take;
                    }
                    int got = count - remaining;
                    if (got <= 0) return Invalid("No more '" + q + "' left to pack.");
                    if (remaining > 0) plan.notes.Add("Only " + got + " of " + count + " " + Label(hits[0].ThingDef) + " available.");
                    plan.itemLines.Add(CountOf(got, Label(hits[0].ThingDef)));
                }
                foreach (var row in itemRows)
                    if (row.CountToTransfer > 0) plan.transferables.Add(row);

                // like Dialog_FormCaravan.CheckForErrors: spawned items must be reachable by a colonist of this caravan
                foreach (var row in plan.transferables)
                {
                    if (row.AnyThing is Pawn || row.CountToTransfer <= 0) continue;
                    int reach = 0;
                    foreach (var t in row.things)
                    {
                        if (!t.Spawned || plan.pawns.Any(p => p.IsColonist && !p.Downed && p.CanReach(t, PathEndMode.Touch, Danger.Deadly))) reach += t.stackCount;
                        if (reach >= row.CountToTransfer) break;
                    }
                    if (reach < row.CountToTransfer) return Invalid("The colonists of this caravan can't reach enough " + Label(row.ThingDef) + ".");
                }
            }

            // mass
            try
            {
                plan.mass = CollectionsMassCalculator.MassUsageTransferables(plan.transferables, IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload);
                plan.capacity = CollectionsMassCalculator.CapacityTransferables(plan.transferables);
            }
            catch (Exception e) { LogOnce("caravan mass", e); }
            if (plan.capacity > 0f && plan.mass > plan.capacity)
                return Invalid("Too heavy: " + F1(plan.mass) + " kg to carry but only " + F1(plan.capacity) + " kg capacity. Take fewer items or add pack animals.");

            // destination and exit tile (Dialog_FormCaravan.Notify_ChoseRoute)
            string destRaw = a.GetString("destination", null)?.Trim();
            if (!string.IsNullOrEmpty(destRaw))
            {
                var derr = ParseDestination(destRaw, map.Tile, out plan.destination, out plan.target);
                if (derr != null) return derr;
                if (plan.destination == map.Tile) return Invalid("That is this colony's own tile.");
                try { if (!Find.WorldReachability.CanReach(map.Tile, plan.destination)) return Invalid("A caravan can't travel from here to " + TileLabel(plan.destination) + " (no land route)."); } catch { }
                plan.startingTile = CaravanExitMapUtility.BestExitTileToGoTo(plan.destination, map);
            }
            else plan.startingTile = CaravanExitMapUtility.RandomBestExitTileFrom(map);
            if (!plan.startingTile.Valid) return Invalid("There is no world tile next to this colony a caravan could leave to.");

            // exit spot and packing spot (Dialog_FormCaravan.TryFormAndSendCaravan)
            var walkers = plan.pawns.Where(p => !p.Downed).ToList();
            IntVec3 root = walkers.Aggregate(IntVec3.Zero, (acc, p) => acc + p.Position);
            root = new IntVec3(root.x / walkers.Count, 0, root.z / walkers.Count);
            if (!GameCompat.TryFindClosestEdgeCellTo(root, map, out plan.exitSpot) &&
                !CellFinder.TryFindRandomEdgeCellWith(c => !c.Fogged(map) && c.Standable(map) && walkers.Where(p => p.IsColonist).All(p => p.CanReach(c, PathEndMode.Touch, Danger.Deadly)), map, CellFinder.EdgeRoadChance_Always, out plan.exitSpot))
                return Invalid("The colonists can't reach the edge of the map.");
            if (!TryFindPackingSpot(map, plan.exitSpot, out plan.meetingPoint)) return Invalid("There is no spot to pack the caravan (build a caravan packing spot).");
            var members = plan.pawns;
            IntVec3 exit = plan.exitSpot, meet = plan.meetingPoint;
            var roped = members.FirstOrDefault(r => AnimalPenUtility.NeedsToBeManagedByRope(r) &&
                !members.Any(roper => roper.IsColonist && GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest(roper, r, exit) &&
                                      GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest(roper, r, meet)));
            if (roped != null) return Invalid(Label(roped) + " must be led on a rope, but no colonist of this caravan can take it to the packing spot and the map edge.");

            try { plan.daysOfFood = DaysWorthOfFoodCalculator.ApproxDaysWorthOfFood(plan.transferables, map.Tile, IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload, Faction.OfPlayer); }
            catch { plan.daysOfFood = -1f; }
            return null;
        }

        static bool TryFindPackingSpot(Map map, IntVec3 exitSpot, out IntVec3 spot)
        {
            spot = IntVec3.Invalid;
            try
            {
                var trav = TraverseParms.For(TraverseMode.PassDoors);
                var spots = map.listerThings.ThingsOfDef(ThingDefOf.CaravanPackingSpot).Where(t => map.reachability.CanReach(exitSpot, t, PathEndMode.OnCell, trav)).ToList();
                if (spots.Count > 0) { spot = spots.RandomElement().Position; return true; }
            }
            catch (Exception e) { LogOnce("packing spot", e); }
            return RCellFinder.TryFindRandomSpotJustOutsideColony(exitSpot, map, out spot);
        }

        static string FormPreview(FormPlan plan)
        {
            var who = JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 5);
            var s = plan.destination.Valid ? Tx("PreviewFormCaravan", who, TileLabel(plan.destination)) : Tx("PreviewFormCaravanNoDest", who);
            if (plan.itemLines.Count > 0) s += " " + Tx("PreviewCaravanItems", JoinLimited(plan.itemLines, 5));
            return s;
        }

        static ToolResult Form(JsonValue a)
        {
            var err = PlanForm(a, out var plan);
            if (err != null) return err;
            var map = plan.map;
            var up = plan.pawns.Where(p => !p.Downed).ToList();
            var downed = plan.pawns.Where(p => p.Downed).ToList();
            CaravanFormingUtility.StartFormingCaravan(up, downed, Faction.OfPlayer, plan.transferables, plan.meetingPoint, plan.exitSpot, plan.startingTile, plan.destination);
            Lord lord = null;
            try { lord = up.Select(p => p.GetLord()).FirstOrDefault(l => l != null && l.LordJob is LordJob_FormAndSendCaravan); } catch { }
            if (lord == null) return ToolResult.Fail("failed", "The game did not start forming the caravan.");
            try { Messages.Message("CaravanFormationProcessStarted".Translate(), up[0], MessageTypeDefOf.PositiveEvent, historical: false); } catch { }

            string dest = plan.destination.Valid ? TileLabel(plan.destination) : null;
            var text = "The caravan is packing: " + string.Join(", ", plan.pawns.Select(p => Label(p))) +
                       (plan.itemLines.Count > 0 ? "; items: " + string.Join(", ", plan.itemLines) : "; no extra items") + ". " +
                       "Load " + F1(plan.mass) + " / " + F1(plan.capacity) + " kg. " +
                       (plan.daysOfFood >= 0f ? "Food for about " + (plan.daysOfFood >= 600f ? "unlimited" : F1(plan.daysOfFood)) + " days. " : "") +
                       (dest != null ? "Destination: " + dest + " (" + F1(Distance(map.Tile, plan.destination)) + " tiles). " : "No destination: it will wait on the world map next to the colony. ") +
                       "They pack and leave the map on their own; this takes a while.";
            if (plan.daysOfFood >= 0f && plan.daysOfFood < 3f) text += " WARNING: very little food packed.";
            if (plan.notes.Count > 0) text += " " + string.Join(" ", plan.notes);
            var r = ToolResult.Success(text).WithChange(Tx("ChangeFormCaravan", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 5)));
            var mapRef = map;
            r.WithUndo(() =>
            {
                try
                {
                    if (mapRef != null && mapRef.lordManager != null && mapRef.lordManager.lords.Contains(lord))
                        CaravanFormingUtility.StopFormingCaravan(lord);
                }
                catch (Exception e) { LogOnce("undo form caravan", e); }
            }, Tx("UndoFormCaravan"));
            return r;
        }

        // ---------------- list_caravans ----------------
        static ToolResult ListCaravans()
        {
            if (!RequireGame(out var fail)) return fail;
            var data = JsonValue.NewObject();
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var c in Find.WorldObjects.Caravans.Where(c => c != null && c.IsPlayerControlled).ToList())
            {
                try { AddWithBudget(arr, CaravanJson(c), ref used, 7000); }
                catch (Exception e) { LogOnce("list_caravans", e); }
            }
            data["caravans"] = arr;
            var forming = JsonValue.NewArray();
            foreach (var m in Find.Maps.ToList())
            {
                if (m?.lordManager == null) continue;
                foreach (var lord in m.lordManager.lords.ToList())
                {
                    if (!(lord?.LordJob is LordJob_FormAndSendCaravan job)) continue;
                    var o = JsonValue.NewObject().Set("map", m.Parent != null ? WorldLabel(m.Parent) : "?");
                    o["members"] = JsonValue.ArrayOf(lord.ownedPawns.Where(p => p != null).Select(p => Label(p)));
                    try { o.Set("status", Strip(job.Status)); } catch { }
                    forming.Add(o);
                }
            }
            if (forming.Count > 0) data["packing"] = forming;
            return ToolResult.Success(arr.Count == 0 && forming.Count == 0 ? "You have no caravans right now." :
                                      arr.Count + " caravan(s) on the world map" + (forming.Count > 0 ? ", " + forming.Count + " still packing" : "") + ".", data);
        }

        static JsonValue CaravanJson(Caravan c)
        {
            var o = JsonValue.NewObject().Set("id", c.ID).Set("name", WorldLabel(c)).Set("tile", ((PlanetTile)c.Tile).tileId).Set("at", TileLabel(c.Tile));
            var members = c.PawnsListForReading.Where(p => p != null).ToList();
            o.Set("colonists", members.Count(p => p.IsColonist));
            o["members"] = JsonValue.ArrayOf(members.Take(20).Select(p => Label(p) + " (" + PawnKind(p) + (p.Downed ? ", downed" : "") + ")"));
            try { o.Set("mass_kg", Math.Round(c.MassUsage, 1)).Set("capacity_kg", Math.Round(c.MassCapacity, 1)); } catch { }
            try { float d = DaysWorthOfFoodCalculator.ApproxDaysWorthOfFood(c); o.Set("days_of_food", d >= 600f ? 999 : Math.Round(d, 1)); } catch { }
            if (c.pather != null && c.pather.Moving)
            {
                o.Set("destination", TileLabel(c.pather.Destination)).Set("destination_tile", ((PlanetTile)c.pather.Destination).tileId);
                try { if (c.pather.ArrivalAction != null) o.Set("on_arrival", Strip(c.pather.ArrivalAction.Label)); } catch { }
                try { o.Set("days_to_arrive", Math.Round(CaravanArrivalTimeEstimator.EstimatedTicksToArrive(c, true) / 60000.0, 1)); } catch { }
                if (c.pather.Paused) o.Set("paused", true);
            }
            else o.Set("moving", false);
            try { if (c.NightResting) o.Set("resting_for_the_night", true); } catch { }
            try { if (c.CantMove) o.Set("cant_move", true); } catch { }
            return o;
        }

        // ---------------- send_caravan_to ----------------
        sealed class SendPlan
        {
            public Caravan caravan;
            public PlanetTile tile;
            public WorldObject target;
            public CaravanArrivalAction action;
            public string arrival = "none";
        }

        static ToolResult PlanSend(JsonValue a, out SendPlan plan)
        {
            plan = new SendPlan();
            if (!RequireGame(out var fail)) return fail;
            var mine = Find.WorldObjects.Caravans.Where(c => c != null && c.IsPlayerControlled).ToList();
            if (mine.Count == 0) return NotFound("You have no caravan on the world map.");
            string cref = a.GetString("caravan", null)?.Trim();
            if (string.IsNullOrEmpty(cref))
            {
                if (mine.Count > 1) return Invalid("You have " + mine.Count + " caravans; give caravan (id or name): " + string.Join(", ", mine.Select(c => WorldLabel(c) + " (id " + c.ID + ")")) + ".");
                plan.caravan = mine[0];
            }
            else
            {
                var s = cref.StartsWith("#") ? cref.Substring(1) : cref;
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cid)) plan.caravan = mine.FirstOrDefault(c => c.ID == cid);
                if (plan.caravan == null)
                {
                    var hits = MatchByNames(mine, cref, c => new[] { c.Name, c.Label });
                    if (hits.Count > 1) return Invalid("Several caravans match '" + cref + "'. Use the id.");
                    plan.caravan = hits.FirstOrDefault();
                }
                if (plan.caravan == null) return NotFound("No caravan '" + cref + "'. list_caravans shows them.");
            }
            var c0 = plan.caravan;
            var derr = ParseDestination(a.GetString("destination", null), c0.Tile, out plan.tile, out plan.target);
            if (derr != null) return derr;
            try { if (!c0.CanReach(plan.tile)) return Invalid(WorldLabel(c0) + " can't travel to " + TileLabel(plan.tile) + " (no route)."); } catch { }

            plan.arrival = (a.GetString("arrival", "none") ?? "none").Trim().ToLowerInvariant();
            switch (plan.arrival)
            {
                case "none": case "": plan.arrival = "none"; break;
                case "trade":
                    if (!(plan.target is Settlement ts)) return Invalid("trade needs a settlement as destination.");
                    plan.action = new CaravanArrivalAction_Trade(ts);
                    break;
                case "visit":
                    if (plan.target is Settlement vs) plan.action = new CaravanArrivalAction_VisitSettlement(vs);
                    else if (plan.target is Site site) plan.action = new CaravanArrivalAction_VisitSite(site);
                    else return Invalid("visit needs a settlement or a quest site as destination.");
                    break;
                case "enter":
                    if (!(plan.target is MapParent mp)) return Invalid("enter needs a place with a map (e.g. your colony) as destination.");
                    plan.action = new CaravanArrivalAction_Enter(mp);
                    break;
                default: return Invalid("arrival must be none, trade, visit or enter.");
            }
            if (plan.action != null)
            {
                FloatMenuAcceptanceReport rep;
                try { rep = plan.action.StillValid(c0, plan.tile); } catch (Exception e) { return Invalid("That arrival action is not possible: " + e.Message); }
                if (!rep.Accepted)
                    return Invalid("'" + plan.arrival + "' is not possible there" + (!string.IsNullOrEmpty(rep.FailReason) ? ": " + Strip(rep.FailReason) : !string.IsNullOrEmpty(rep.FailMessage) ? ": " + Strip(rep.FailMessage) : "") + ".");
            }
            return null;
        }

        static string SendPreview(SendPlan plan)
        {
            string label = WorldLabel(plan.caravan);
            if (plan.action != null)
            {
                string act;
                try { act = Strip(plan.action.Label); } catch { act = plan.arrival; }
                return Tx("PreviewSendCaravanAction", label, act);
            }
            return Tx("PreviewSendCaravan", label, TileLabel(plan.tile));
        }

        static ToolResult Send(JsonValue a)
        {
            var err = PlanSend(a, out var plan);
            if (err != null) return err;
            var c = plan.caravan;
            bool wasMoving = c.pather.Moving;
            PlanetTile oldDest = c.pather.Destination;
            var oldAction = c.pather.ArrivalAction;
            if (!c.pather.StartPath(plan.tile, plan.action, repathImmediately: true))
                return ToolResult.Fail("failed", WorldLabel(c) + " could not start travelling to " + TileLabel(plan.tile) + ".");
            int eta = 0;
            try { eta = CaravanArrivalTimeEstimator.EstimatedTicksToArrive(c, false); } catch { }
            var r = ToolResult.Success(WorldLabel(c) + " is travelling to " + TileLabel(plan.tile) + (plan.action != null ? " (" + plan.arrival + " on arrival)" : "") +
                                       (eta > 0 ? ", about " + Days(eta) + " days" : "") + ".")
                .WithChange(Tx("ChangeSendCaravan", WorldLabel(c), TileLabel(plan.tile)));
            r.WithUndo(() =>
            {
                try
                {
                    if (c == null || c.Destroyed || c.pather == null) return;
                    if (wasMoving && oldDest.Valid) c.pather.StartPath(oldDest, oldAction, repathImmediately: true);
                    else c.pather.StopDead();
                }
                catch (Exception e) { LogOnce("undo send caravan", e); }
            }, Tx("UndoSendCaravan"));
            return r;
        }
    }
}
