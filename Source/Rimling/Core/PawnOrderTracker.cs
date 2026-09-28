using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Rimling.Core.Compat;

namespace Rimling.Core
{
    // Main-thread, bounded and game-local. Job end conditions come from RimWorld, not from an LLM claim.
    public static class PawnOrderTracker
    {
        sealed class Order
        {
            public int Id, Generation, Tick;
            public Pawn Pawn;
            public Job Job;
            public Thing Target;
            public string Action, Status = "accepted", Reason;
            public bool DraftedForTend;
            public bool WithAmmo;
            public int AmmoCount, FollowUpOrderId;
            public string FollowUpState;
        }
        static readonly List<Order> orders = new List<Order>();
        static int seq, generation = -1;
        static void Refresh()
        {
            if (generation == AgentTurnContext.GameGeneration) return;
            orders.Clear(); generation = AgentTurnContext.GameGeneration;
        }
        public static ToolResult Existing(Pawn p, string action, Thing target)
        {
            Refresh();
            var o = orders.LastOrDefault(x => x.Pawn == p && x.Action == action && x.Target == target &&
                (x.Status == "accepted" || x.Status == "in_progress"));
            if (o == null) return null;
            Data(o);
            if (o.Status != "accepted" && o.Status != "in_progress") return null;
            return ToolResult.NoChange("Order already active; query status instead of reissuing.", Data(o));
        }
        public static ToolResult Accept(Pawn p, Job job, string action, Thing target, bool drafted = false, bool withAmmo = false, int ammoCount = 30)
        {
            Refresh();
            var o = new Order { Id = ++seq, Generation = generation, Tick = Find.TickManager.TicksGame,
                Pawn = p, Job = job, Action = action, Target = target, DraftedForTend = drafted,
                WithAmmo = withAmmo, AmmoCount = Math.Max(1, Math.Min(200, ammoCount)) };
            orders.Add(o);
            if (orders.Count > 256) orders.RemoveAt(0);
            SessionLog.Write("pawn_order", x => x.Set("data", Data(o)));
            var r = ToolResult.Success("Native order accepted; wait for its outcome before claiming completion." +
                (withAmmo ? " A compatible-ammo pickup will be resolved and queued only after equip succeeds." : ""), Data(o));
            r.Status = "accepted";
            r.WithUndo(() => Query(o.Id, true), "Rimling.Auto3.CancelOrder".Translate().Resolve());
            return r;
        }
        public static ToolResult Query(int id, bool cancel)
        {
            Refresh();
            var o = orders.FirstOrDefault(x => x.Id == id);
            if (o == null) return ToolResult.Fail("stale_state", "Order unknown in this game (or expired from the bounded history).");
            Data(o);
            if (cancel && o.Job != null && o.Pawn.jobs.jobQueue.Contains(o.Job))
            { o.Pawn.jobs.jobQueue.RemoveAll(o.Pawn, j => j == o.Job); o.Status = "superseded"; o.Reason = "Queued order cancelled."; o.Job = null; return ToolResult.Success("Queued order cancelled.", Data(o)).WithChange("Rimling.Auto3.OrderCancelled".Translate(o.Pawn.LabelShort).Resolve()); }
            if (cancel && o.Job != null && o.Pawn.CurJob == o.Job)
            {
                o.Pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                var r = ToolResult.Success("Active job cancelled; completed effects are not undone.", Data(o));
                r.WithChange("Rimling.Auto3.OrderCancelled".Translate(o.Pawn.LabelShort).Resolve()); return r;
            }
            if (cancel && o.Status == "accepted") return ToolResult.Fail("blocked", "Order is queued; wait until active before cancelling this job specifically.");
            var result = ToolResult.NoChange(cancel ? "Order is no longer active." : "Order status.", Data(o));
            result.Status = o.Status; return result;
        }
        static JsonValue Data(Order o)
        {
            if ((o.Status == "accepted" || o.Status == "in_progress") && o.Pawn.CurJob != o.Job && !o.Pawn.jobs.jobQueue.Contains(o.Job))
            { o.Status = "superseded"; o.Reason = "Job no longer active or queued; completion unobserved."; o.Job = null; }
            if (o.Job != null && o.Pawn.CurJob == o.Job && o.Status == "accepted") o.Status = "in_progress";
            return JsonValue.NewObject().Set("order_id", o.Id).Set("pawn", o.Pawn.thingIDNumber).Set("action", o.Action)
                .Set("target", o.Target?.thingIDNumber ?? -1).Set("status", o.Status).Set("reason", o.Reason ?? "")
                .Set("issued_tick", o.Tick).Set("generation", o.Generation).Set("map", o.Pawn.MapHeld?.uniqueID ?? -1)
                .Set("with_ammo", o.WithAmmo).Set("follow_up_order_id", o.FollowUpOrderId).Set("follow_up", o.FollowUpState ?? "");
        }

