using System;
using System.Collections.Generic;
using System.Threading;
using Verse;

namespace Rimling.Core
{
    // What an agent turn may change (mirrors the Brain's ToolPolicy for turns whose CLI backend calls our tools
    // itself through MCP).
    public enum AgentTurnPolicy
    {
        Full,           // everything the permission tier allows; mutations follow the approval rules of the turn's caller
        ReadsOnly,      // observation wakes: no mutations at all
        ReadsPlusPact,  // random wakes: reads + offer_pact (the pact card itself is the player's choice)
        ReadsPlusListed // personality moments: reads + only the tools in AgentTurn.AllowedMutations (a gift, a prank, a surprise)
    }

    // One Brain turn whose CLI backend drives our tools through MCP. Created by AgentTurnContext.Begin; every MCP
    // tools/call authenticated with the Brain's own AgentToken that arrives while it is current is bound to it: its
    // policy, action budget, approval trust and cancellation apply to that call (calls with the normal token come
    // from external clients and are never bound). Thread-safe.
    public sealed class AgentTurn
    {
        public const string PactTool = "offer_pact";
        public const string BatchTool = "apply_actions";
        public const string RememberTool = "remember";   // not a game change, but writes lasting notes into the save
        public const string PrankTool = "secret_prank";  // sneaky personality: runs one tool whose change stays hidden for a while
        public const string EndedMessage = "This turn was stopped (cancelled, finished or the game changed). Nothing was changed. Do not retry.";

        static int seq;

        public readonly int TurnId;
        public CancellationToken CancelToken;
        public int BrainTurnId;
        public int ModelRound;
        public string RequestId;
        public int DangerRevision;
        public int MapId = -1, GameGeneration = -1;
        public int UsefulActions;
        public int UsefulGameActions;
        public int CombatOrders;
        public int FailedCalls;
        public int NoProgressCalls;
        public int ReadCalls;
        readonly object observationGate = new object();
        readonly Dictionary<string, string> observations = new Dictionary<string, string>();
        int repeatedCalls;
        public int ConsecutiveRepeatedCalls => Volatile.Read(ref repeatedCalls);

        // A read returning new facts is useful progress. Failed/no-op calls are stagnant only when
        // both their arguments and public outcome repeat. Even accepted commands must eventually
        // produce observable new state; a changed flag alone cannot keep repeating commands alive.
        // No raw observations or reasoning retained.
        public void RecordObservation(string tool, string argsJson, ToolResult result)
        {
            string key = ObservationFingerprint.Hash((tool ?? "") + "\n" + ObservationFingerprint.Content(argsJson));
            string value = ObservationFingerprint.Result(result);
            lock (observationGate)
            {
                bool same = observations.TryGetValue(key, out var old) && old == value;
                repeatedCalls = same ? repeatedCalls + 1 : 0;
                if (observations.Count >= 1024 && !observations.ContainsKey(key)) observations.Clear();
                observations[key] = value;
            }
        }
        public readonly ToolCaller Caller;          // Brain (chat) or Autopilot
        public readonly AgentTurnPolicy Policy;
        public readonly int MaxActions;
        // ReadsPlusListed: the only tools that may change anything in this turn (null = none).
        public readonly HashSet<string> AllowedMutations;
        // Highest permission tier any call of this turn may use (ToolRegistry treats higher tiers as locked while the
        // call runs, also for checks inside the tools). null = the player's settings alone. Unrequested moments
        // (personality actions) use Cheat, so they never do anything Destructive.
        public readonly ToolTier? TierCap;
        int actionsDone;
        volatile bool ended;

        public AgentTurn(ToolCaller caller, AgentTurnPolicy policy, int maxActions, IEnumerable<string> allowedMutations = null, ToolTier? tierCap = null)
        {
            TurnId = Interlocked.Increment(ref seq);
            Caller = caller;
            Policy = policy;
            MaxActions = maxActions <= 0 ? int.MaxValue : maxActions;
            if (allowedMutations != null) AllowedMutations = new HashSet<string>(allowedMutations, StringComparer.Ordinal);
            TierCap = tierCap;
            NoteActivity();
        }

