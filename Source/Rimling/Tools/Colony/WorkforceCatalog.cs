using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Colony
{
    // Mod adapters can register a conservative estimate. Unknown machines are reported, never
    // silently treated as zero capacity or granted invented worker equivalence.
    public static class WorkforceCatalog
    {
        static readonly Dictionary<string, Func<Map, WorkTypeDef, float>> providers = new Dictionary<string, Func<Map, WorkTypeDef, float>>();
        public static void Register(string packageId, Func<Map, WorkTypeDef, float> estimate)
        {
            if (string.IsNullOrWhiteSpace(packageId) || estimate == null) throw new ArgumentException("A named capacity provider is required.");
            providers[packageId] = estimate;
        }
        internal static List<Pawn> Available(Map map, WorkTypeDef work)
        {
            return map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer && !p.Dead && !p.Downed &&
                !p.InMentalState && !p.Drafted && (
                    (p.workSettings != null && !p.WorkTypeIsDisabled(work) && p.workSettings.GetPriority(work) > 0) ||
                    p.CurJob?.workGiverDef?.workType == work)).Distinct().ToList();
        }
        public static float Estimate(Map map, WorkTypeDef work)
        {
            float result = Available(map, work).Count;
            foreach (var provider in providers)
            {
                try { float count = provider.Value(map, work); if (!float.IsNaN(count) && !float.IsInfinity(count) && count > 0) result += count; }
                catch (Exception e) { RLog.Debug("workforce adapter " + provider.Key + ": " + e.GetType().Name); }
            }
            return result;
        }
        public static JsonValue Summary(Map map)
        {
            var actors = JsonValue.NewArray();
            foreach (var p in map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer && !p.Dead))
                actors.Add(JsonValue.NewObject().Set("id", p.ThingID).Set("def", p.def.defName).Set("humanlike", p.RaceProps.Humanlike)
                    .Set("mechanoid", p.RaceProps.IsMechanoid).Set("downed", p.Downed).Set("drafted", p.Drafted)
                    .Set("observed_work", p.CurJob?.workGiverDef?.workType?.defName ?? "unknown")
                    .Set("priority_settings", p.workSettings != null));
            return JsonValue.NewObject().Set("actors", actors).Set("registered_adapters", JsonValue.ArrayOf(providers.Keys))
                .Set("uncertainty", "Unconfigured robot work modes, hauling animals and autonomous buildings may add capacity. Estimates are advice, not hard placement limits. Inspect native jobs and actual production.");
        }
    }
}
