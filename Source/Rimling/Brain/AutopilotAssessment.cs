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
            public int Tick, StalledSince, ProductionStalledSince;
            public float FrameWork;
            public double Food, ProductionMeasure;
            public string ProductionSignature;
            public HashSet<int> Residents, Construction;
            public Dictionary<int, int> MajorMoodSince = new Dictionary<int, int>();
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
            Production(map, out string productionSignature, out double productionMeasure, out _, out _);
            var now = new Observation { Tick = Find.TickManager.TicksGame, Food = ColonyNutrition.Read(map).Days,
                Residents = new HashSet<int>(map.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber)),
                Construction = new HashSet<int>(open.Select(t => t.thingIDNumber)), FrameWork = open.OfType<Frame>().Sum(f => f.workDone),
                ProductionSignature = productionSignature, ProductionMeasure = productionMeasure };
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
                if (p.mindState?.mentalBreaker?.BreakMajorIsImminent == true)
                    now.MajorMoodSince[p.thingIDNumber] = now.Tick;
            var reasons = new List<string>();
            if (previous.TryGetValue(map.uniqueID, out var old))
            {
                if (old.Residents.Except(now.Residents).Any()) reasons.Add("A resident disappeared from this map; check death, rescue or travel before claiming everyone survived.");
                if (now.Food < 2 && old.Food - now.Food > 0.25) reasons.Add("Usable food fell while below two days; inspect the actual supply bottleneck.");
                bool stalled = now.Construction.Count > 0 && now.Construction.SetEquals(old.Construction) && Math.Abs(now.FrameWork - old.FrameWork) < 0.1f;
                now.StalledSince = stalled ? old.StalledSince : now.Tick;
                if (stalled && now.Tick - now.StalledSince >= 2500) reasons.Add("Construction has shown no observed progress for at least one game hour; inspect one blocked frame/worker/material chain before adding projects.");
                foreach (var id in now.MajorMoodSince.Keys.ToList())
                    if (old.MajorMoodSince.TryGetValue(id, out int since)) now.MajorMoodSince[id] = since;
                foreach (var kv in now.MajorMoodSince.Where(x => now.Tick - x.Value >= 2500).Take(2))
                {
                    var pawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == kv.Key);
                    reasons.Add((pawn?.LabelShort ?? ("Pawn " + kv.Key)) + " remains at major break risk after 2,500 running ticks; re-read needs/thoughts and change the causal measure, not the whole colony.");
                }
                bool prodStalled = !string.IsNullOrEmpty(now.ProductionSignature) && now.ProductionSignature == old.ProductionSignature &&
                    now.ProductionMeasure <= old.ProductionMeasure + 0.001;
                now.ProductionStalledSince = prodStalled ? old.ProductionStalledSince : now.Tick;
                if (prodStalled && now.Tick - now.ProductionStalledSince >= 2500)
                    reasons.Add("The selected research/production chain has no observed output for 2,500 running ticks; inspect its bench, materials, assigned worker and access before adding another bench or bill.");
            }
            else { now.StalledSince = now.Tick; now.ProductionStalledSince = now.Tick; }
            previous[map.uniqueID] = now;
            if (reasons.Count == 0) return null;
            string text = string.Join(" ", reasons) + " Correct the evidenced failed assumptions in urgency order. Keep colony_tasks and notebook outcomes, due tick, last observation and blocker current; verify completion, do not rebuild working plans reflexively.";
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
            var major = pawns.Where(p => p.mindState?.mentalBreaker?.BreakMajorIsImminent == true).ToList();
            list.Add(Gap("mood", major.Count == 0 ? "fulfilled" : "pending",
                major.Count == 0 ? "no pawn at major break risk" : string.Join("; ", major.Take(3).Select(p => p.LabelShort + " mood " + Math.Round((p.needs?.mood?.CurLevelPercentage ?? 0) * 100) + "% / minor threshold " + Math.Round(p.mindState.mentalBreaker.BreakThresholdMinor * 100) + "%")),
                major.Count == 0 ? "preserve routines" : "get_pawn detail=needs for the affected pawns; fix the cheapest causal need/thought first and schedule a 2,500-tick recheck; do not default to construction or unrestricted drugs"));
            var penned = map.mapPawns.SpawnedColonyAnimals.Where(p => AnimalPenUtility.NeedsToBeManagedByRope(p)).ToList();
            var penBlocked = new List<string>();
            foreach (var p in penned)
            {
                var marker = AnimalPenUtility.GetCurrentPenOf(p, false);
                if (marker == null) penBlocked.Add(p.LabelShort + ": no current pen");
                else if (marker.PenState?.Unenclosed ?? true) penBlocked.Add(p.LabelShort + ": pen is unenclosed");
            }
            list.Add(Gap("animal_pen", penned.Count == 0 ? "not_applicable" : penBlocked.Count == 0 ? "fulfilled" : "pending",
                penned.Count == 0 ? "no colony animal requires a pen" : penBlocked.Count == 0 ? penned.Count + " pen animal(s) physically in an enclosed pen" : string.Join("; ", penBlocked.Take(4)),
                penBlocked.Count == 0 ? "check feed after enclosure" : "inspect only the named animal/blocker: finish fence/gate/marker, ensure handler access, then recheck the animal's actual currentPen"));
            Production(map, out _, out _, out string productionEvidence, out string productionNext);
            list.Add(Gap("production", string.IsNullOrEmpty(productionEvidence) ? "pending" : "in_progress", productionEvidence ?? "no active bill or research project",
                productionNext ?? "choose one evidenced deficit; inspect an existing bench/blueprint before placing another"));
            return list;
        }

        static void Production(Map map, out string signature, out double measure, out string evidence, out string next)
        {
            signature = ""; measure = 0; evidence = null; next = null;
            var parts = new List<string>();
            try
            {
                var project = Find.ResearchManager?.GetProject();
                if (project != null && !project.IsFinished)
                {
                    float progress = Find.ResearchManager.GetProgress(project);
                    signature += "research:" + project.defName + ";";
                    measure += progress;
                    parts.Add("research " + project.defName + " " + Math.Round(progress) + "/" + Math.Round(project.baseCost));
                }
            }
            catch { }
            int bills = 0, usableBenches = 0;
            try
            {
                foreach (var bench in map.listerBuildings.allBuildingsColonist.OfType<IBillGiver>())
                {
                    var stack = bench.BillStack;
                    if (stack == null) continue;
                    bool usable = false; try { usable = bench.CurrentlyUsableForBills(); } catch { }
                    bool activeOnBench = false;
                    for (int i = 0; i < stack.Count; i++)
                    {
                        var bill = stack[i] as Bill_Production;
                        if (bill == null || bill.suspended) continue;
                        activeOnBench = true;
                        bills++;
                        if (bill.repeatMode == BillRepeatModeDefOf.TargetCount)
                        {
                            signature += "bill:" + (bill.recipe?.defName ?? "?") + ":target:" + bill.targetCount + ";";
                            try { if (bill.recipe.WorkerCounter.CanCountProducts(bill)) measure += bill.recipe.WorkerCounter.CountProducts(bill); } catch { }
                        }
                        else if (bill.repeatMode != BillRepeatModeDefOf.Forever)
                        {
                            signature += "bill:" + (bill.recipe?.defName ?? "?") + ":count;";
                            measure -= bill.repeatCount;
                        }
                    }
                    if (usable && activeOnBench) usableBenches++;
                }
            }
            catch { }
            if (bills > 0) parts.Add(bills + " active bill(s) on " + usableBenches + " currently usable bench(es)");
            if (parts.Count > 0) evidence = string.Join("; ", parts);
            var food = ColonyNutrition.Read(map);
            next = food.Days >= 3 ? "food covers " + food.Days.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " days, so do not add meals by default; verify one needed apparel/ammo/research output, stock target, worker, materials and next check tick"
                : "food is below three days; verify the existing meal chain's bench, ingredients, cook and actual completed output before adding capacity";
        }
        static JsonValue Gap(string need, string state, string evidence, string next) => JsonValue.NewObject()
            .Set("need", need).Set("status", state).Set("evidence", evidence).Set("next", next);

        static string LowestNeed(Pawn p)
        {
            try
            {
                var n = p.needs?.AllNeeds?.Where(x => x != null && !(x is Need_Mood) && x.ShowOnNeedList).OrderBy(x => x.CurLevelPercentage).FirstOrDefault();
                return n == null ? "" : ", lowest need " + n.LabelCap + " " + Math.Round(n.CurLevelPercentage * 100) + "%";
            }
            catch { return ""; }
        }
    }
}