        // Liveness of THIS turn only (start, and every tool call bound to it); calls from external MCP clients never
        // count, so a driver polling get_overview cannot keep a silent CLI turn alive. Any thread.
        static readonly System.Diagnostics.Stopwatch activityClock = System.Diagnostics.Stopwatch.StartNew();
        long lastActivityMs;
        public void NoteActivity() => Interlocked.Exchange(ref lastActivityMs, activityClock.ElapsedMilliseconds);
        public double MsSinceActivity => activityClock.ElapsedMilliseconds - Interlocked.Read(ref lastActivityMs);

        public bool AllowsMutation(string tool) => AllowedMutations != null && tool != null && AllowedMutations.Contains(tool);

        public bool Ended => ended;
        public int ActionsDone => Volatile.Read(ref actionsDone);
        public bool OutOfActions => ActionsDone >= MaxActions;
        internal void MarkEnded() { ended = true; }

        // Any thread. From now on the turn may only look and answer (e.g. its temporary autopilot ended mid-turn).
        volatile bool mutationsRevoked;
        string pendingHint;
        public bool MutationsRevoked => mutationsRevoked;
        public void RevokeMutations() { mutationsRevoked = true; }
        public void RequestHint(string text)
        {
            if (!string.IsNullOrEmpty(text)) Interlocked.CompareExchange(ref pendingHint, text, null);
        }
        public string TakeHint() => Interlocked.Exchange(ref pendingHint, null);
        public void NoteRead() => Interlocked.Increment(ref ReadCalls);

        // Any thread. Would the turn's policy allow a real (non-dry-run) change with this tool at all? null = yes.
        // apply_actions itself is only a container: its items are checked one by one.
        public ToolResult PolicyBlock(ToolDef def)
        {
            // Saved notes steer every later turn, so automatic observation/random moments may not write them.
            if (def != null && def.Name == RememberTool && Policy != AgentTurnPolicy.Full)
                return ToolResult.Fail("not_allowed", "Notes can only be saved while talking with the player, not in this moment.");
            if (def == null || !def.Mutates || def.Name == BatchTool) return null;
            if (mutationsRevoked)
                return ToolResult.Fail("not_allowed", "The temporary autopilot has ended: do not change anything more. Just tell the player briefly what you did.");
            switch (Policy)
            {
                case AgentTurnPolicy.ReadsOnly:
                    return ToolResult.Fail("not_allowed", "This is an observation-only moment: do not change anything now. Offer the change to the player instead.");
                case AgentTurnPolicy.ReadsPlusPact:
                    if (def.Name == PactTool) return null;
                    return ToolResult.Fail("not_allowed", "Only offer_pact may change anything in this moment. Offer other changes to the player instead.");
                case AgentTurnPolicy.ReadsPlusListed:
                    if (AllowsMutation(def.Name)) return null;
                    return ToolResult.Fail("not_allowed", AllowedMutations == null || AllowedMutations.Count == 0
                        ? "This moment is for looking only: do not change anything now. Offer the change to the player instead."
                        : "In this moment you may only change things with: " + string.Join(", ", new List<string>(AllowedMutations).ToArray()) + ". Offer other changes to the player instead.");
                default:
                    return null;
            }
        }

        public ToolResult LimitReached() =>
            ToolResult.Fail("limit_reached", "Action limit for this turn reached (" + MaxActions + "). Report what you did instead.");

        // Called right before a real mutation runs (main thread, or right before a worker tool starts). Checks that
        // the turn is still running, the policy and the action budget, and reserves one action. null = go ahead.
        public ToolResult BeforeMutation(ToolDef def)
        {
            if (ended || CancelToken.IsCancellationRequested) return ToolResult.Fail("cancelled", EndedMessage);
            if (def == null || !def.Mutates || def.Name == BatchTool) return null;
            var block = PolicyBlock(def);
            if (block != null) return block;
            if (Interlocked.Increment(ref actionsDone) > MaxActions)
            {
                Interlocked.Decrement(ref actionsDone);
                return LimitReached();
            }
            return null;
        }

