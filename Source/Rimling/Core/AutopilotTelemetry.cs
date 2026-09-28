using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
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
        static readonly Dictionary<int, int> patientSinceTick = new Dictionary<int, int>();
        static readonly Dictionary<int, string> patientStatus = new Dictionary<int, string>();
        static int generation = -1;
        static double next;
        static double runStartedReal, firstTickMovementReal, observedReal;
        static int runStartedTick, lastTick;
        static double lastRateReal, currentTps, requestedSpeedAt;
        static int lastRateTick;
        static string requestedSpeed = "unknown", requestedSpeedSource = "";
        public static string RunId { get; private set; }
        public static void Init() => RimlingRuntime.OnSlowUpdate += Poll;
        public static void Reset(string runId = null)
        {
            tracked.Clear(); ready.Clear(); patientSinceTick.Clear(); patientStatus.Clear(); generation = AgentTurnContext.GameGeneration; RunId = runId; next = 0;
            runStartedReal = PlanBroker.RealtimeApprox(); firstTickMovementReal = 0; observedReal = 0;
            try { runStartedTick = lastTick = Find.TickManager?.TicksGame ?? 0; } catch { runStartedTick = lastTick = 0; }
            lastRateReal = runStartedReal; lastRateTick = lastTick; currentTps = 0;
            try { requestedSpeed = Find.TickManager?.CurTimeSpeed.ToString() ?? "unknown"; } catch { requestedSpeed = "unknown"; }
            requestedSpeedAt = runStartedReal; requestedSpeedSource = "run_start";
            SessionLog.ResetRunCounters();
        }
        public static void NoteRequestedSpeed(TimeSpeed speed, string source)
        {
            requestedSpeed = speed.ToString();
            requestedSpeedSource = source ?? "";
            requestedSpeedAt = PlanBroker.RealtimeApprox();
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
                        assemblies.Add(JsonValue.NewObject().Set("name", assembly.GetName().Name).Set("version", assembly.GetName().Version?.ToString())
                            .Set("mvid", assembly.ManifestModule.ModuleVersionId.ToString()));
                mods.Add(JsonValue.NewObject().Set("packageId", pack.PackageId).Set("declaredVersion", DeclaredVersion(pack))
                    .Set("assemblies", assemblies));
            }
            var environment = JsonValue.NewObject().Set("modsInLoadOrder", mods).Set("rngState", RandomState())
                .Set("contentFingerprintStatus", "not_collected_runtime");
            var configs = JsonValue.NewObject();
            try
            {
                // Hash only: settings may contain credentials. No file content or absolute path enters the trace.
                string folder = GenFilePaths.ConfigFolderPath;
                if (!Directory.Exists(folder)) environment.Set("configStatus", "missing_directory");
                else
                {
                    foreach (string path in Directory.GetFiles(folder, "Mod_*.xml").OrderBy(p => p, StringComparer.Ordinal))
                        using (var sha = SHA256.Create())
                        using (var stream = File.OpenRead(path))
                            configs.Set(Path.GetFileName(path), BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant());
                    environment.Set("configStatus", "complete");
                }
            }
            catch (Exception e) { environment.Set("configStatus", "unavailable").Set("configError", e.GetType().Name); }
            environment["modSettingsHashes"] = configs;
            return environment;
        }
        static string DeclaredVersion(ModContentPack pack)
        {
            // RimWorld has no universal mod release version. Read an advertised metadata property if present;
            // absence stays null. Assembly versions and MVIDs above identify actual loaded code independently.
            try
            {
                var metadata = pack.ModMetaData;
                foreach (string name in new[] { "ModVersion", "Version" })
                {
                    var prop = metadata?.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                    if (prop != null && prop.GetIndexParameters().Length == 0)
                    {
                        var value = prop.GetValue(metadata, null);
                        if (value is string || value is Version) return value.ToString();
                    }
                }
            }
            catch { }
            return null;
        }
        public static JsonValue Pawns()
        {
            if (generation != AgentTurnContext.GameGeneration) Reset();
            if (Find.Maps != null)
                foreach (var map in Find.Maps)
                {
                    foreach (var p in map.mapPawns.FreeColonists) tracked[p.thingIDNumber] = p;
                    foreach (var p in map.mapPawns.SpawnedColonyAnimals) tracked[p.thingIDNumber] = p;
                }
            var list = JsonValue.NewArray();
            foreach (var p in tracked.Values.OrderBy(x => x.thingIDNumber))
            {
                var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", p.LabelShort).Set("dead", p.Dead)
                    .Set("kind", p.RaceProps?.Animal == true ? "animal" : "colonist")
                    .Set("spawned", p.Spawned).Set("map", p.MapHeld?.uniqueID ?? -1).Set("downed", p.Downed).Set("drafted", p.Drafted)
                    .Set("weaponId", p.equipment?.Primary?.thingIDNumber ?? -1).Set("weapon", p.equipment?.Primary?.def?.defName ?? "")
                    .Set("violent", !p.WorkTagIsDisabled(WorkTags.Violent)).Set("weaponReady", p.equipment?.Primary != null && CombatExtendedAdapter.Ready(p))
                    .Set("health", Math.Round(p.health.summaryHealth.SummaryHealthPercent, 3)).Set("bleeding", Math.Round(p.health.hediffSet.BleedRateTotal, 3))
                    .Set("job", p.CurJobDef?.defName ?? "").Set("jobTarget", p.CurJob?.targetA.Thing?.thingIDNumber ?? -1);
                try { if (p.Drafted && p.drafter != null) o.Set("fireAtWill", p.drafter.FireAtWill); } catch { }
                try
                {
                    if (p.playerSettings?.SupportsAllowedAreas == true)
#if RW15_OR_NEWER
                        o.Set("allowedArea", p.playerSettings.AreaRestrictionInPawnCurrentMap?.Label ?? "unrestricted");
#else
                        o.Set("allowedArea", p.playerSettings.AreaRestriction?.Label ?? "unrestricted");
#endif
                }
                catch { }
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
            double currentHold = AutopilotState.DangerPauseHold && (AutopilotState.OwnedPause || AutopilotState.EventPause) && AutopilotState.HoldStartedAt > 0
                ? Math.Max(0, now - AutopilotState.HoldStartedAt) : 0;
            double owned = AutopilotState.TotalOwnedHoldSeconds + currentHold;
            var tm = Find.TickManager;
            return JsonValue.NewObject().Set("runStartTick", runStartedTick).Set("exactTick", lastTick)
                .Set("tickProgress", lastTick - runStartedTick).Set("observedRealSeconds", Math.Round(observedReal, 1))
                .Set("firstTickMovementSec", firstTickMovementReal > 0 ? Math.Round(firstTickMovementReal - runStartedReal, 1) : -1)
                .Set("ticksPerRealMinute", Math.Round((lastTick - runStartedTick) * 60.0 / elapsed, 1))
                .Set("actualTps", Math.Round(currentTps, 1)).Set("requestedSpeed", requestedSpeed)
                .Set("requestedSpeedSource", requestedSpeedSource).Set("requestedSpeedAgeSec", Math.Round(Math.Max(0, now - requestedSpeedAt), 1))
                .Set("actualSpeed", tm?.CurTimeSpeed.ToString() ?? "unknown").Set("paused", tm?.Paused ?? true)
                .Set("llmBusy", Rimling.Brain.BrainModule.Service?.Busy ?? false)
                .Set("ownedPauseSeconds", Math.Round(owned, 1)).Set("ownedPauseShare", Math.Round(owned / elapsed, 4))
                .Set("longestOwnedPauseSeconds", Math.Round(Math.Max(AutopilotState.LongestOwnedHoldSeconds, currentHold), 1))
                .Set("pauseReason", AutopilotState.PauseReason ?? "").Set("pauseOwner", AutopilotState.PauseOwner)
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
            double rateSeconds = now - lastRateReal;
            if (rateSeconds > 0.05) currentTps = Math.Max(0, tick - lastRateTick) / rateSeconds;
            lastRateReal = now; lastRateTick = tick;
            lastTick = tick;
            foreach (var map in Find.Maps)
            {
                foreach (var p in map.mapPawns.FreeColonists)
                {
                    tracked[p.thingIDNumber] = p;
                    bool isReady = !p.Dead && p.equipment?.Primary != null && CombatExtendedAdapter.Ready(p);
                    if (isReady && (!ready.TryGetValue(p.thingIDNumber, out bool wasReady) || !wasReady))
                        SessionLog.Write("combat_ready", o => o.Set("pawn", p.thingIDNumber).Set("name", p.LabelShort)
                            .Set("sinceRunSeconds", Math.Round(now - runStartedReal, 1)).Set("sinceRunTicks", tick - runStartedTick));
                    ready[p.thingIDNumber] = isReady;
                }
            }
            // Keep observing known patients after death or transfer; FreeColonists no longer contains the dead.
            foreach (var p in tracked.Values.Where(p => p.RaceProps?.Animal != true))
            {
                float bleeding = p.health?.hediffSet?.BleedRateTotal ?? 0;
                bool needsTend = p.health?.HasHediffsNeedingTend() == true;
                bool critical = !p.Dead && (p.Downed || bleeding >= 0.15f);
                if (critical && !patientSinceTick.ContainsKey(p.thingIDNumber)) patientSinceTick[p.thingIDNumber] = tick;
                if (!patientSinceTick.TryGetValue(p.thingIDNumber, out int since)) continue;
                bool secured = !p.Dead && p.health != null && bleeding <= 0 && !needsTend;
                string status = p.Dead ? "failed_dead" : secured ? "stabilized_and_tended" : p.InBed() ? "in_bed_needs_care" : "needs_care";
                if (!patientStatus.TryGetValue(p.thingIDNumber, out var previous) || previous != status)
                    SessionLog.Write(secured ? "patient_secured" : "patient_status", o => o.Set("pawn", p.thingIDNumber).Set("name", p.LabelShort)
                        .Set("status", status).Set("runningTicks", Math.Max(0, tick - since)).Set("bleeding", Math.Round(bleeding, 3)).Set("needsTend", needsTend));
                patientStatus[p.thingIDNumber] = status;
                if (p.Dead || secured) patientSinceTick.Remove(p.thingIDNumber);
            }
            Capture("sample");
        }
    }
}
