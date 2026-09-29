using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace Rimling.Core
{
    // Cheap, local stop conditions; does not select targets or teleport pawns.
    [RimlingStartup(94)]
    public static class CombatOrderGuard
    {
        sealed class Guard { public Pawn Pawn; public Thing Target; public Job FirstJob; public float Health; public IntVec3 Centre, FirstCell; public int Radius, Generation; }
        static readonly Dictionary<int, Guard> guards = new Dictionary<int, Guard>();
        public static void Init() => RimlingRuntime.OnSlowUpdate += Poll;
        public static void Track(Pawn p, Thing target, float health, IntVec3 centre, int radius)
        {
            guards[p.thingIDNumber] = new Guard { Pawn = p, Target = target, FirstJob = p.CurJob, Health = health,
                Centre = centre, FirstCell = p.CurJob?.targetA.Cell ?? IntVec3.Invalid, Radius = radius, Generation = AgentTurnContext.GameGeneration };
        }

        static bool TacticalJob(Pawn p)
        {
            var j = p?.CurJob;
            if (j == null) return false;
            return j.def == JobDefOf.AttackStatic || j.def == JobDefOf.AttackMelee || j.def == JobDefOf.Goto ||
                   j.def == JobDefOf.Wait_Combat || (j.playerForced && p.Drafted);
        }

        static bool PatientSecured(Pawn patient, List<Pawn> colonists)
        {
            if (patient.InBed()) return true;
            foreach (var p in colonists)
            {
                var j = p.CurJob;
                if (j == null || j.targetA.Thing != patient) continue;
                if (j.def == JobDefOf.Rescue || j.def == JobDefOf.TendPatient) return true;
            }
            return false;
        }

        // Evidence used by automatic unpause paths. Existing identical jobs and drafted waiting are valid; a new
        // attack order is not required. The check is intentionally conservative around exposed non-fighters and
        // unsecured critical patients.
        public static bool CanAdvance(Map map, out string reason)
        {
            reason = null;
            if (map == null) { reason = "No current colony map."; return false; }
            try
            {
                var colonists = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Dead).ToList();
                var threats = map.mapPawns.AllPawnsSpawned.Where(p => !p.Dead && !p.Downed && !p.Position.Fogged(map) &&
                    p.HostileTo(Faction.OfPlayer) && GenHostility.IsActiveThreatToPlayer(p)).ToList();
                foreach (var patient in colonists.Where(p => p.Downed || p.health.hediffSet.BleedRateTotal >= 0.15f))
                    if (!PatientSecured(patient, colonists)) { reason = patient.LabelShort + " is a critical unsecured patient."; return false; }
                if (threats.Count == 0) return true;

                foreach (var p in colonists.Where(p => !p.Downed && !p.Drafted && (p.WorkTagIsDisabled(WorkTags.Violent) || p.equipment?.Primary == null)))
                {
                    var close = threats.FirstOrDefault(e => e.Position.DistanceTo(p.Position) <= 12f && GenSight.LineOfSight(e.Position, p.Position, map));
                    if (close == null) continue;
                    var j = p.CurJob;
                    bool escaping = j != null && j.def == JobDefOf.Goto && j.targetA.Cell.IsValid &&
                                    j.targetA.Cell.DistanceTo(close.Position) > p.Position.DistanceTo(close.Position);
                    if (!escaping) { reason = p.LabelShort + " is exposed to " + close.LabelShort + " without a safe movement job."; return false; }
                }

                var responders = colonists.Where(p => !p.Downed && p.Drafted && !p.InMentalState &&
                    !p.WorkTagIsDisabled(WorkTags.Violent) && p.equipment?.Primary != null && CombatExtendedAdapter.Ready(p)).ToList();
                if (responders.Count == 0) { reason = "No drafted combat-ready responder."; return false; }
                var idle = responders.FirstOrDefault(p => !TacticalJob(p));
                if (idle != null) { reason = idle.LabelShort + " is drafted and ready but has no valid tactical job or wait."; return false; }
                return true;
            }
            catch (Exception e) { reason = "Combat validation failed: " + e.Message; return false; }
        }
        // Bounded native path inspection, only when issuing an order. No fogged threats or hypothetical damage.
        public static bool SafeRoute(Pawn p, IntVec3 from, LocalTargetInfo target, PathEndMode mode, int maxSteps = 0, bool medical = false)
        {
            try
            {
                using (var path = GameCompat.PlayerOrderPath(p, from, target, mode))
                {
                    if (!path.Found || (maxSteps > 0 && path.NodesReversed.Count - 1 > maxSteps)) return false;
                    var threats = p.Map.mapPawns.AllPawnsSpawned.Where(e => !e.Dead && !e.Downed && !e.Position.Fogged(p.Map) && e.HostileTo(p)).ToList();
                    foreach (var cell in path.NodesReversed)
                    {
                        if (medical && threats.Any(e => e.Position.DistanceTo(cell) < 30 && GenSight.LineOfSight(e.Position, cell, p.Map))) return false;
                        // Automatic ranged repositioning must not cross a nearby enemy it could initially avoid.
                        if (!medical && threats.Any(e => e.Position.DistanceTo(from) > 6 && e.Position.DistanceTo(cell) < 6)) return false;
                    }
                    return true;
                }
            }
            catch { return false; }
        }
        static void Poll()
        {
            if (ToolRegistry.GameBusy()) return;
            foreach (var pair in new List<KeyValuePair<int, Guard>>(guards))
            {
                var g = pair.Value; var p = g.Pawn;
                if (g.Generation != AgentTurnContext.GameGeneration || p.Dead || !p.Spawned || !p.Drafted || g.Target.Destroyed || !g.Target.Spawned)
                { guards.Remove(pair.Key); continue; }
                var job = p.CurJob;
                if (job == null || !((job == g.FirstJob && job.def == JobDefOf.Goto && job.targetA.Cell == g.FirstCell) ||
                    ((job.def == JobDefOf.AttackStatic || job.def == JobDefOf.AttackMelee) && job.targetA.Thing == g.Target)))
                { guards.Remove(pair.Key); continue; }
                if (p.health.summaryHealth.SummaryHealthPercent >= g.Health && (!g.Centre.IsValid || p.Position.DistanceTo(g.Centre) <= g.Radius)) continue;
                guards.Remove(pair.Key);
                p.jobs.jobQueue.RemoveAll(p, j => (j.def == JobDefOf.AttackStatic || j.def == JobDefOf.AttackMelee) && j.targetA.Thing == g.Target);
                p.jobs.EndCurrentJob(JobCondition.InterruptForced);
                bool owned = !Find.TickManager.Paused;
                var modes = Rimling.Brain.BrainModule.Service?.Modes;
                // A backing-off autopilot cannot answer (provider limit): never freeze the game for it.
                bool backingOff = modes != null && modes.BackingOff;
                if (modes?.AutopilotRunning == true && !backingOff && Rimling.Brain.BrainModule.Service.AutopilotBackendReady())
                    AutopilotState.HoldForDanger(false, owned, "combat_order_health_or_boundary", 0, p.thingIDNumber, Find.TickManager?.TicksGame ?? 0);
                if (!backingOff)
                {
                    Find.TickManager.Pause();
                    AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Paused, "combat_order_guard");
                }
                SessionLog.Write("combat_abort", o => o.Set("pawn", p.thingIDNumber).Set("reason", "health_or_hold_boundary"));
                Rimling.Brain.SignalRaiser.Raise(SignalKind.CombatStarted, 3, "A bounded combat order stopped: health or hold-area limit. Recheck and retreat/tend.", new GlobalTargetInfo(p), "Rimling.Auto3.CombatStopped".Translate(p.LabelShort).Resolve());
            }
        }
    }
}