        // After a mutation reserved by BeforeMutation ran: failed attempts give their action back.
        public void AfterMutation(ToolDef def, ToolResult result)
        {
            if (def == null || !def.Mutates || def.Name == BatchTool) return;
            if (result == null || !result.Ok || !result.Changed) Interlocked.Decrement(ref actionsDone);
            else if (def.Name != "set_time_speed" && def.Name != "camera_focus" && def.Name != "highlight")
            {
                Interlocked.Increment(ref UsefulActions);
                if (def.Name != "notebook" && def.Name != "schedule_wakeup" && def.Name != RememberTool && def.Name != "stop_temporary_autopilot")
                    Interlocked.Increment(ref UsefulGameActions);
            }
            if (result?.Ok == true && result.Changed && result.Status == "accepted" &&
                (def.Name == "order_pawn" || def.Name == "attack" || def.Name == "move_to" || def.Name == "take_cover" || def.Name == "retreat_to"))
                Interlocked.Increment(ref CombatOrders);
        }
    }

    // The agent turn the Brain's own CLI (AgentToken) MCP calls currently belong to (null: no Brain CLI turn is
    // running). Calls from external clients (normal token) never belong to a turn and follow the normal approval
    // rules. The Brain begins a turn when its CLI backend starts
    // working and ends it when the turn finishes or is cancelled; ending declines the turn's pending approval holds
    // and its "do all of it" trust. Also keeps a game generation counter (bumped whenever the active Game object
    // changes), so work that started before a load / new game / return to the menu is never applied afterwards.
    [RimlingStartup(2)]
    public static class AgentTurnContext
    {
        static readonly object gate = new object();
        static AgentTurn current;
        static int gameGeneration;
        static Game seenGame;        // main thread only
        static bool subscribed;

        public static void Init()
        {
            if (subscribed) return;
            subscribed = true;
            try { seenGame = Verse.Current.Game; } catch { seenGame = null; }
            GameWatcher.GameChanged += RefreshGameGeneration;
        }

        public static void Shutdown()
        {
            if (subscribed) { GameWatcher.GameChanged -= RefreshGameGeneration; subscribed = false; }
            End(Current);
        }

        // MAIN THREAD. Called by GameWatcher on a change and by ToolRegistry right before every guarded mutation
        // (the queue is drained before GameWatcher looks each frame, so a change of the last frame is caught too).
        public static void RefreshGameGeneration()
        {
            try
            {
                Game g = Verse.Current.Game;
                if (ReferenceEquals(g, seenGame)) return;
                seenGame = g;
                Interlocked.Increment(ref gameGeneration);
            }
            catch (Exception e) { RLog.Exception("agent turn game change", e); }
        }

        // Any thread. Changes whenever the active Game object changes (load, new game, back to the menu).
        public static int GameGeneration => Volatile.Read(ref gameGeneration);

        public static AgentTurn Current { get { lock (gate) return current; } }

        // Any thread. Starts a new agent turn (an older one still registered is ended first).
        public static AgentTurn Begin(ToolCaller caller, AgentTurnPolicy policy, int maxActions, IEnumerable<string> allowedMutations = null, ToolTier? tierCap = null)
        {
            var t = new AgentTurn(caller, policy, maxActions, allowedMutations, tierCap);
            AgentTurn old;
            lock (gate) { old = current; current = t; }
            if (old != null) EndInternal(old);
            return t;
        }

        // Any thread, idempotent. Ends the turn: its later MCP calls and still queued mutations are refused, its
        // pending approval card is declined (the waiting MCP request returns) and its trust is dropped.
        public static void End(AgentTurn turn)
        {
            if (turn == null) return;
            lock (gate) { if (ReferenceEquals(current, turn)) current = null; }
            EndInternal(turn);
        }

        static void EndInternal(AgentTurn turn)
        {
            turn.MarkEnded();   // before releasing, so a hold created concurrently sees the flag
            try { PlanBroker.ReleaseTurn(turn); }
            catch (Exception e) { RLog.Exception("agent turn end", e); }
        }
    }
}
