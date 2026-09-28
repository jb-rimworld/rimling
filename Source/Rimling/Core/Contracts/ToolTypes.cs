using System;
using System.Collections.Generic;
using System.Threading;
using Verse;

namespace Rimling.Core
{
    // Permission tiers. Enforced in ToolRegistry.Invoke (never only in prompts).
    public enum ToolTier { Observe = 0, Help = 1, Cheat = 2, Destructive = 3 }

    // Where a tool can run. Any = everywhere; MainMenu = no game; PreGame = new-game setup pages; InGame = a map is loaded.
    [Flags] public enum ToolScope { MainMenu = 1, PreGame = 2, InGame = 4, Any = MainMenu | PreGame | InGame }

    public enum ToolCaller { Brain, Mcp, Schedule, User, Autopilot }

    public sealed class ToolDef
    {
        public string Name;                 // snake_case, unique
        public string Description;          // English, written for the model
        public string ParametersSchema = "{\"type\":\"object\",\"properties\":{}}";   // JSON Schema (object)
        public ToolTier Tier = ToolTier.Observe;
        public ToolScope Scope = ToolScope.Any;
        public bool Mutates;                // false for pure reads
        public string Category = "general"; // grouping for UI/docs: observe, colony, editor, cheat, ui, meta
        public Func<ToolContext, JsonValue, ToolResult> Execute;   // MAIN THREAD
        // Alternative to Execute for tools that must NOT run on the main thread (they wait for the game
        // themselves, e.g. RimBridgeServer calls). Called on a worker thread by ToolRegistry.InvokeFromWorker.
        public Func<ToolContext, JsonValue, ToolResult> ExecuteWorker;
        public Func<ToolContext, JsonValue, string> Preview;       // optional, MAIN THREAD, human-readable plan line
        // Mutating tools with read-only actions (e.g. manage_animals action=list): such calls are treated as reads
        // everywhere (no approval card, no action budget, no ActionLog entry). Values are lower case.
        public HashSet<string> ReadActions;
        ToolDef readView;

        // The definition that applies to this concrete call (a read view for read-only actions). Any thread.
        public ToolDef ForCall(JsonValue args)
        {
            if (!Mutates || args == null || !args.IsObject) return this;
            bool policyRead = Name == "set_policy" && !args.Has("create_from") && !args.Has("slots") &&
                (string.IsNullOrWhiteSpace(args.GetString("policy")) || args.GetString("policy") == "?");
            if (ReadActions == null && !policyRead) return this;
            string a = args.GetString("action");
            if (!policyRead && (a == null || !ReadActions.Contains(a.Trim().ToLowerInvariant()))) return this;
            return readView ?? (readView = new ToolDef
            {
                Name = Name, Description = Description, ParametersSchema = ParametersSchema, Tier = Tier, Scope = Scope, Mutates = false,
                Category = Category, Execute = Execute, ExecuteWorker = ExecuteWorker, Preview = Preview
            });
        }
    }

    public sealed class ToolContext
    {
        public ToolCaller Caller = ToolCaller.Brain;
        public bool DryRun;
        public string BatchId;
        public bool IsAutopilot => Caller == ToolCaller.Autopilot || Turn?.Caller == ToolCaller.Autopilot;
        public bool InternalCall; // prompt/infrastructure observation, excluded from model read share
        // Checked by ToolRegistry on the main thread right before a real (non-dry-run) mutation runs, including
        // every mutating apply_actions item; a failed check returns an error and changes nothing.
        public AgentTurn Turn;                   // MCP call of a Brain CLI turn: policy, action budget, still running
        public CancellationToken Cancel;         // the request/turn this call belongs to was cancelled
        public int GameGeneration = -1;          // AgentTurnContext.GameGeneration when the call started; -1 = no check
        // The player approved this call (plan card / creature bubble) before it ran. Informational for tools (e.g.
        // skip an extra "are you sure" step); approval itself is decided by PlanBroker.NeedsApproval before Invoke.
        public bool Confirmed;
        public int? MapId;
        public long CallId;
        public string OriginalTool;
        public JsonValue OriginalArgs;
        public bool Started;
        public Map Map => MapId.HasValue ? MapContext.Resolve(MapId.Value) : MapContext.Current;
    }

