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
    // Main-thread, bounded and save-local. Only RimWorld's native end event proves completion.
    public static class PawnOrderTracker
    {
        static List<SavedNativeOrder> orders = new List<SavedNativeOrder>();
        static GameComponent_Rimling component;
        static int generation = -1;
        static int Tick => Find.TickManager?.TicksGame ?? 0;
        // Order outcomes enter the saved event inbox only for a running autopilot; chat turns query order status themselves.
        static bool Inbox => component != null && Rimling.Brain.BrainModule.Service?.Modes.AutopilotRunning == true;

        static void Refresh()
        {
            AgentTurnContext.RefreshGameGeneration();
            var current = GameComponent_Rimling.Get();
            if (generation != AgentTurnContext.GameGeneration || !ReferenceEquals(component, current)) Bind(current);
        }
        public static void Bind(GameComponent_Rimling owner)
        {
            component = owner;
            generation = AgentTurnContext.GameGeneration;
            orders = owner?.nativeOrders ?? new List<SavedNativeOrder>();
            orders.RemoveAll(x => x == null);
            if (owner == null) return;
            if (orders.Count > 256) orders.RemoveRange(0, orders.Count - 256);
            owner.nativeOrderSeq = Math.Max(owner.nativeOrderSeq, orders.Count == 0 ? 0 : orders.Max(x => x.Id));
            foreach (var o in orders)
            {
                o.Generation = generation;
                o.LiveJob = FindJob(o);
                Reconcile(o, "Saved order rebound after game load; native job end was not observed.");
                if (o.FollowUpState == "pending after successful equip")
                {
                    o.FollowUpState = "blocked: game loaded before follow-up was observed; inspect equipment/inventory before issuing another order";
                    LogFollowUp(o);
                }
            }
        }
        static Job FindJob(SavedNativeOrder o)
        {
            if (o.Pawn?.jobs == null || o.JobLoadId < 0) return null;
            bool Matches(Job j) => j != null && j.loadID == o.JobLoadId && j.def?.defName == o.JobDef;
            if (Matches(o.Pawn.CurJob)) return o.Pawn.CurJob;
            return o.Pawn.jobs.jobQueue?.Select(x => x.job).FirstOrDefault(Matches);
        }
        public static void Poll()
        {
            Refresh();
            foreach (var o in orders.Where(x => NativeOrderRules.Active(x.Status)).ToList()) Reconcile(o);
        }
        static void Reconcile(SavedNativeOrder o, string missingReason = null)
        {
            if (!NativeOrderRules.Active(o.Status)) return;
            bool current = o.LiveJob != null && o.Pawn?.CurJob == o.LiveJob;
            bool queued = o.LiveJob != null && o.Pawn?.jobs?.jobQueue?.Contains(o.LiveJob) == true;
            string next = NativeOrderRules.Reconcile(o.Status, current, queued);
            if (next == o.Status) return;
            SetStatus(o, next, next == "unknown" ? missingReason ?? "Job no longer active or queued; completion unobserved." : next == "in_progress" ? "Native job is current." : "Native job is queued.");
            if (next == "unknown") o.LiveJob = null;
        }
        static void SetStatus(SavedNativeOrder o, string status, string reason)
        {
            string old = o.Status;
            o.Status = status; o.Reason = reason; o.UpdatedTick = Tick;
            SessionLog.Write("pawn_order_status", x => x.Set("oldStatus", old).Set("newStatus", status).Set("data", Data(o)));
            if (Inbox)
                Rimling.Brain.ColonyOperations.Enqueue(component, "native-order:" + o.Id,
                    "Order " + o.Id + " " + o.Action + ": " + status + ". " + reason, o.MapId, status == "blocked" || status == "unknown" ? 2 : 1);
        }
        public static ToolResult Existing(Pawn p, string action, Thing target)
        {
            Refresh();
            var o = orders.LastOrDefault(x => x.Pawn == p && x.Action == action && x.Target == target && NativeOrderRules.Active(x.Status));
            if (o == null) return null;
            Reconcile(o);
            if (!NativeOrderRules.Active(o.Status)) return null;
            var r = ToolResult.NoChange("Order already active; query status instead of reissuing.", Data(o)); r.Status = o.Status; return r;
        }
        public static ToolResult Accept(Pawn p, Job job, string action, Thing target, bool drafted = false, bool withAmmo = false, int ammoCount = 30)
        {
            Refresh();
            if (component == null || p == null || job == null) return ToolResult.Fail("stale_state", "No active game/pawn/native job for order tracking.");
            var o = new SavedNativeOrder { Id = ++component.nativeOrderSeq, Generation = generation, Tick = Tick, UpdatedTick = Tick,
                Pawn = p, PawnId = p.thingIDNumber, Target = target, TargetId = target?.thingIDNumber ?? -1, MapId = p.MapHeld?.uniqueID ?? -1,
                LiveJob = job, JobLoadId = job.loadID, JobDef = job.def?.defName, Action = action, DraftedForTend = drafted,
                WithAmmo = withAmmo, AmmoCount = Math.Max(1, Math.Min(200, ammoCount)) };
            orders.Add(o);
            if (orders.Count > 256)
            {
                bool PendingFollowUp(SavedNativeOrder x) => x.FollowUpState == "pending after successful equip";
                var old = orders.FirstOrDefault(x => !NativeOrderRules.Active(x.Status) && !PendingFollowUp(x))
                    ?? orders.FirstOrDefault(x => x != o && !PendingFollowUp(x)) ?? orders[0];
                if (NativeOrderRules.Active(old.Status)) SetStatus(old, "unknown", "Order tracking evicted from bounded save history; inspect live state.");
                orders.Remove(old);
            }
            SessionLog.Write("pawn_order", x => x.Set("data", Data(o)));
            Reconcile(o);
            var r = ToolResult.Success("Native order accepted; wait for its outcome before claiming completion." +
                (withAmmo ? " A compatible-ammo pickup will be resolved and queued only after equip succeeds." : ""), Data(o));
            r.Status = o.Status;
            var owner = component; int issuedGeneration = generation;
            r.WithUndo(() => { Refresh(); if (ReferenceEquals(component, owner) && generation == issuedGeneration) Query(o.Id, true); }, "Rimling.Auto3.CancelOrder".Translate().Resolve());
            return r;
        }
        public static ToolResult Query(int id, bool cancel)
        {
            Refresh();
            var o = orders.FirstOrDefault(x => x.Id == id);
            if (o == null) return ToolResult.Fail("stale_state", "Order unknown in this save (or expired from the bounded history).");
            Reconcile(o);
            if (cancel && o.LiveJob != null && o.Pawn?.jobs?.jobQueue?.Contains(o.LiveJob) == true)
            {
                o.Pawn.jobs.jobQueue.RemoveAll(o.Pawn, j => j == o.LiveJob); o.LiveJob = null;
                SetStatus(o, "superseded", "Queued order cancelled.");
                SessionLog.Write("pawn_order_end", x => x.Set("data", Data(o)));
                return ToolResult.Success("Queued order cancelled.", Data(o)).WithChange("Rimling.Auto3.OrderCancelled".Translate(o.Pawn.LabelShort).Resolve());
            }
            if (cancel && o.LiveJob != null && o.Pawn?.CurJob == o.LiveJob)
            {
                o.Pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                if (NativeOrderRules.Active(o.Status)) { SetStatus(o, "superseded", "Active order cancellation requested; native outcome not observed."); o.LiveJob = null; }
                var r = ToolResult.Success("Active job cancelled; completed effects are not undone.", Data(o));
                r.WithChange("Rimling.Auto3.OrderCancelled".Translate(o.Pawn.LabelShort).Resolve()); return r;
            }
            var result = ToolResult.NoChange(cancel ? "Order is no longer active; no change made." : "Order status.", Data(o));
            result.Status = o.Status; return result;
        }
        static JsonValue Data(SavedNativeOrder o) => JsonValue.NewObject().Set("order_id", o.Id).Set("pawn", o.PawnId).Set("action", o.Action)
            .Set("target", o.TargetId).Set("status", o.Status).Set("reason", o.Reason ?? "")
            .Set("issued_tick", o.Tick).Set("updated_tick", o.UpdatedTick).Set("generation", o.Generation).Set("map", o.MapId)
            .Set("native_job_load_id", o.JobLoadId).Set("native_job_def", o.JobDef ?? "")
            .Set("with_ammo", o.WithAmmo).Set("follow_up_order_id", o.FollowUpOrderId).Set("follow_up", o.FollowUpState ?? "");

        static bool CanFollowUp(SavedNativeOrder order, GameComponent_Rimling owner, int issuedGeneration)
        {
            Refresh();
            return NativeOrderRules.FollowUpAllowed(ReferenceEquals(component, owner), issuedGeneration, generation,
                order?.Pawn != null && !order.Pawn.Dead && !order.Pawn.Downed && order.Pawn.Spawned);
        }
        static void LogFollowUp(SavedNativeOrder parent)
        {
            parent.UpdatedTick = Tick;
            SessionLog.Write("pawn_order_followup", x => x.Set("parent", parent.Id).Set("child", parent.FollowUpOrderId).Set("status", parent.FollowUpState));
            if (Inbox && parent.FollowUpState != "pending after successful equip")
                Rimling.Brain.ColonyOperations.Enqueue(component, "native-order-followup:" + parent.Id,
                    "Order " + parent.Id + " follow-up: " + parent.FollowUpState, parent.MapId, parent.FollowUpState?.StartsWith("blocked") == true ? 2 : 1);
        }
        static void QueueAmmoAfterEquip(SavedNativeOrder parent, GameComponent_Rimling owner, int issuedGeneration)
        {
            Refresh();
            if (!ReferenceEquals(component, owner) || generation != issuedGeneration) return; // never mutate across loads
            if (!CanFollowUp(parent, owner, issuedGeneration)) { parent.FollowUpState = "blocked: pawn unavailable"; LogFollowUp(parent); return; }
            var p = parent.Pawn;
            if (p.equipment?.Primary == null) { parent.FollowUpState = "blocked: equipped weapon unavailable"; LogFollowUp(parent); return; }
            try
            {
                var ammo = p.Map.listerThings.AllThings.Where(t => t != null && t.Spawned && !t.Position.Fogged(p.Map) &&
                    !t.IsForbidden(p) && CombatExtendedAdapter.IsCompatibleAmmo(p, t.def) &&
                    p.CanReserveAndReach(t, PathEndMode.ClosestTouch, Danger.Some))
                    .OrderBy(t => t.Position.DistanceToSquared(p.Position)).FirstOrDefault();
                if (ammo == null) { parent.FollowUpState = "blocked: no reachable compatible ammunition"; LogFollowUp(parent); return; }
                int count = Math.Min(parent.AmmoCount, ammo.stackCount);
                while (count > 0 && !CombatExtendedAdapter.CanCarry(p, ammo, count)) count--;
                if (count < 1) { parent.FollowUpState = "blocked: compatible ammunition exceeds CE capacity"; LogFollowUp(parent); return; }
                var job = JobMaker.MakeJob(JobDefOf.TakeInventory, ammo); job.count = count; job.playerForced = true;
                if (!p.jobs.TryTakeOrderedJob(job, JobTag.Misc, requestQueueing: true))
                { parent.FollowUpState = "blocked: native job system refused ammo pickup"; LogFollowUp(parent); return; }
                var child = Accept(p, job, "take", ammo);
                parent.FollowUpOrderId = child.Data?.GetInt("order_id") ?? 0;
                parent.FollowUpState = child.Ok ? "accepted after equip" : "blocked: " + child.Text;
                LogFollowUp(parent);
            }
            catch (Exception e) { parent.FollowUpState = "blocked: " + e.Message; LogFollowUp(parent); }
        }
        internal static void Ending(Job job, JobCondition condition)
        {
            if (job == null) return;
            Refresh();
            foreach (var o in orders.Where(x => x.LiveJob == job && x.JobLoadId == job.loadID && NativeOrderRules.Active(x.Status)).ToList())
            {
                SetStatus(o, NativeOrderRules.EndStatus(condition == JobCondition.Succeeded, condition == JobCondition.InterruptForced), condition.ToString());
                o.LiveJob = null;
                SessionLog.Write("pawn_order_end", x => x.Set("data", Data(o)));
                var owner = component; int issuedGeneration = generation;
                if (o.WithAmmo && o.Action == "equip" && condition == JobCondition.Succeeded)
                {
                    o.FollowUpState = "pending after successful equip"; LogFollowUp(o);
                    RimlingMainThread.Enqueue(() => QueueAmmoAfterEquip(o, owner, issuedGeneration));
                }
                // Avoid recursively interrupting a replacing job; verify generation again on the delayed callback.
                if (o.DraftedForTend && condition == JobCondition.Succeeded)
                    RimlingMainThread.Enqueue(() => { if (CanFollowUp(o, owner, issuedGeneration) && o.Pawn.Drafted && (o.Pawn.CurJob == null || o.Pawn.CurJobDef == JobDefOf.Wait_Combat) && !Rimling.Brain.CombatWatcher.AnyFight) o.Pawn.drafter.Drafted = false; });
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
    static class Patch_AutopilotOrderEnd
    {
        static void Prefix(Pawn_JobTracker __instance, JobCondition condition) => PawnOrderTracker.Ending(__instance.curJob, condition);
    }
}
