using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Brain
{
    // One concrete tool invocation (a single call, or one item of an apply_actions batch).
    internal sealed class CallItem
    {
        public string Tool;
        public JsonValue Args;
        public ToolDef Def;
        public ToolResult Result;      // null until executed or rejected
        public PlannedCall Planned;    // set when the item is part of a plan card
        public bool Mutates => Def != null && Def.Mutates;
    }

    // One tool call from the model. apply_actions batches are flattened into Items so every inner
    // action gets its own approval preview, ActionLog entry and undo link.
    internal sealed class CallUnit
    {
        public LlmToolCall Call;
        public bool IsBatch;
        public bool DryRunBatch;
        public bool? StopOnFailure;
        public string ParseError;
        public readonly List<CallItem> Items = new List<CallItem>();
        public string ModelResult;     // content of the tool message once resolved
        // The model set the reserved argument "confirm": true (on the call or on any apply_actions item): in approval
        // mode Auto the call waits for the player's OK. Stripped from the arguments while parsing.
        public bool ConfirmRequested;
        public List<LlmImage> Images;  // images the tool(s) returned (e.g. a screenshot); attached by AgentLoop

        public bool Resolved => ModelResult != null;
        public bool IsMutation
        {
            get
            {
                if (ParseError != null || DryRunBatch) return false;
                foreach (var i in Items) if (i.Mutates) return true;
                return false;
            }
        }
    }

    // Parses, classifies and executes the model's tool calls. Runs on WORKER threads; every tool body
    // is marshalled to the main thread by ToolRegistry.InvokeFromWorker.
    internal static class ToolRunner
    {
        public const string BatchTool = "apply_actions";
        public const string PactTool = "offer_pact";
        public const string RememberTool = AgentTurn.RememberTool;
        const int ToolTimeoutMs = 30000;

        public const string PrankTool = AgentTurn.PrankTool;

        // Tools whose execution is itself an offer the player accepts in-game (no extra plan card), and the secret
        // prank (only possible when approvals are not "always ask"; a card would give the secret away).
        static readonly HashSet<string> ApprovalExempt = new HashSet<string> { PactTool, PrankTool };

        public static CallUnit Parse(LlmToolCall call)
        {
            var u = new CallUnit { Call = call };
            string name = call?.Name ?? "";
            JsonValue args;
            string raw = call?.ArgumentsJson;
            if (string.IsNullOrWhiteSpace(raw)) args = JsonValue.NewObject();
            else
            {
                args = StrictJson.Parse(raw);
                if (args == null || !args.IsObject)
                {
                    u.ParseError = "Arguments must be a JSON object, got: " + BrainText.Trunc(raw, 120);
                    return u;
                }
            }
            var resolveError = ToolCatalog.Resolve(ref name, ref args);
            if (resolveError != null) { u.ParseError = resolveError.Text; return u; }
            args = ToolRegistry.NormalizeArgs(ToolRegistry.Get(name), args);
            // Reserved arguments never reach the tools; "confirm" decides the approval (AgentLoop / PlanBroker).
            ToolRegistry.StripReserved(args, out bool confirm);
            u.ConfirmRequested = confirm;

            if (name == BatchTool)
            {
                u.IsBatch = true;
                u.DryRunBatch = args.GetBool("dry_run");
                if (args.Has("stop_on_failure")) u.StopOnFailure = args.GetBool("stop_on_failure");
                var list = args["actions"];
                if (list == null || !list.IsArray || list.Count == 0) { u.ParseError = "actions must be a non-empty array of {\"tool\":..., \"args\":{...}}."; return u; }
                // An unresolved facade item would be classified as a read and skip approval.
                if (ToolCatalog.HasUnresolvedItem(args)) { u.ParseError = ToolCatalog.UnresolvedItemText; return u; }
                foreach (var entry in list.Arr)
                {
                    string tool = entry?.GetString("tool") ?? "";
                    var a = entry?["args"];
                    if (a == null || !a.IsObject) a = JsonValue.NewObject();
                    u.Items.Add(new CallItem { Tool = tool, Args = a, Def = ToolRegistry.Get(tool)?.ForCall(a) });
                    if (confirm && tool == PrankTool) u.ParseError = SecretConfirmRefusal;
                }
                return u;
            }

            u.Items.Add(new CallItem { Tool = name, Args = args, Def = ToolRegistry.Get(name)?.ForCall(args) });
            if (confirm && name == PrankTool) u.ParseError = SecretConfirmRefusal;
            return u;
        }

        public const string SecretConfirmRefusal = "A secret prank cannot ask the player first (confirm). Ask openly with the normal tool instead, or skip it.";

        public static bool IsApprovalExempt(CallUnit u)
        {
            if (u.Items.Count == 0) return false;
            foreach (var i in u.Items) if (i.Mutates && !ApprovalExempt.Contains(i.Tool)) return false;
            return true;
        }

        public static bool ContainsTool(CallUnit u, string tool)
        {
            foreach (var i in u.Items) if (i.Tool == tool) return true;
            return false;
        }

        // Rejects every not-yet-resolved item of the unit with the same error.
        public static void Reject(CallUnit u, string code, string message, TurnJob job)
        {
            foreach (var i in u.Items)
            {
                if (i.Result == null) i.Result = ToolResult.Fail(code, message);
                if (i.Planned != null && i.Planned.Result == null) i.Planned.Result = i.Result;
            }
            Finish(u, job, code == "declined_by_user" ? ToolResult.Fail(code, message) : null);
        }

        // Executes all pending items of the unit in order. Mutations are counted against job.MaxActions.
        public static void Execute(CallUnit u, TurnJob job)
        {
            if (u.ParseError != null) { Finish(u, job, ToolResult.Fail("invalid_args", u.ParseError)); return; }
            bool blocked = false;
            CallItem previousItem = null;
            foreach (var item in u.Items)
            {
                if (previousItem?.Result != null && !previousItem.Result.Ok) blocked = true;
                previousItem = item;
                if (item.Result != null) { if (!item.Result.Ok) blocked = true; continue; }
                if (blocked && (u.StopOnFailure ?? job.Caller == ToolCaller.Autopilot))
                { item.Result = ToolResult.Fail("dependency_failed", "Earlier batch action failed; skipped."); continue; }
                if (job.Token.IsCancellationRequested) { item.Result = ToolResult.Fail("failed", "Cancelled by the player."); continue; }
                if (item.Tool == BatchTool) { item.Result = ToolResult.Fail("invalid_args", "apply_actions cannot be nested."); continue; }
                if (string.IsNullOrEmpty(item.Tool)) { item.Result = ToolResult.Fail("invalid_args", "Each action needs a \"tool\" name."); continue; }
                // Saved notes steer every later turn: automatic observation/random moments may not write them.
                if (item.Tool == RememberTool && job.Policy != ToolPolicy.Full && job.Policy != ToolPolicy.Closing)
                {
                    item.Result = ToolResult.Fail("not_allowed", "Notes can only be saved while talking with the player, not in this moment.");
                    continue;
                }
                bool dry = u.DryRunBatch;
                if (item.Mutates && !dry && job.ActionsDone >= job.MaxActions)
                {
                    item.Result = ToolResult.Fail("limit_reached", "Action limit for this turn reached (" + job.MaxActions + "). Report what you did instead.");
                    continue;
                }
                // Re-checked on the main thread right before the change: not after a cancel, not in another game.
                var ctx = new ToolContext { OriginalTool = u.Call?.Name, OriginalArgs = StrictJson.Parse(u.Call?.ArgumentsJson) ?? JsonValue.Of(u.Call?.ArgumentsJson), Caller = job.Caller, DryRun = dry, BatchId = u.Call?.Id, Cancel = job.Token, GameGeneration = AgentTurnContext.GameGeneration, Turn = job.LocalTurn, Confirmed = item.Planned != null };
                ToolResult r;
                try { r = ToolRegistry.InvokeFromWorker(item.Tool, item.Args, ctx, ToolTimeoutMs); }
                catch (Exception e) { BrainLog.Exception("tool " + item.Tool, e); r = ToolResult.Fail("failed", e.Message); }
                item.Result = r ?? ToolResult.Fail("failed", "Tool returned nothing.");
                if (!item.Result.Ok) blocked = true;
                if (item.Planned != null) item.Planned.Result = item.Result;
                if (item.Result.HasImages) (u.Images ?? (u.Images = new List<LlmImage>())).AddRange(item.Result.Images);
                if (item.Mutates && !dry && item.Result.Ok && item.Result.Changed)
                {
                    job.ActionsDone++;
                    if (item.Tool == PrankTool) continue;   // a secret: no chat line, no history note (revealed later)
                    var done = new ExecutedAction
                    {
                        Tool = item.Tool,
                        Summary = item.Result.Text,
                        Changes = new List<string>(item.Result.Changes ?? new List<string>()),
                        ActionLogId = item.Result.ActionLogId
                    };
                    lock (job.Actions) job.Actions.Add(done);
                }
            }
            Finish(u, job, null);
        }

        // AskFirst: asks every mutating item for its dry-run preview. Items whose preview fails (forbidden,
        // wrong screen, unknown tool, bad arguments) are resolved right away with that error and are not
        // shown on the plan card. Returns the plan lines (may be empty).
        public static List<PlannedCall> BuildPlan(List<CallUnit> units, TurnJob job)
        {
            var calls = new List<PlannedCall>();
            foreach (var u in units)
            {
                if (u.ParseError != null) { Finish(u, job, ToolResult.Fail("invalid_args", u.ParseError)); continue; }
                bool anyPlanned = false;
                foreach (var item in u.Items)
                {
                    if (item.Result != null || !item.Mutates) continue;
                    ToolResult preview;
                    try { preview = ToolRegistry.InvokeFromWorker(item.Tool, item.Args, new ToolContext { OriginalTool = u.Call?.Name, OriginalArgs = StrictJson.Parse(u.Call?.ArgumentsJson) ?? JsonValue.Of(u.Call?.ArgumentsJson), Caller = job.Caller, DryRun = true, BatchId = u.Call?.Id, Turn = job.LocalTurn }, ToolTimeoutMs); }
                    catch (Exception e) { preview = ToolResult.Fail("failed", e.Message); }
                    if (preview == null || !preview.Ok) { item.Result = preview ?? ToolResult.Fail("failed", "Preview failed."); continue; }
                    item.Planned = new PlannedCall
                    {
                        Tool = item.Tool,
                        Args = item.Args,
                        Preview = string.IsNullOrEmpty(preview.Text) ? ToolRegistry.DefaultPreview(item.Def, item.Args) : preview.Text,
                        Tier = item.Def != null ? item.Def.Tier : ToolTier.Help
                    };
                    calls.Add(item.Planned);
                    anyPlanned = true;
                }
                if (!anyPlanned) Execute(u, job);   // nothing left to approve: run remaining reads / report errors
            }
            return calls;
        }

        // Builds the tool message content and the trace line once all items are resolved.
        static void Finish(CallUnit u, TurnJob job, ToolResult overrideResult)
        {
            ToolResult r = overrideResult;
            if (r == null)
            {
                if (u.ParseError != null) r = ToolResult.Fail("invalid_args", u.ParseError);
                else if (!u.IsBatch && u.Items.Count == 1) r = u.Items[0].Result ?? ToolResult.Fail("failed", "Not executed.");
                else r = Aggregate(u);
            }
            foreach (var item in u.Items)
                if (item.Result != null && !item.Result.Logged)
                    ToolRegistry.RecordRejected(item.Tool, item.Args, item.Result, new ToolContext { OriginalTool = u.Call?.Name, OriginalArgs = StrictJson.Parse(u.Call?.ArgumentsJson) ?? JsonValue.Of(u.Call?.ArgumentsJson), Caller = job.Caller, Turn = job.LocalTurn, BatchId = u.Call?.Id, DryRun = u.DryRunBatch });
            if (u.Items.Count == 0) ToolRegistry.RecordRejected(u.Call?.Name ?? "?", JsonValue.NewObject(), r, new ToolContext { OriginalTool = u.Call?.Name, OriginalArgs = StrictJson.Parse(u.Call?.ArgumentsJson) ?? JsonValue.Of(u.Call?.ArgumentsJson), Caller = job.Caller, Turn = job.LocalTurn });
            u.ModelResult = r.ToModelString(EffortProfile.ForSettings(RimlingMod.Settings).ResultChars);
            job.Trace.Add(new ToolTrace { Tool = u.Call?.Name ?? "?", Args = BrainText.Trunc(u.Call?.ArgumentsJson ?? "{}", 300), Result = BrainText.Trunc(u.ModelResult, 1500) });
        }

        static ToolResult Aggregate(CallUnit u)
        {
            var results = JsonValue.NewArray();
            var agg = ToolResult.NoChange("");
            int ok = 0, n = 0;
            foreach (var item in u.Items)
            {
                n++;
                var r = item.Result ?? ToolResult.Fail("failed", "Not executed.");
                if (r.Ok) ok++;
                agg.Changed |= r.Ok && r.Changed;
                if (r.Changes != null) agg.Changes.AddRange(r.Changes);
                var o = JsonValue.NewObject().Set("tool", item.Tool ?? "").Set("ok", r.Ok);
                if (!r.Ok) o.Set("error", r.Error ?? "failed").Set("errorClass", ToolResult.ErrorClass(r.Error));
                o.Set("changed", r.Ok && r.Changed).Set("status", r.Status ?? (r.Ok ? "completed" : "blocked"));
                if (r.Data != null) o["data"] = r.Data;
                if (!string.IsNullOrEmpty(r.Text)) o.Set("result", BrainText.Trunc(r.Text, 2000));
                results.Add(o);
            }
            agg.Text = (u.DryRunBatch ? "Preview of " : "") + ok + "/" + n + " actions succeeded.";
            agg.Data = results;
            agg.Ok = ok > 0 || n == 0;
            if (!agg.Ok) agg.Error = "failed";
            return agg;
        }
    }
}