    public sealed class ToolResult
    {
        public bool Ok = true;
        public bool Logged;
        public bool Changed = true; // legacy mutators; registry always normalizes read and preview results to false
        public string Status; // accepted | in_progress | completed | blocked | superseded
        public string Error;                 // not_found | invalid_args | forbidden | unavailable | failed | declined_by_user | wrong_scope
                                             // | not_allowed | limit_reached | cancelled | game_changed (agent turn / request guards)
        public string Text;                  // concise result for model + log
        public JsonValue Data;               // optional structured payload
        public List<string> Changes = new List<string>();   // human-readable change lines
        public Action Undo;                  // optional; recorded in ActionLog
        public string UndoLabel;
        public int ActionLogId = -1;        // set by ToolRegistry when recorded
        // Optional images for the model (e.g. a screenshot tool). null = none. Not part of ToModelString: the Brain puts
        // them on the tool LlmMessage (LlmMessage.Images), MCP returns them as "image" content items.
        public List<LlmImage> Images;

        public bool HasImages => Images != null && Images.Count > 0;

        public static ToolResult Success(string text, JsonValue data = null) => new ToolResult { Ok = true, Text = text, Data = data };
        public static ToolResult Fail(string code, string message) => new ToolResult { Ok = false, Changed = false, Status = "blocked", Error = code, Text = message };
        public static ToolResult NoChange(string text, JsonValue data = null) => new ToolResult { Text = text, Data = data, Changed = false, Status = "completed" };

        public ToolResult WithData(JsonValue data) { Data = data; return this; }
        public ToolResult WithChange(string line) { Changes.Add(line); return this; }
        public ToolResult WithUndo(Action undo, string label = null) { Undo = undo; UndoLabel = label; return this; }
        public ToolResult WithImage(LlmImage image) { if (image != null) (Images ?? (Images = new List<LlmImage>())).Add(image); return this; }

        public static string ErrorClass(string code)
        {
            switch (code)
            {
                case "invalid_args": return "schema";
                case "ambiguous": return "ambiguous_target";
                case "game_changed": case "stale_state": case "cancelled": return "stale_state";
                case "forbidden": case "not_allowed": return "policy";
                case "not_found": case "unavailable": case "blocked": return "blocked";
                default: return "execution";
            }
        }

        // Compact JSON for the model (tool message content / MCP text content).
        public string ToModelString(int maxChars = 12000)
        {
            var o = JsonValue.NewObject();
            o.Set("ok", Ok).Set("changed", Changed);
            if (Status != null) o.Set("status", Status);
            if (!Ok) o.Set("errorClass", ErrorClass(Error));
            if (!Ok && Error != null) o.Set("error", Error);
            if (!string.IsNullOrEmpty(Text)) o.Set("result", Text);
            if (Data != null) o["data"] = Data;
            if (Changes.Count > 0) o["changes"] = JsonValue.ArrayOf(Changes);
            var s = o.ToJson();
            if (s.Length > maxChars) return ToolResultPages.Compact(o, maxChars);
            return s;
        }
    }

    // A mutating call waiting for the player's approval (PlanBroker.NeedsApproval: settings.approvalMode).
    public sealed class PlannedCall
    {
        public string Tool;
        public JsonValue Args;
        public string Preview;
        public ToolTier Tier;
        public ToolResult Result;            // filled after execution
    }

    public sealed class PendingPlan
    {
        public string Id;
        public string Summary;               // optional one-liner from the model
        public List<PlannedCall> Calls = new List<PlannedCall>();
        public ToolCaller Caller;
        public double CreatedAt;             // Time.realtimeSinceStartup
        public bool? Decision;               // null = pending
        public bool AcceptAll;               // player chose "do all of it": no more cards for the rest of this request
        public int TrustMinutesGranted;      // >0: accepting this card also trusted Rimling's own brain for this many minutes
        // An offer the model makes (e.g. a pact) rather than held actions: "approve everything for X minutes" does not
        // apply (PlanBroker.CanGrantTrust is false). Set by the proposer before/at Propose.
        public bool IsOffer;
        public System.Threading.ManualResetEventSlim Waiter; // for MCP holds (worker thread waits)
        public AgentTurn Turn;               // MCP holds: the agent turn the held calls belong to (null = external client)
        public bool IsExternal => Waiter != null && Turn == null;   // held for an external MCP client (never trusted)
    }
}
