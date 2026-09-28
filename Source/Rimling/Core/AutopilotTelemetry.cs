using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core.Compat;
using RimWorld;
using Verse;

namespace Rimling.Core
{
    [RimlingStartup(94)]
    public static class AutopilotTelemetry
    {
        static readonly Dictionary<int, Pawn> tracked = new Dictionary<int, Pawn>();
        static readonly Dictionary<int, bool> ready = new Dictionary<int, bool>();
        static int generation = -1;
        static double next;
        static double runStartedReal, firstTickMovementReal, observedReal;
        static int runStartedTick, lastTick;
        public static string RunId { get; private set; }
        public static void Init() => RimlingRuntime.OnSlowUpdate += Poll;
        public static void Reset(string runId = null)
        {
            tracked.Clear(); ready.Clear(); generation = AgentTurnContext.GameGeneration; RunId = runId; next = 0;
            runStartedReal = PlanBroker.RealtimeApprox(); firstTickMovementReal = 0; observedReal = 0;
            try { runStartedTick = lastTick = Find.TickManager?.TicksGame ?? 0; } catch { runStartedTick = lastTick = 0; }
            SessionLog.ResetRunCounters();
        }
        public static string RandomState()
        {
            try { return Convert.ToString(typeof(Rand).GetProperty("StateCompressed", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null), System.Globalization.CultureInfo.InvariantCulture); }
            catch { return "unavailable"; }
        }
        public static JsonValue EnvironmentFingerprint()
        {
            var mods = JsonValue.NewArray();
            foreach (var pack in LoadedModManager.RunningModsListForReading)
            {
                var assemblies = JsonValue.NewArray();
                if (pack.assemblies?.loadedAssemblies != null)
                    foreach (var assembly in pack.assemblies.loadedAssemblies)
                        assemblies.Add(JsonValue.NewObject().Set("name", assembly.GetName().Name).Set("mvid", assembly.ManifestModule.ModuleVersionId.ToString()));
                mods.Add(JsonValue.NewObject().Set("packageId", pack.PackageId).Set("assemblies", assemblies));
            }
            return JsonValue.NewObject().Set("modsInLoadOrder", mods).Set("rngState", RandomState());
        }
        public static JsonValue Pawns()
        {
            if (generation != AgentTurnContext.GameGeneration) Reset();
            if (Find.Maps != null)
                foreach (var map in Find.Maps)
                    foreach (var p in map.mapPawns.FreeColonists) tracked[p.thingIDNumber] = p;
            var list = JsonValue.NewArray();
            foreach (var p in tracked.Values.OrderBy(x => x.thingIDNumber))
            {
                var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", p.LabelShort).Set("dead", p.Dead)
                    .Set("spawned", p.Spawned).Set("map", p.MapHeld?.uniqueID ?? -1).Set("downed", p.Downed).Set("drafted", p.Drafted)
                    .Set("weaponId", p.equipment?.Primary?.thingIDNumber ?? -1).Set("weapon", p.equipment?.Primary?.def?.defName ?? "")
                    .Set("violent", !p.WorkTagIsDisabled(WorkTags.Violent)).Set("weaponReady", p.equipment?.Primary != null && CombatExtendedAdapter.Ready(p))
                    .Set("health", Math.Round(p.health.summaryHealth.SummaryHealthPercent, 3)).Set("bleeding", Math.Round(p.health.hediffSet.BleedRateTotal, 3))
                    .Set("job", p.CurJobDef?.defName ?? "").Set("jobTarget", p.CurJob?.targetA.Thing?.thingIDNumber ?? -1);
                try
                {
                    var mood = p.needs?.mood; var breaker = p.mindState?.mentalBreaker;
                    if (mood != null) o.Set("mood", Math.Round(mood.CurLevelPercentage, 3));
                    if (breaker != null) o.Set("breakMinor", Math.Round(breaker.BreakThresholdMinor, 3));
                }
                catch { }
                var ce = CombatExtendedAdapter.State(p); if (ce != null) o["ce"] = ce;
                list.Add(o);
            }
            return list;
        }
        public static void Capture(string label)
        {
            if (ToolRegistry.GameBusy() || Current.ProgramState != ProgramState.Playing) return;
            SessionLog.Write("state_sample", o => o.Set("label", label).Set("pawns", Pawns())
                .Set("telemetry", Metrics()).Set("snapshot", Rimling.Brain.PromptBuilder.Snapshot()));
        }