        static void QueueAmmoAfterEquip(Order parent)
        {
            var p = parent?.Pawn;
            if (p == null || p.Dead || p.Downed || !p.Spawned || p.equipment?.Primary == null)
            { if (parent != null) parent.FollowUpState = "blocked: pawn or equipped weapon unavailable"; return; }
            try
            {
                var ammo = p.Map.listerThings.AllThings.Where(t => t != null && t.Spawned && !t.Position.Fogged(p.Map) &&
                    !t.IsForbidden(p) && CombatExtendedAdapter.IsCompatibleAmmo(p, t.def) &&
                    p.CanReserveAndReach(t, PathEndMode.ClosestTouch, Danger.Some))
                    .OrderBy(t => t.Position.DistanceToSquared(p.Position)).FirstOrDefault();
                if (ammo == null) { parent.FollowUpState = "blocked: no reachable compatible ammunition"; SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("status", parent.FollowUpState)); return; }
                int count = Math.Min(parent.AmmoCount, ammo.stackCount);
                while (count > 0 && !CombatExtendedAdapter.CanCarry(p, ammo, count)) count--;
                if (count < 1) { parent.FollowUpState = "blocked: compatible ammunition exceeds CE capacity"; SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("status", parent.FollowUpState)); return; }
                var job = JobMaker.MakeJob(JobDefOf.TakeInventory, ammo); job.count = count; job.playerForced = true;
                if (!p.jobs.TryTakeOrderedJob(job, JobTag.Misc, requestQueueing: true))
                { parent.FollowUpState = "blocked: native job system refused ammo pickup"; SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("status", parent.FollowUpState)); return; }
                var child = Accept(p, job, "take", ammo);
                parent.FollowUpOrderId = child.Data?.GetInt("order_id") ?? 0;
                parent.FollowUpState = "accepted after equip";
                SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("child", parent.FollowUpOrderId)
                    .Set("status", parent.FollowUpState).Set("ammo", ammo.thingIDNumber).Set("count", count));
            }
            catch (Exception e)
            {
                parent.FollowUpState = "blocked: " + e.Message;
                SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("status", parent.FollowUpState));
            }
        }
        internal static void Ending(Job job, JobCondition condition)
        {
            if (job == null) return;
            Refresh();
            foreach (var o in orders.Where(x => x.Job == job))
            {
                o.Status = condition == JobCondition.Succeeded ? "completed" : condition == JobCondition.InterruptForced ? "superseded" : "blocked";
                o.Reason = condition.ToString();
                o.Job = null;
                SessionLog.Write("pawn_order_end", x => x.Set("data", Data(o)));
                if (o.WithAmmo && o.Action == "equip" && condition == JobCondition.Succeeded)
                {
                    o.FollowUpState = "pending after successful equip";
                    RimlingMainThread.Enqueue(() => QueueAmmoAfterEquip(o));
                }
                // Do not undraft during EndCurrentJob: that can recursively interrupt the replacing job.
                if (o.DraftedForTend && condition == JobCondition.Succeeded)
                    RimlingMainThread.Enqueue(() => { if (o.Pawn.Spawned && o.Pawn.Drafted && (o.Pawn.CurJob == null || o.Pawn.CurJobDef == JobDefOf.Wait_Combat) && !Rimling.Brain.CombatWatcher.AnyFight) o.Pawn.drafter.Drafted = false; });
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
    static class Patch_AutopilotOrderEnd
    {
        static void Prefix(Pawn_JobTracker __instance, JobCondition condition) => PawnOrderTracker.Ending(__instance.curJob, condition);
    }
}
