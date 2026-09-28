using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using Rimling.Tools.Colony;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    internal static class AutopilotAssessment
    {
        sealed class Observation
        {
            public int Tick, StalledSince;
            public float FrameWork;
            public double Food;
            public HashSet<int> Residents, Construction;
        }
        static readonly Dictionary<int, Observation> previous = new Dictionary<int, Observation>();
        static int generation = -1;
        internal static void Reset() { previous.Clear(); generation = AgentTurnContext.GameGeneration; }

        // A mature colony must not be treated like a fresh landing. This deliberately uses several independent
        // live signals instead of the calendar alone: the mid-game test fixture has armed residents, power,
        // growing zones and a workshop.
        internal static bool IsEstablishedColony(Map map)
        {
            if (map == null) return false;
            try
            {
                var pawns = map.mapPawns.FreeColonistsSpawned;
                int armed = pawns.Count(p => p.equipment?.Primary != null);
                bool workshop = map.listerBuildings.allBuildingsColonist.Any(b => b is Building_WorkTable);
                bool powered = map.listerBuildings.allBuildingsColonist.Any(b => b.TryGetComp<CompPowerTrader>() != null);
                bool fields = map.zoneManager.AllZones.Any(z => z is Zone_Growing);
                return GenDate.DaysPassed >= 3 || (pawns.Count >= 4 && armed >= Math.Max(3, pawns.Count / 2) && workshop && powered && fields);
            }
            catch { return false; }
        }

        // Once per turn, not per tool read. Concrete deltas drive a short check shared by CLI and API backends.
        public static string OutcomeCheck(Map map)
        {
            if (generation != AgentTurnContext.GameGeneration) Reset();
            var open = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                .Where(t => t.Faction == Faction.OfPlayer).ToList();
            var now = new Observation { Tick = Find.TickManager.TicksGame, Food = ColonyNutrition.Read(map).Days,
                Residents = new HashSet<int>(map.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber)),
                Construction = new HashSet<int>(open.Select(t => t.thingIDNumber)), FrameWork = open.OfType<Frame>().Sum(f => f.workDone) };
            var reasons = new List<string>();
            if (previous.TryGetValue(map.uniqueID, out var old))
            {
                if (old.Residents.Except(now.Residents).Any()) reasons.Add("A resident disappeared from this map; check death, rescue or travel before claiming everyone survived.");
                if (now.Food < 2 && old.Food - now.Food > 0.25) reasons.Add("Usable food fell while below two days; inspect the actual supply bottleneck.");
                bool stalled = now.Construction.Count > 0 && now.Construction.SetEquals(old.Construction) && Math.Abs(now.FrameWork - old.FrameWork) < 0.1f;
                now.StalledSince = stalled ? old.StalledSince : now.Tick;
                if (stalled && now.Tick - now.StalledSince >= 2500) reasons.Add("Construction has shown no observed progress for at least one game hour; inspect one blocked frame/worker/material chain before adding projects.");
            }
            else now.StalledSince = now.Tick;
            previous[map.uniqueID] = now;
            if (reasons.Count == 0) return null;
            string text = string.Join(" ", reasons.Take(3)) + " Correct at most three failed assumptions. Keep notebook outcomes, due tick, last observation and blocker current; verify completion, do not rebuild working plans reflexively.";
            SessionLog.Write("outcome_check", o => o.Set("map", map.uniqueID).Set("text", text));
            return text;
        }

        public static JsonValue Gaps(Map map)
        {
            var list = JsonValue.NewArray();
            if (map == null) return list;
            var pawns = map.mapPawns.FreeColonistsSpawned;
            int patients = pawns.Count(p => p.Downed || p.health.hediffSet.BleedRateTotal > 0.01f);
            int doctors = pawns.Count(p => !p.Downed && !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor));
            list.Add(Gap("survival", patients == 0 ? "fulfilled" : doctors == 0 ? "blocked" : "pending", patients + " injured/downed; " + doctors + " capable doctors", "order_pawn rescue/tend; safe route and bed first"));
            int unready = pawns.Count(p => !p.WorkTagIsDisabled(WorkTags.Violent) && (p.equipment?.Primary == null || !CombatExtendedAdapter.Ready(p)));
            list.Add(Gap("combat_readiness", unready == 0 ? "fulfilled" : "pending", unready + " fighters without a ready weapon", "equip; CE take matching ammo and reload; reserve medic"));
            var nutrition = ColonyNutrition.Read(map);
            list.Add(Gap("food", nutrition.Demand <= 0 ? "not_applicable" : nutrition.Days >= 3 ? "fulfilled" : "pending", nutrition.Days.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " usable days", "allow/haul reachable food; sustainable meal source"));
            int beds = map.listerBuildings.allBuildingsColonist.OfType<Building_Bed>().Where(b => b.def.building.bed_humanlike && !b.ForPrisoners && b.Position.Roofed(map)).Sum(b => b.SleepingSlotsCount);
            bool building = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Any(t => t.Faction == Faction.OfPlayer);
            list.Add(Gap("shelter", beds >= pawns.Count ? "fulfilled" : building ? "in_progress" : "pending", beds + " roofed sleeping places / " + pawns.Count + " residents", "finish a small weather-safe room and beds; inspect queued construction"));
            var work = WorkCapacity.Summary(map);
            bool debt = work["materialDebt"].Count > 0;
            list.Add(Gap("progress", debt ? "blocked" : work.GetInt("openConstruction") > 0 ? "in_progress" : "pending", work.GetInt("openConstruction") + " construction tasks; " + work.GetInt("buildersAvailable") + " available builders", debt ? "resolve material debt before expansion" : "verify current jobs/bills/research; choose one feasible next outcome"));
            return list;
        }
        static JsonValue Gap(string need, string state, string evidence, string next) => JsonValue.NewObject()
            .Set("need", need).Set("status", state).Set("evidence", evidence).Set("next", next);
    }
}
