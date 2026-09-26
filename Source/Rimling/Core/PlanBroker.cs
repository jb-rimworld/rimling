using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Rimling.Core
{
    // Holds mutating calls for player approval (settings.approvalMode, see NeedsApproval).
    // Brain plans: Propose(...) on the main thread, callback on resolve.
    // MCP plans: HoldForApproval(...) from a worker thread; calls of the same agent turn (or of external clients)
    // arriving within 1.5 s join one card.
    // Trust: "approve everything for X minutes" (Resolve(accept, trustMinutes) / GrantTrust) lets RIMLING'S OWN brain
    // act without cards for a while: in-process turns (callers Brain/Autopilot) and MCP calls of its own CLI session
    // (AgentToken → bound to an AgentTurn). External MCP clients (normal token, no AgentTurn) never get it.
    public static class PlanBroker
    {
        static PendingPlan current;
        static Action<PendingPlan> onResolved;
        static readonly object gate = new object();
        static int seq;
        public static event Action Changed;          // raised on main thread

        public static PendingPlan Current { get { lock (gate) return current; } }

        // Any thread. Does this call need the player's OK before it runs?
        //   caller: ToolCaller.Brain / Autopilot = Rimling's own brain (in-process, or an MCP call bound to its
        //           AgentTurn: pass turn.Caller); ToolCaller.Mcp = external MCP client; User = the player (never asks).
        //   confirmRequested: the model set the reserved argument "confirm": true (ToolRegistry.StripReserved).
        // Rules: not mutating → no. AlwaysAllow → no. Own brain with active trust → no. Autopilot (an explicit opt-in to
        // act on its own) → never: the player chose to let it play, so no approval cards interrupt it. AlwaysAsk → yes. Auto → only when confirmRequested.
        // apply_actions: callers check its inner items (it is Mutates=true only as a container).
        public static bool NeedsApproval(ToolDef def, ToolCaller caller, bool confirmRequested = false)
        {
            var s = RimlingMod.Settings;
            if (def == null || !def.Mutates) return false;
            if (caller == ToolCaller.User) return false;
            if (s == null) return false;
            var mode = s.approvalMode;
            if (mode == ApprovalMode.AlwaysAllow) return false;
            if (IsOwnBrain(caller) && TrustActive) return false;
            if (caller == ToolCaller.Autopilot) return false;
            if (mode == ApprovalMode.AlwaysAsk) return true;
            return confirmRequested;   // Auto
        }

        // Callers that count as Rimling's own brain for trust (MCP: only calls bound to its AgentTurn, via turn.Caller).
        public static bool IsOwnBrain(ToolCaller caller) => caller == ToolCaller.Brain || caller == ToolCaller.Autopilot;

        // ---------- time-limited trust ----------

        static double trustUntil;     // RealtimeApprox seconds; 0 = none

        // Any thread. Seconds left of "approve everything" for Rimling's own brain (0 = none).
        public static double TrustSecondsLeft { get { lock (gate) return Math.Max(0.0, trustUntil - RealtimeApprox()); } }
        public static bool TrustActive => TrustSecondsLeft > 0.0;

        // Any thread. Trusts Rimling's own brain for `minutes` real minutes (clamped 1..240; <= 0 revokes).
        public static void GrantTrust(double minutes)
        {
            if (minutes <= 0) { RevokeTrust(); return; }
            minutes = Math.Min(240.0, Math.Max(1.0, minutes));
            lock (gate) trustUntil = RealtimeApprox() + minutes * 60.0;
            RaiseChangedAnyThread();
        }

        // Any thread. Ends the time trust and the "do all of it" trust of a running agent turn.
        public static void RevokeTrust()
        {
            lock (gate) { trustUntil = 0; trustTurn = null; }
            RaiseChangedAnyThread();
        }

        // May accepting this card grant time trust? Only for cards of Rimling's own brain: not for external MCP
        // clients' holds, not for offers (pacts), not for cards proposed by an MCP call that is not bound to an agent
        // turn (e.g. offer_pact called by an external client). The UI shows the "approve for X minutes" button only then.
        public static bool CanGrantTrust(PendingPlan p) =>
            p != null && !p.IsOffer && !p.IsExternal && !(p.Caller == ToolCaller.Mcp && p.Turn == null);

        // Snapshot for UI iteration (main thread).
        public static List<PlannedCall> SnapshotCalls()
        {
            lock (gate) return current == null ? new List<PlannedCall>() : new List<PlannedCall>(current.Calls);
        }

        // MAIN THREAD
        // isOffer: the card is an offer the model makes (e.g. a pact), not held actions (no trust button).
        public static PendingPlan Propose(List<PlannedCall> calls, ToolCaller caller, string summary, Action<PendingPlan> resolved, bool isOffer = false)
        {
            lock (gate)
            {
                if (current != null && current.Decision == null) { var old = current; var oldCb = onResolved; ResolveInternal(false); if (oldCb != null) RimlingMainThread.Enqueue(() => { try { oldCb(old); } catch (Exception e) { RLog.Exception("plan callback", e); } }); }
                current = new PendingPlan { Id = "p" + (++seq), Calls = calls, Caller = caller, Summary = summary, CreatedAt = RealtimeApprox(), IsOffer = isOffer };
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
            // Own CLI session (bound turn): its "do all of it" trust, or the time trust. External clients: never.
            lock (gate) { if (turn != null && (ReferenceEquals(trustTurn, turn) || trustUntil > RealtimeApprox())) return true; }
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

        // MAIN THREAD (UI buttons). acceptAll: approve this card AND the rest of the current request, and trust
        // Rimling's own brain for settings.trustMinutesDefault minutes (same as Resolve(accept, trustMinutes)).
        public static void Resolve(bool accept, bool acceptAll = false)
        {
            if (!acceptAll) { ResolveCore(accept, 0); return; }
            var s = RimlingMod.Settings;
            ResolveCore(accept, s != null ? s.TrustMinutesClamped : 5);
        }

        // MAIN THREAD (UI buttons). trustMinutes > 0 with accept: approve this card, the rest of the current request
        // ("do all of it": PendingPlan.AcceptAll) and trust Rimling's own brain for that many real minutes (only when
        // CanGrantTrust: never for an external MCP client's card or an offer). trustMinutes <= 0: a plain yes/no.
        public static void Resolve(bool accept, int trustMinutes)
        {
            ResolveCore(accept, trustMinutes);
        }

        static void ResolveCore(bool accept, int trustMinutes)
        {
            Action<PendingPlan> cb;
            PendingPlan p;
            lock (gate)
            {
                p = current;
                if (p == null || p.Decision != null) return;
                cb = onResolved;
                p.AcceptAll = accept && trustMinutes > 0;
                // "Do all of it" on an MCP card trusts the rest of that agent turn only (never other clients).
                // Time trust (own brain) is checked against its deadline before every later call, so expiry and
                // "end now" take effect mid-turn; only cards that cannot grant time trust latch the whole turn.
                if (p.AcceptAll && !CanGrantTrust(p) && p.Waiter != null && p.Turn != null && !p.Turn.Ended) trustTurn = p.Turn;
                if (p.AcceptAll && CanGrantTrust(p))
                {
                    int minutes = Math.Min(240, Math.Max(1, trustMinutes));
                    trustUntil = Math.Max(trustUntil, RealtimeApprox() + minutes * 60.0);
                    p.TrustMinutesGranted = minutes;
                }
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
                if (gameChanged) trustUntil = 0;   // trust was given for the game the player was looking at
            }
            if (!gameChanged) { try { cb?.Invoke(p); } catch (Exception e) { RLog.Exception("plan callback", e); } }
            RaiseChanged();
        }

        static void RaiseChanged() { try { Changed?.Invoke(); } catch (Exception e) { RLog.Exception("plan changed", e); } }
        static void RaiseChangedAnyThread() { if (RimlingMainThread.IsMainThread) RaiseChanged(); else RimlingMainThread.Enqueue(RaiseChanged); }

        // Time.realtimeSinceStartup is main-thread only; use a monotonic clock that works everywhere.
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        public static double RealtimeApprox() => clock.Elapsed.TotalSeconds;
    }
}
