using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Rimling.Core
{
    // Holds mutating calls for player approval when confirmMode == AskFirst.
    // Brain plans: Propose(...) on the main thread, callback on resolve.
    // MCP plans: HoldForApproval(...) from a worker thread; calls arriving within 1.5 s join one card.
    public static class PlanBroker
    {
        static PendingPlan current;
        static Action<PendingPlan> onResolved;
        static readonly object gate = new object();
        static int seq;
        public static event Action Changed;          // raised on main thread

        public static PendingPlan Current { get { lock (gate) return current; } }

        public static bool NeedsApproval(ToolDef def, ToolCaller caller)
        {
            var s = RimlingMod.Settings;
            if (def == null || !def.Mutates) return false;
            if (caller == ToolCaller.User) return false;
            if (caller == ToolCaller.Autopilot) return false; // autopilot is an explicit opt-in to act
            return s != null && s.confirmMode == ConfirmMode.AskFirst;
        }

        // MAIN THREAD
        public static PendingPlan Propose(List<PlannedCall> calls, ToolCaller caller, string summary, Action<PendingPlan> resolved)
        {
            lock (gate)
            {
                if (current != null && current.Decision == null) ResolveInternal(false); // replace stale plan
                current = new PendingPlan { Id = "p" + (++seq), Calls = calls, Caller = caller, Summary = summary, CreatedAt = RealtimeApprox() };
                onResolved = resolved;
            }
            RaiseChanged();
            return current;
        }

        // WORKER THREAD. Returns true if accepted.
        public static bool HoldForApproval(PlannedCall call, ToolCaller caller, int timeoutMs = 180000)
        {
            PendingPlan plan;
            lock (gate)
            {
                double now = RealtimeApprox();
                if (current != null && current.Decision == null && current.Waiter != null && now - current.CreatedAt < 1.5)
                {
                    plan = current;
                    plan.Calls.Add(call);
                }
                else
                {
                    if (current != null && current.Decision == null) ResolveInternal(false);
                    plan = current = new PendingPlan { Id = "p" + (++seq), Caller = caller, CreatedAt = now, Waiter = new ManualResetEventSlim(false) };
                    plan.Calls.Add(call);
                    onResolved = null;
                }
            }
            RimlingMainThread.Enqueue(RaiseChanged);
            bool signalled = plan.Waiter.Wait(timeoutMs);
            if (!signalled) { lock (gate) { if (plan.Decision == null) plan.Decision = false; } RimlingMainThread.Enqueue(RaiseChanged); }
            return plan.Decision == true;
        }

        // MAIN THREAD (UI buttons)
        public static void Resolve(bool accept)
        {
            Action<PendingPlan> cb;
            PendingPlan p;
            lock (gate)
            {
                p = current;
                if (p == null || p.Decision != null) return;
                cb = onResolved;
                ResolveInternal(accept);
            }
            try { cb?.Invoke(p); } catch (Exception e) { RLog.Exception("plan callback", e); }
            RaiseChanged();
        }

        static void ResolveInternal(bool accept)
        {
            if (current == null) return;
            current.Decision = accept;
            try { current.Waiter?.Set(); } catch { }
            onResolved = null;
        }

        public static void Clear() { lock (gate) { if (current != null && current.Decision == null) ResolveInternal(false); current = null; } RaiseChanged(); }

        static void RaiseChanged() { try { Changed?.Invoke(); } catch (Exception e) { RLog.Exception("plan changed", e); } }

        // Time.realtimeSinceStartup is main-thread only; use a monotonic clock that works everywhere.
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        public static double RealtimeApprox() => clock.Elapsed.TotalSeconds;
    }
}
