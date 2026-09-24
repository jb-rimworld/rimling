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

        // Snapshot for UI iteration (main thread).
        public static List<PlannedCall> SnapshotCalls()
        {
            lock (gate) return current == null ? new List<PlannedCall>() : new List<PlannedCall>(current.Calls);
        }

        // MAIN THREAD
        public static PendingPlan Propose(List<PlannedCall> calls, ToolCaller caller, string summary, Action<PendingPlan> resolved)
        {
            lock (gate)
            {
                if (current != null && current.Decision == null) { var old = current; var oldCb = onResolved; ResolveInternal(false); if (oldCb != null) RimlingMainThread.Enqueue(() => { try { oldCb(old); } catch (Exception e) { RLog.Exception("plan callback", e); } }); }
                current = new PendingPlan { Id = "p" + (++seq), Calls = calls, Caller = caller, Summary = summary, CreatedAt = RealtimeApprox() };
                onResolved = resolved;
            }
            RaiseChanged();
            return current;
        }

        // WORKER THREAD ONLY. Returns true if accepted. Plans are created/extended on the main thread
        // (so the UI never sees a list being modified concurrently); the worker then waits.
        public static bool HoldForApproval(PlannedCall call, ToolCaller caller, int timeoutMs = 180000)
        {
            if (RimlingMainThread.IsMainThread) { RLog.Error("PlanBroker.HoldForApproval called on the main thread — refusing (would freeze the game)."); return false; }
            lock (gate) { if (mcpTrustUntil > RealtimeApprox()) return true; }
            PendingPlan plan;
            try
            {
                plan = RimlingMainThread.Run(() =>
                {
                    PendingPlan p;
                    lock (gate)
                    {
                        double now = RealtimeApprox();
                        if (current != null && current.Decision == null && current.Waiter != null && now - current.CreatedAt < 1.5)
                        {
                            p = current;
                            p.Calls.Add(call);
                        }
                        else
                        {
                            if (current != null && current.Decision == null) ResolveInternal(false);
                            p = current = new PendingPlan { Id = "p" + (++seq), Caller = caller, CreatedAt = now, Waiter = new ManualResetEventSlim(false) };
                            p.Calls.Add(call);
                            onResolved = null;
                        }
                    }
                    RaiseChanged();
                    return p;
                }, 15000);
            }
            catch (Exception e) { RLog.Exception("plan hold", e); return false; }
            bool signalled = plan.Waiter.Wait(timeoutMs);
            if (!signalled) { lock (gate) { if (plan.Decision == null) plan.Decision = false; } RimlingMainThread.Enqueue(RaiseChanged); }
            return plan.Decision == true;
        }

        // While > now, MCP holds are accepted automatically (player chose "do all of it" for an agent's request).
        static double mcpTrustUntil;
        public static void EndTrust() { lock (gate) mcpTrustUntil = 0; }

        // MAIN THREAD (UI buttons). acceptAll: approve this card AND the rest of the current request.
        public static void Resolve(bool accept, bool acceptAll = false)
        {
            Action<PendingPlan> cb;
            PendingPlan p;
            lock (gate)
            {
                p = current;
                if (p == null || p.Decision != null) return;
                cb = onResolved;
                p.AcceptAll = accept && acceptAll;
                if (p.AcceptAll && p.Waiter != null) mcpTrustUntil = RealtimeApprox() + 300;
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

        // Declines any pending plan (its callback still fires with Decision=false) and forgets it.
        public static void Clear()
        {
            Action<PendingPlan> cb = null; PendingPlan p = null;
            lock (gate)
            {
                if (current != null && current.Decision == null) { p = current; cb = onResolved; ResolveInternal(false); }
                current = null;
            }
            try { cb?.Invoke(p); } catch (Exception e) { RLog.Exception("plan callback", e); }
            RaiseChanged();
        }

        static void RaiseChanged() { try { Changed?.Invoke(); } catch (Exception e) { RLog.Exception("plan changed", e); } }

        // Time.realtimeSinceStartup is main-thread only; use a monotonic clock that works everywhere.
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        public static double RealtimeApprox() => clock.Elapsed.TotalSeconds;
    }
}
