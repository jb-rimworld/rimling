using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace Rimling.Core
{
    public sealed class ColonyNutrition
    {
        public float Visible, Usable, Stored, Demand, Meals, Raw, SpoilsWithinDay;
        public int ObservedTick;
        static readonly Dictionary<Map, ColonyNutrition> cache = new Dictionary<Map, ColonyNutrition>();
        static int generation = -1;
        double measuredAt;
        public static void Invalidate() => cache.Clear();
        public float Days => Demand > 0 ? Usable / Demand : -1;
        public JsonValue Data() => JsonValue.NewObject().Set("visibleNutrition", Math.Round(Visible, 2))
            .Set("usableNutrition", Math.Round(Usable, 2)).Set("stockpiledNutrition", Math.Round(Stored, 2))
            .Set("dailyDemand", Math.Round(Demand, 2)).Set("daysForEveryone", Math.Round(Days, 2))
            .Set("mealNutrition", Math.Round(Meals, 2)).Set("rawNutrition", Math.Round(Raw, 2)).Set("nutritionSpoilingWithinDay", Math.Round(SpoilsWithinDay, 2)).Set("observed_tick", ObservedTick)
            .Set("basis", "Visible existing food; usable means allowed, edible by a resident's policy and reachable by a standing colonist. Shared-stock estimate; spoilage assumes current temperature, no harvest or hauling completion predicted; cache at most 1 real second, invalidated by tool mutations.");
        public static ColonyNutrition Read(Map map)
        {
            if (map == null) return new ColonyNutrition();
            if (generation != AgentTurnContext.GameGeneration) { Invalidate(); generation = AgentTurnContext.GameGeneration; }
            double now = PlanBroker.RealtimeApprox();
            if (cache.TryGetValue(map, out var cached) && now - cached.measuredAt < 1) return cached;
            var n = new ColonyNutrition { ObservedTick = Find.TickManager.TicksGame, measuredAt = now };
            var eaters = map.mapPawns.FreeColonistsAndPrisonersSpawned.Where(p => p.needs?.food != null).ToList();
            foreach (var p in eaters) n.Demand += p.needs.food.FoodFallPerTickAssumingCategory(HungerCategory.Fed) * 60000f;
            var haulers = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Downed && !p.InMentalState).ToList();
            n.Stored = map.resourceCounter.TotalHumanEdibleNutrition;
            foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree))
            {
                if (!t.Spawned || t.Position.Fogged(map) || t.def.category != ThingCategory.Item || t.def.IsCorpse || !t.def.IsNutritionGivingIngestible || !(t.def.ingestible?.HumanEdible ?? false)) continue;
                float amount = t.stackCount * t.GetStatValue(StatDefOf.Nutrition);
                n.Visible += amount;
                if ((t.def.ingestible.foodType & FoodTypeFlags.Meal) != 0) n.Meals += amount; else n.Raw += amount;
                var rot = (t as ThingWithComps)?.TryGetComp<CompRottable>();
                if (rot != null && rot.TicksUntilRotAtCurrentTemp < 60000) n.SpoilsWithinDay += amount;
                if (t.IsForbidden(Faction.OfPlayer) || !eaters.Any(p => CanEat(p, t))) continue;
                if (haulers.Any(p => !t.IsForbidden(p) && p.CanReach(t, PathEndMode.ClosestTouch, Danger.Some))) n.Usable += amount;
            }
            cache[map] = n; return n;
        }
        static bool CanEat(Pawn p, Thing t)
        {
            if (!p.RaceProps.CanEverEat(t)) return false;
#if RW15_OR_NEWER
            var filter = p.foodRestriction?.CurrentFoodPolicy?.filter;
#else
            var filter = p.foodRestriction?.CurrentFoodRestriction?.filter;
#endif
            return filter == null || filter.Allows(t);
        }
    }
}
