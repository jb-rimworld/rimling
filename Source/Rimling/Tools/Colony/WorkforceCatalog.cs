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
        // Counts per kind plus at most 5 working non-human actors; colonists are listed by get_overview itself.
        // detail lists every actor (get_overview workforce_detail) - one row each would push the overview past model limits.
        public static JsonValue Summary(Map map, bool detail = false)
        {
            var pawns = map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer && !p.Dead).ToList();
            JsonValue Row(Pawn p) => JsonValue.NewObject().Set("id", p.ThingID).Set("def", p.def.defName).Set("humanlike", p.RaceProps.Humanlike)
                .Set("mechanoid", p.RaceProps.IsMechanoid).Set("downed", p.Downed).Set("drafted", p.Drafted)
                .Set("observed_work", p.CurJob?.workGiverDef?.workType?.defName ?? "unknown")
                .Set("priority_settings", p.workSettings != null);
            var o = JsonValue.NewObject()
                .Set("humanlike", pawns.Count(p => p.RaceProps.Humanlike)).Set("mechanoids", pawns.Count(p => p.RaceProps.IsMechanoid))
                .Set("animals", pawns.Count(p => p.RaceProps.Animal))
                .Set("with_priorities", pawns.Count(p => p.workSettings != null))
                .Set("observed_working", pawns.Count(p => p.CurJob?.workGiverDef?.workType != null));
            var working = pawns.Where(p => !p.RaceProps.Humanlike && p.CurJob?.workGiverDef?.workType != null).ToList();
            var rows = JsonValue.NewArray();
            foreach (var p in detail ? pawns : working.Take(5)) rows.Add(Row(p));
            o.Set(detail ? "actors" : "nonhuman_working", rows);
            if (!detail && working.Count > 5) o.Set("nonhuman_working_not_listed", working.Count - 5);
            return o.Set("registered_adapters", JsonValue.ArrayOf(providers.Keys))
                .Set("uncertainty", "Unconfigured robot work modes, hauling animals and autonomous buildings may add capacity. Estimates are advice, not hard placement limits. Inspect native jobs and actual production.");
        }
    }
}