        static JsonValue Metrics()
        {
            double now = PlanBroker.RealtimeApprox();
            double elapsed = Math.Max(0.001, now - runStartedReal);
            double currentHold = AutopilotState.DangerPauseHold && AutopilotState.OwnedPause && AutopilotState.HoldStartedAt > 0
                ? Math.Max(0, now - AutopilotState.HoldStartedAt) : 0;
            double owned = AutopilotState.TotalOwnedHoldSeconds + currentHold;
            return JsonValue.NewObject().Set("runStartTick", runStartedTick).Set("exactTick", lastTick)
                .Set("tickProgress", lastTick - runStartedTick).Set("observedRealSeconds", Math.Round(observedReal, 1))
                .Set("firstTickMovementSec", firstTickMovementReal > 0 ? Math.Round(firstTickMovementReal - runStartedReal, 1) : -1)
                .Set("ticksPerRealMinute", Math.Round((lastTick - runStartedTick) * 60.0 / elapsed, 1))
                .Set("ownedPauseSeconds", Math.Round(owned, 1)).Set("ownedPauseShare", Math.Round(owned / elapsed, 4))
                .Set("longestOwnedPauseSeconds", Math.Round(Math.Max(AutopilotState.LongestOwnedHoldSeconds, currentHold), 1))
                .Set("pauseReason", AutopilotState.PauseReason ?? "").Set("pauseOwner", AutopilotState.OwnedPause ? "autopilot" : AutopilotState.PlayerPaused ? "player" : "none")
                .Set("haltStartedReal", AutopilotState.HoldStartedAt).Set("haltStartedTick", AutopilotState.HoldStartedTick)
                .Set("dangerRevision", AutopilotState.DangerRevision).Set("incident", AutopilotState.PauseIncident)
                .Set("pauseTarget", AutopilotState.PauseTargetId).Set("dangerBlocked", AutopilotState.DangerBlocked)
                .Set("dangerBlockReason", AutopilotState.DangerBlockReason ?? "").Set("activeTurn", AutopilotState.ActiveTurnId)
                .Set("activeCycle", AutopilotState.ActiveCycle ?? "").Set("wiki_calls", SessionLog.WikiCalls);
        }
        static void Poll()
        {
            if (!SessionLog.Enabled || Current.ProgramState != ProgramState.Playing || ToolRegistry.GameBusy()) return;
            if (RimlingMod.Settings?.mode != CompanionMode.Autopilot && RunId == null) return;
            double now = PlanBroker.RealtimeApprox(); if (now < next) return;
            double prior = next > 0 ? next - 2 : now;
            observedReal += Math.Max(0, now - prior);
            next = now + 2;
            int tick = Find.TickManager?.TicksGame ?? lastTick;
            if (tick > lastTick && firstTickMovementReal <= 0) firstTickMovementReal = now;
            lastTick = tick;
            foreach (var map in Find.Maps)
                foreach (var p in map.mapPawns.FreeColonists)
                {
                    bool isReady = !p.Dead && p.equipment?.Primary != null && CombatExtendedAdapter.Ready(p);
                    if (isReady && (!ready.TryGetValue(p.thingIDNumber, out bool wasReady) || !wasReady))
                        SessionLog.Write("combat_ready", o => o.Set("pawn", p.thingIDNumber).Set("name", p.LabelShort)
                            .Set("sinceRunSeconds", Math.Round(now - runStartedReal, 1)).Set("sinceRunTicks", tick - runStartedTick));
                    ready[p.thingIDNumber] = isReady;
                }
            Capture("sample");
        }
    }
}
