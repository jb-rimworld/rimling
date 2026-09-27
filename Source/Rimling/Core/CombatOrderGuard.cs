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
                if (Rimling.Brain.BrainModule.Service?.Modes.AutopilotRunning == true && Rimling.Brain.BrainModule.Service.AutopilotBackendReady())
                    AutopilotState.HoldForDanger(false, owned);
                Find.TickManager.Pause();
                SessionLog.Write("combat_abort", o => o.Set("pawn", p.thingIDNumber).Set("reason", "health_or_hold_boundary"));
                Rimling.Brain.SignalRaiser.Raise(SignalKind.CombatStarted, 3, "A bounded combat order stopped: health or hold-area limit. Recheck and retreat/tend.", new GlobalTargetInfo(p), "Rimling.Auto3.CombatStopped".Translate(p.LabelShort).Resolve());
            }
        }
    }
}
