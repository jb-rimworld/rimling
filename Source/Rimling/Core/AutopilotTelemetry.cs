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
        static int generation = -1;
        static double next;
        public static string RunId { get; private set; }
        public static void Init() => RimlingRuntime.OnSlowUpdate += Poll;
        public static void Reset(string runId = null) { tracked.Clear(); generation = AgentTurnContext.GameGeneration; RunId = runId; next = 0; }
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
                var ce = CombatExtendedAdapter.State(p); if (ce != null) o["ce"] = ce;
                list.Add(o);
            }
            return list;
        }
        public static void Capture(string label)
        {
            if (ToolRegistry.GameBusy() || Current.ProgramState != ProgramState.Playing) return;
            SessionLog.Write("state_sample", o => o.Set("label", label).Set("pawns", Pawns())
                .Set("snapshot", Rimling.Brain.PromptBuilder.Snapshot()));
        }
        static void Poll()
        {
            if (!SessionLog.Enabled || Current.ProgramState != ProgramState.Playing || ToolRegistry.GameBusy()) return;
            if (RimlingMod.Settings?.mode != CompanionMode.Autopilot && RunId == null) return;
            double now = PlanBroker.RealtimeApprox(); if (now < next) return; next = now + 2;
            Capture("sample");
        }
    }
}
