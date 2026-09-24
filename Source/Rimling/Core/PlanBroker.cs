using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Rimling.Core
{
    // Holds mutating calls for player approval when confirmMode == AskFirst.
    // Brain plans: Propose(...) on the main thread, callback on resolve.
    // MCP plans: HoldForApproval(...) from a worker thread; calls of the same agent turn (or of external clients)
    // arriving within 1.5 s join one card.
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
        // turn: the agent turn the call belongs to (null = external MCP client). Holds only join a card of the
        // same turn; the turn's "do all of it" trust accepts without a card; ending the turn declines its card.
        public static bool HoldForApproval(PlannedCall call, ToolCaller caller, int timeoutMs = 180000, AgentTurn turn = null)
        {
            if (RimlingMainThread.IsMainThread) { RLog.Error("PlanBroker.HoldForApproval called on the main thread — refusing (would freeze the game)."); return false; }
            if (turn != null && turn.Ended) return false;
            lock (gate) { if (turn != null && ReferenceEquals(trustTurn, turn)) return true; }
            PendingPlan plan;
            try
            {
                plan = RimlingMainThread.Run(() =>
                {
                    PendingPlan p;
                    lock (gate)
                    {
                        if (turn != null && turn.Ended) return null;   // AgentTurnContext.End marks before it releases
                        double now = RealtimeApprox();
                        if (current != null && current.Decision == null && current.Waiter != null && ReferenceEquals(current.Turn, turn) && now - current.CreatedAt < 1.5)
                        {
                            p = current;
                            p.Calls.Add(call);
                        }
                        else
                        {
                            if (current != null && current.Decision == null) ResolveInternal(false);
                            p = current = new PendingPlan { Id = "p" + (++seq), Caller = caller, CreatedAt = now, Waiter = new ManualResetEventSlim(false), Turn = turn };
                            p.Calls.Add(call);
                            onResolved = null;
                        }
                    }
                    RaiseChanged();
                    return p;
                }, 15000);
            }
            catch (Exception e) { RLog.Exception("plan hold", e); return false; }
            if (plan == null) return false;
            bool signalled = plan.Waiter.Wait(timeoutMs);
            if (!signalled) { lock (gate) { if (plan.Decision == null) plan.Decision = false; } RimlingMainThread.Enqueue(RaiseChanged); }
            return plan.Decision == true;   // a turn that ended meanwhile is refused again right before execution
        }

        // The agent turn whose MCP holds the player approved with "do all of it" (only that turn, only while it runs).
        static AgentTurn trustTurn;
        public static void EndTrust() { lock (gate) trustTurn = null; }

        // Any thread. The agent turn ended (finished, cancelled, superseded): decline its pending card so the waiting
        // MCP request returns without acting, and drop its trust.
        public static void ReleaseTurn(AgentTurn turn)
        {
            if (turn == null) return;
            bool changed = false;
            lock (gate)
            {
                if (ReferenceEquals(trustTurn, turn)) trustTurn = null;
                if (current != null && current.Decision == null && current.Waiter != null && ReferenceEquals(current.Turn, turn))
                {
                    ResolveInternal(false);
                    changed = true;
                }
            }
            if (!changed) return;
            if (RimlingMainThread.IsMainThread) RaiseChanged();
            else RimlingMainThread.Enqueue(RaiseChanged);
        }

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
                // "Do all of it" on an MCP card trusts the rest of that agent turn only (never other clients).
                if (p.AcceptAll && p.Waiter != null && p.Turn != null && !p.Turn.Ended) trustTurn = p.Turn;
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

        // Declines any pending plan and forgets it. Its callback fires with Decision=false, except when the plan is
        // dropped because the game changed (load, new game, main menu): then nobody declined it, so the owner must
        // not treat it as the player's answer (e.g. start a follow-up model call for the old game); it only sees
        // the plan disappear through Changed.
        public static void Clear(bool gameChanged = false)
        {
            Action<PendingPlan> cb = null; PendingPlan p = null;
            lock (gate)
            {
                if (current != null && current.Decision == null) { p = current; cb = onResolved; ResolveInternal(false); }
                current = null;
                trustTurn = null;
            }
            if (!gameChanged) { try { cb?.Invoke(p); } catch (Exception e) { RLog.Exception("plan callback", e); } }
            RaiseChanged();
        }

        static void RaiseChanged() { try { Changed?.Invoke(); } catch (Exception e) { RLog.Exception("plan changed", e); } }

        // Time.realtimeSinceStartup is main-thread only; use a monotonic clock that works everywhere.
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        public static double RealtimeApprox() => clock.Elapsed.TotalSeconds;
    }
}
