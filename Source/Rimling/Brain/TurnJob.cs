using System.Collections.Generic;
using System.Threading;
using Rimling.Core;

namespace Rimling.Brain
{
    internal enum TurnKind { Chat, Observe, Random, Autopilot }

    // Which tools the model may see / which calls are allowed in a phase of a turn.
    internal enum ToolPolicy
    {
        Full,           // everything the permission tier allows; mutations follow the approval rules
        ReadsOnly,      // observation wakes: no mutations at all
        ReadsPlusPact,  // random wakes: reads + offer_pact
        Closing,        // after a plan was accepted: one closing call, tools visible but never executed
        ReadsPlusListed // personality moments: reads + only TurnJob.AllowedMutations (a gift, a prank, a surprise)
    }

    internal enum OutcomeKind { Done, Error, Cancelled, Budget, AutopilotCap, AwaitingPlan }

    internal sealed class TurnOutcome
    {
        public OutcomeKind Kind;
        public string Text;          // final model text (Done)
        public string Error;         // raw error (Error), already redacted
        public List<PlannedCall> PlanCalls;   // AwaitingPlan
        public static TurnOutcome Of(OutcomeKind k, string text = null, string error = null) => new TurnOutcome { Kind = k, Text = text, Error = error };
    }

    // Result of the main-thread check before every model call.
    internal sealed class PreRoundInfo
    {
        public List<ToolDef> Tools = new List<ToolDef>();
        public TurnOutcome Block;     // non-null: stop the turn with this outcome
        public bool WaitForGame;      // the game is loading / generating a map: ask again in a moment
    }

    // One executed mutation (for transcript entries, history notes and undo links).
    internal sealed class ExecutedAction
    {
        public string Tool;
        public string Summary;
        public List<string> Changes = new List<string>();
        public int ActionLogId = -1;
    }

    // Compact record of tool traffic, used when a turn has to be summarised without tool blocks.
    internal sealed class ToolTrace
    {
        public string Tool;
        public string Args;
        public string Result;
    }

    // Everything one model turn needs. Created on the main thread; the agent loop mutates it on
    // exactly one worker thread at a time (never concurrently). The cost fields are the exception
    // (the main thread accounts them while a cancelled worker may still write) and are locked.
    internal sealed class TurnJob
    {
        public int Id;
        public int DangerRevision;
        public string ReasoningEffort;
        public EffortProfile Effort;
        public int RepeatedRounds;
        public readonly Dictionary<string, string> RecentObservations = new Dictionary<string, string>();
        public string CancelReason;
        public bool SlowHintQueued;
        public int DeadlineSeconds;
        public TurnKind Kind;
        public ToolCaller Caller = ToolCaller.Brain;
        public ToolPolicy Policy = ToolPolicy.Full;
        public bool AutoApprove;               // player chose "do all of it" on a plan card of this turn
        // ReadsPlusListed: the tools that may change things in this turn; TierCap: highest tier any call may use
        // (unrequested personality moments: Cheat, never Destructive). Both travel to ToolRegistry in LocalTurn
        // (in-process calls) or in the MCP AgentTurn (CLI backends).
        public HashSet<string> AllowedMutations;
        public ToolTier? TierCap;
        public string FlavorId;                // random wake flavor (Personality) or null
        public BrainModes.Cycle Cycle;         // autopilot: normal / orientation / review / defence
        public bool IsOffer;                   // a turn the player started by saying yes to a help offer
        // In-process calls of this job carry this turn (never registered in AgentTurnContext, so MCP never binds to
        // it): ToolRegistry applies its policy, action budget and TierCap; tools can tell Rimling's own brain apart.
        public AgentTurn LocalTurn;
        public bool PreGame;                   // started on the new-game setup pages (long step-by-step flows)
        public int ContinueNudges;             // self-check rounds used ("is anything still open?")
        public bool ToolsOffered;              // at least one model call of this turn offered tools
        public int ModelToolCalls;             // tool calls the model asked for in this turn (structured or written as text)
        public HashSet<string> OfferedToolNames = new HashSet<string>();   // names of the tools offered in this turn
        public InputSource Source = InputSource.Text;
        public string Trigger;                 // signal text / wake detail (for history + entry detail)
        public string HistoryUserText;         // what goes into the saved history for this turn (user or event)

        public ILlmBackend Backend;
        public ILlmBackend Fallback;
        public CancellationTokenSource Cts;
        public CancellationToken Token => Cts != null ? Cts.Token : CancellationToken.None;

        // Prompt (built on the main thread)
        public string SystemPrompt;
        public List<LlmMessage> BaseMessages = new List<LlmMessage>();   // system + history + user(+context)
        public List<LlmMessage> Messages = new List<LlmMessage>();       // BaseMessages + tool traffic of this turn
        public string LanguageName = "English";

        public int MaxRounds; // zero = no total round quota
        public int RoundsUsed;
        public int MaxActions = int.MaxValue;
        public int ActionsDone;
        public float Temperature = 0.7f;
        public int MaxTokens; // set by the selected effort profile
        public string Purpose = "chat";

        // Real money spent by this turn: only calls to paid (tool-driving) backends are added - CLI
        // backends run on the player's subscription, even inside a turn that later failed over to a
        // paid fallback. Written by the worker (AddPaidCost) while the main thread may account it at the
        // same time (Cancel / abort / context switch), so both sides go through costLock.
        readonly object costLock = new object();
        double costUsd;
        double costAccounted;                  // part of costUsd already added to the session total
        public double CostUsd { get { lock (costLock) return costUsd; } }
        public void AddPaidCost(double usd)
        {
            if (usd <= 0 || double.IsNaN(usd) || double.IsInfinity(usd)) return;
            lock (costLock) costUsd += usd;
        }
        // Returns the part of the cost not yet added to the session total and marks it as counted.
        public double TakeUnaccountedCost()
        {
            lock (costLock)
            {
                double delta = costUsd - costAccounted;
                if (delta <= 0) return 0;
                costAccounted = costUsd;
                return delta;
            }
        }
        public bool CostIsEstimate;
        public object ContextKey;              // conversation the turn belongs to (game or menu)
        public double StartedAt;               // PlanBroker.RealtimeApprox() at start
        public string ModelUsed;
        public bool UsedFallback;

        public readonly List<ToolTrace> Trace = new List<ToolTrace>();
        public readonly List<ExecutedAction> Actions = new List<ExecutedAction>();
        public int ActionsPosted;              // how many Actions were already shown in the transcript

        // Plan state (AskFirst)
        public List<CallUnit> PendingUnits;
        public string PendingPlanId;
        public string PlanText;
        public bool PlanResolvedByCallback;

        // While a CLI backend works on this turn: the MCP-side turn context (policy, action budget, approval
        // trust, cancellation). Set on the main thread in BrainService.PreRound, ended by EndAgentTurn.
        public AgentTurn AgentTurn;

        public bool IsCli => Backend != null && Backend.DrivesToolsItself;
        public bool IsPrank => AllowedMutations != null && AllowedMutations.Contains(AgentTurn.PrankTool);
    }
}
