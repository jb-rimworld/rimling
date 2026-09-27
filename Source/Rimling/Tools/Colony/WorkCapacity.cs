using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Colony
{
    // Conservative planning estimate, not a simulation of pawn labor. Checks happen before placing any blueprint.
    internal static class WorkCapacity
    {
        static int Workers(Map map, WorkTypeDef wt) => map.mapPawns.FreeColonistsSpawned.Count(p =>
            !p.Downed && !p.InMentalState && !p.Drafted && !p.WorkTypeIsDisabled(wt) && p.workSettings?.GetPriority(wt) > 0);
        static float Scale => Math.Max(0.5f, Math.Min(4f, RimlingMod.Settings?.autopilotPlanningScale ?? 1f));
        static IEnumerable<Thing> Open(Map map) => map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint)
            .Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame)).Where(t => t.Faction == Faction.OfPlayer);
        static void AddCost(Dictionary<ThingDef, int> need, BuildableDef def, ThingDef stuff, Frame frame = null)
        {
            var costs = def?.CostListAdjusted(stuff, false);
            if (costs == null) return;
            foreach (var c in costs)
            {
                int count = c.count;
                if (frame != null) count = Math.Max(0, count - frame.resourceContainer.TotalStackCountOfDef(c.thingDef));
                need[c.thingDef] = (need.TryGetValue(c.thingDef, out int old) ? old : 0) + count;
            }
        }
        public static JsonValue Summary(Map map, IEnumerable<BlueprintPlacer.Item> proposed = null)
        {
            var open = Open(map).ToList();
            var next = proposed?.Where(i => !i.reuse).ToList() ?? new List<BlueprintPlacer.Item>();
            var need = new Dictionary<ThingDef, int>();
            foreach (var t in open) AddCost(need, t.def.entityDefToBuild, t is Blueprint_Build bp ? bp.stuffToUse : t.Stuff, t as Frame);
            foreach (var i in next) AddCost(need, i.def, i.stuff);
            var debt = JsonValue.NewArray();
            foreach (var kv in need)
            {
                int available = map.listerThings.ThingsOfDef(kv.Key).Where(t => t.Spawned && !t.Position.Fogged(map) && !t.IsForbidden(Faction.OfPlayer)).Sum(t => t.stackCount);
                if (kv.Value > available) debt.Add(JsonValue.NewObject().Set("def", kv.Key.defName).Set("required", kv.Value).Set("available", available).Set("missing", kv.Value - available));
            }
            int growers = Workers(map, WorkTypeDefOf.Growing), builders = Workers(map, WorkTypeDefOf.Construction);
            float work = open.Sum(t => t is Frame f ? f.WorkLeft : t.def.entityDefToBuild.GetStatValueAbstract(StatDefOf.WorkToBuild, t is Blueprint_Build bp ? bp.stuffToUse : t.Stuff));
            work += next.Sum(i => i.def.GetStatValueAbstract(StatDefOf.WorkToBuild, i.stuff));
            float speed = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Downed && !p.Drafted && !p.InMentalState && !p.WorkTypeIsDisabled(WorkTypeDefOf.Construction) && p.workSettings?.GetPriority(WorkTypeDefOf.Construction) > 0)
                .Sum(p => p.GetStatValue(StatDefOf.ConstructionSpeed));
            int cells = map.zoneManager.AllZones.OfType<Zone_Growing>().Sum(z => z.CellCount);
            return JsonValue.NewObject().Set("openConstruction", open.Count).Set("proposed", next.Count).Set("buildersAvailable", builders)
                .Set("growersAvailable", growers).Set("growingCells", cells).Set("materialDebt", debt)
                .Set("planningLimit", (int)(Math.Max(40, builders * 35) * Scale))
                .Set("constructionWork", Math.Round(work)).Set("workDaysLow", speed > 0 ? Math.Round(work * 1.5 / (30000 * speed), 2) : -1)
                .Set("workDaysHigh", speed > 0 ? Math.Round(work * 3 / (15000 * speed), 2) : -1)
                .Set("estimate", "Construction band assumes 6-12 work hours/day at current pawn speed and 1.5-3x hauling/interruptions; -1 means no available builders. Not a path simulation; mod machines excluded. Existing plans reserve materials. Planning scale is configurable; up to 3 essential placements can exceed the task limit.");
        }
        public static ToolResult Check(ToolContext ctx, Map map, IEnumerable<BlueprintPlacer.Item> next)
        {
            if (!ctx.IsAutopilot) return null;
            var data = Summary(map, next);
            int added = data.GetInt("proposed"), total = data.GetInt("openConstruction") + added;
            if (added > 3 && (total > data.GetInt("planningLimit") || (added > 20 && data["materialDebt"].Count > 0)))
                return ToolResult.Fail("blocked", "Workload exceeds the current planning band or large expansion lacks materials. Stage a smaller essential block, complete/cancel pending work, then reassess.").WithData(data);
            return null;
        }
        public static ToolResult CheckGrowing(ToolContext ctx, Map map, int added)
        {
            if (!ctx.IsAutopilot) return null;
            int current = map.zoneManager.AllZones.OfType<Zone_Growing>().Sum(z => z.CellCount);
            int limit = (int)(Math.Max(75, Workers(map, WorkTypeDefOf.Growing) * 100) * Scale);
            return current + added > limit ? ToolResult.Fail("blocked", "Growing workload " + (current + added) + " cells exceeds current planning band " + limit + ". Start smaller, assign growers and expand after observing work.") : null;
        }
    }
}
