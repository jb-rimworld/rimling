using System;
using System.Collections.Generic;
using System.Threading;
using Rimling.Core;

namespace Rimling.Mcp
{
    // tools/list and tools/call on top of ToolRegistry + PlanBroker. Runs on MCP request threads:
    // registry filtering and previews are marshalled to the main thread, approvals block only this thread.
    internal static class McpToolCalls
    {
        // Coding CLIs have large context windows: a mid-game get_overview (12k+ chars) must arrive whole, not as a cursor stub.
        const int McpResultChars = 48000;
        const int ListTimeoutMs = 10000;
        const int PreviewTimeoutMs = 15000;
        const int CallTimeoutMs = 60000;
        const string BatchTool = "apply_actions";
        static int batchSeq;

        // Who MCP calls act as. ToolCaller.Mcp by default (approval rules for Mcp apply).
        public static ToolCaller Caller = ToolCaller.Mcp;

        // ---------- tools/list ----------

        // Every tool the permission level allows, on EVERY screen: CLI clients fetch this list once when they connect
        // and keep it for the whole conversation (no listChanged notifications), so a list filtered by the current
        // screen would hide the new-game setup tools from a chat started in the main menu. Whether a tool works on
        // the current screen is checked when it is called (wrong_scope); the description says where it works.
        public static JsonValue ListTools()
        {
            List<ToolDef> defs;
            try { defs = RimlingMainThread.Run(() => ToolRegistry.Available(ToolScope.Any), ListTimeoutMs); }
            catch (TimeoutException) { throw new McpRpcException(McpRpc.InternalError, GameBusyMessage); }
            var s = RimlingMod.Settings;
            var mode = s != null ? s.approvalMode : ApprovalMode.Auto;
            var tools = JsonValue.NewArray();
            if (defs != null) foreach (var d in ToolCatalog.Compact(defs)) if (d != null) tools.Add(Describe(d, mode));
            return JsonValue.NewObject().Set("tools", tools);
        }

        // The input schema carries the reserved "confirm" argument for every changing tool (ToolRegistry.SchemaWithReserved);
        // it is stripped again before the tool runs (CallTool).
        static JsonValue Describe(ToolDef d, ApprovalMode mode)
        {
            var schema = JsonValue.ParseOrNull(ToolRegistry.SchemaWithReserved(d));
            if (schema == null || !schema.IsObject) schema = JsonValue.NewObject();
            if (!schema.Has("type")) schema.Set("type", "object");
            if (schema["properties"] == null || !schema["properties"].IsObject) schema["properties"] = JsonValue.NewObject();

            bool mayChange = d.Mutates || d.Name == BatchTool || d.Name == ToolCatalog.InvokeName;
            string desc = d.Description ?? "";
            string where = ScopeNote(d.Scope);
            if (where != null) desc += " [" + where + "]";
            if (d.Mutates && !ApprovalExempt(d.Name))
            {
                switch (mode)
                {
                    case ApprovalMode.AlwaysAsk: desc += " [Changes the game; waits for the player's approval in-game.]"; break;
                    case ApprovalMode.AlwaysAllow: desc += " [Changes the game right away.]"; break;
                    default: desc += " [Changes the game. Set confirm=true to ask the player first when they did not clearly ask for exactly this change or it is big or risky.]"; break;
                }
            }
            var annotations = JsonValue.NewObject()
                .Set("readOnlyHint", !mayChange)
                .Set("destructiveHint", d.Tier == ToolTier.Destructive || d.Name == ToolCatalog.InvokeName)
                .Set("idempotentHint", !mayChange)
                .Set("openWorldHint", false);
            return JsonValue.NewObject()
                .Set("name", d.Name)
                .Set("description", desc)
                .Set("inputSchema", schema)
                .Set("annotations", annotations);
        }

        // English, for the model. null = works everywhere.
        static string ScopeNote(ToolScope scope)
        {
            if ((scope & ToolScope.Any) == ToolScope.Any || scope == 0) return null;
            var parts = new List<string>();
            if ((scope & ToolScope.MainMenu) != 0) parts.Add("in the main menu");
            if ((scope & ToolScope.PreGame) != 0) parts.Add("during new-game setup");
            if ((scope & ToolScope.InGame) != 0) parts.Add("in a loaded colony");
            return "Only works " + string.Join(" or ", parts.ToArray()) + ".";
        }

        // ---------- tools/call ----------

        // agent: authenticated with the AgentToken, i.e. Rimling's own CLI brain session.
        public static JsonValue CallTool(JsonValue prms, bool agent = false)
        {
            try { return CallToolCore(prms, agent); }
            catch (McpRpcException e)
            {
                ToolRegistry.RecordRejected(prms?.GetString("name") ?? "?", prms?["arguments"], ToolResult.Fail("invalid_args", e.Message),
                    new ToolContext { Caller = Caller, Turn = agent ? AgentTurnContext.Current : null });
                throw;
            }
        }

        static JsonValue CallToolCore(JsonValue prms, bool agent)
        {
            if (prms == null || !prms.IsObject) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: expected {\"name\": ..., \"arguments\": {...}}.");
            string name = prms.GetString("name");
            if (string.IsNullOrEmpty(name)) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: 'name' is required.");
            var def = ToolRegistry.Get(name);
            if (def == null) throw new McpRpcException(McpRpc.InvalidParams, "Unknown tool: " + name);

            var args = prms["arguments"];
            if (args == null || args.IsNull) args = JsonValue.NewObject();
            else if (args.IsString)
            {
                var parsed = StrictJson.Parse(args.Str);
                if (parsed == null || !parsed.IsObject) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: 'arguments' must be a JSON object.");
                args = parsed;
            }
            else if (!args.IsObject) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: 'arguments' must be a JSON object.");

            string originalTool = name; var originalArgs = StrictJson.Parse(args.ToJson());
            var resolveError = ToolCatalog.Resolve(ref name, ref args);
            if (resolveError != null)
            {
                ToolRegistry.RecordRejected(name, args, resolveError, new ToolContext { Caller = Caller, Turn = agent ? AgentTurnContext.Current : null, OriginalTool = originalTool, OriginalArgs = originalArgs });
                var rejectedContent = JsonValue.NewArray(); rejectedContent.Add(JsonValue.NewObject().Set("type", "text").Set("text", resolveError.ToModelString(McpResultChars)));
                return JsonValue.NewObject().Set("isError", true).Set("content", rejectedContent);
            }
            def = ToolRegistry.Get(name);
            args = ToolRegistry.NormalizeArgs(def, args);
            var requestTurn = agent ? AgentTurnContext.Current : null;
            // Reserved arguments never reach the tools: "confirm" decides the approval (approval mode Auto).
            ToolRegistry.StripReserved(args, out bool confirmRequested);

            ToolResult r;
            string missing = MissingRequired(def, args);
            if (confirmRequested && (def.Name == AgentTurn.PrankTool || (def.Name == BatchTool && BatchHasTool(args, AgentTurn.PrankTool))))
                r = ToolResult.Fail("not_allowed", "A secret prank cannot ask the player first (confirm). Ask openly with the normal tool instead, or skip it.");
            else if (missing != null) r = ToolResult.Fail("invalid_args", "Missing required argument(s): " + missing + ". See the tool's inputSchema.");
            // An unresolved facade item would be classified as a read and skip the batch approval.
            else if (def.Name == BatchTool && ToolCatalog.HasUnresolvedItem(args)) r = ToolResult.Fail("invalid_args", ToolCatalog.UnresolvedItemText);
            else
            {
                try { r = Execute(def, args, agent, confirmRequested, originalTool, originalArgs) ?? ToolResult.Fail("failed", "The tool returned nothing."); }
                catch (TimeoutException) { r = ToolResult.Fail("failed", GameBusyMessage); }
                catch (Exception e)
                {
                    McpLog.Warn("call-" + name, "tools/call " + name + " failed: " + e);
                    r = ToolResult.Fail("failed", name + " failed: " + e.Message);
                }
            }
            if (!r.Logged) ToolRegistry.RecordRejected(name, args, r, new ToolContext { Caller = Caller, Turn = requestTurn, OriginalTool = originalTool, OriginalArgs = originalArgs });
            var content = JsonValue.NewArray();
            content.Add(JsonValue.NewObject().Set("type", "text").Set("text", r.ToModelString(McpResultChars)));
            // Pictures a tool returned (e.g. a screenshot) as MCP image content; the CLI decides whether its model sees them.
            if (r.HasImages)
            {
                int n = 0;
                foreach (var img in r.Images)
                {
                    if (img == null || !img.IsValid) continue;
                    if (++n > MaxImages) break;
                    content.Add(JsonValue.NewObject().Set("type", "image").Set("data", img.Base64)
                        .Set("mimeType", string.IsNullOrEmpty(img.MimeType) ? "image/png" : img.MimeType));
                }
            }
            return JsonValue.NewObject().Set("content", content).Set("isError", !r.Ok);
        }

        const int MaxImages = 3;

        static bool BatchHasTool(JsonValue args, string tool)
        {
            var list = args?["actions"];
            if (list == null || !list.IsArray) return false;
            foreach (var e in list.Arr) if ((e?.GetString("tool") ?? "") == tool) return true;
            return false;
        }

        // Calls whose execution is itself the player's choice or must stay secret: offer_pact shows its own deal card;
        // secret_prank checks its own strict rules (sneaky moment only, never with "always ask").
        static bool ApprovalExempt(string tool) => tool == AgentTurn.PactTool || tool == AgentTurn.PrankTool;

        // Checks the schema's "required" list before anything else, so an incomplete call never reaches the
        // player's approval card. Returns the missing names, or null when complete.
        static string MissingRequired(ToolDef def, JsonValue args)
        {
            var schema = JsonValue.ParseOrNull(def.ParametersSchema);
            var req = schema != null && schema.IsObject ? schema["required"] : null;
            if (req == null || !req.IsArray) return null;
            List<string> missing = null;
            foreach (var r in req.Arr)
            {
                string key = r?.AsString();
                if (string.IsNullOrEmpty(key) || args.Has(key)) continue;
                (missing ?? (missing = new List<string>())).Add(key);
            }
            return missing == null ? null : string.Join(", ", missing);
        }

        static ToolResult Execute(ToolDef def, JsonValue args, bool agent, bool confirmRequested, string originalTool, JsonValue originalArgs)
        {
            def = def.ForCall(args);   // read-only actions of mutating tools count as reads
            var caller = Caller;                         // how the call is recorded (ActionLog, plan card)
            // The Brain's CLI turn this call belongs to: only calls of Rimling's own CLI session (AgentToken) are
            // bound to it; its policy, action budget, cancellation and "do all of it" trust apply. Calls with the
            // normal token come from external clients: never bound to a Brain turn, so they never inherit the
            // autopilot's opt-in or a turn's trust and always follow the normal approval rules. The game generation
            // is captured now so nothing is applied to a game loaded while the call waited.
            var turn = agent ? AgentTurnContext.Current : null;
            int gameGen = AgentTurnContext.GameGeneration;
            string batchId = "mcp-" + Interlocked.Increment(ref batchSeq);
            PlannedCall held = null;

            // Rimling's own CLI only acts inside a Brain turn: after the turn ended (cancelled, finished, game
            // changed) its late calls may still read, but never change anything or raise a card.
            if (agent && turn == null && (def.Mutates || def.Name == BatchTool || def.Name == AgentTurn.RememberTool))
                return ToolResult.Fail("cancelled", AgentTurn.EndedMessage);

            if (turn != null)
            {
                if (turn.Ended) return ToolResult.Fail("cancelled", AgentTurn.EndedMessage);
                // Refused up front, so the player never sees a card for something this turn may not do.
                // apply_actions items are checked one by one when the batch runs.
                var block = turn.PolicyBlock(def);
                if (block != null) return block;
                if (def.Mutates && def.Name != BatchTool && turn.OutOfActions) return turn.LimitReached();
            }

            // Approval (PlanBroker.NeedsApproval, settings.approvalMode) follows the turn's caller: Rimling's own brain
            // (Brain/Autopilot, bound turns only) may have time trust; autopilot turns only ask when the model set
            // "confirm"; in mode Auto every caller only asks when the model set "confirm". Turns that may not change
            // anything need no card: forbidden changes are refused, offer_pact shows its own card, secret_prank is exempt.
            var approvalCaller = turn != null ? turn.Caller : caller;
            bool policyMayAct = turn == null || turn.Policy == AgentTurnPolicy.Full || turn.Policy == AgentTurnPolicy.ReadsPlusListed;
            bool needsApproval = policyMayAct && !ApprovalExempt(def.Name) && PlanBroker.NeedsApproval(def, approvalCaller, confirmRequested);
            if (needsApproval && def.Name == BatchTool) needsApproval = BatchNeedsApproval(args, approvalCaller, confirmRequested);
            if (needsApproval)
            {
                // Preview first (also enforces tier + scope, so a forbidden call never bothers the player).
                // For apply_actions the registry's preview lists every inner change on its own line.
                var preview = ToolRegistry.InvokeFromWorker(def.Name, args, new ToolContext { OriginalTool = originalTool, OriginalArgs = originalArgs, Caller = caller, DryRun = true, BatchId = batchId, Turn = turn, GameGeneration = gameGen }, PreviewTimeoutMs);
                if (!preview.Ok) return preview;
                held = new PlannedCall
                {
                    Tool = def.Name,
                    Args = args,
                    Preview = string.IsNullOrEmpty(preview.Text) ? ToolRegistry.DefaultPreview(def, args) : preview.Text,
                    Tier = def.Name == BatchTool ? HighestInnerTier(args) : def.Tier
                };
                bool accepted = PlanBroker.HoldForApproval(held, caller, turn: turn);
                if (!accepted)
                {
                    var declined = turn != null && turn.Ended
                        ? ToolResult.Fail("cancelled", AgentTurn.EndedMessage)
                        : ToolResult.Fail("declined_by_user", "The player declined this action (or did not answer in time). Do not retry it unless the player asks for it.");
                    held.Result = declined;
                    return declined;
                }
            }

            // ToolRegistry re-checks turn, cancellation and game on the main thread right before anything changes.
            var result = ToolRegistry.InvokeFromWorker(def.Name, args, new ToolContext { OriginalTool = originalTool, OriginalArgs = originalArgs, Caller = caller, BatchId = batchId, Turn = turn, GameGeneration = gameGen, Confirmed = held != null }, CallTimeoutMs);
            if (held != null) held.Result = result;
            return result;
        }

        // A batch only needs the player's OK when it really changes something: not for dry_run previews and
        // not when every inner action is a read.
        static bool BatchNeedsApproval(JsonValue args, ToolCaller caller, bool confirmRequested)
        {
            if (args.GetBool("dry_run")) return false;
            var list = args["actions"];
            if (list == null || !list.IsArray) return false;
            foreach (var item in list.Arr)
            {
                if (item == null || !item.IsObject) continue;
                var inner = ToolRegistry.Get(item.GetString("tool"));
                if (inner != null && inner.Name != BatchTool && !ApprovalExempt(inner.Name) && PlanBroker.NeedsApproval(inner, caller, confirmRequested)) return true;
            }
            return false;
        }

        // The plan card shows the batch with the tier of its strongest inner action that is allowed to run.
        static ToolTier HighestInnerTier(JsonValue args)
        {
            var tier = ToolTier.Observe;
            var list = args["actions"];
            if (list == null || !list.IsArray) return tier;
            foreach (var item in list.Arr)
            {
                var inner = item != null && item.IsObject ? ToolRegistry.Get(item.GetString("tool")) : null;
                if (inner != null && inner.Mutates && ToolRegistry.TierAllowed(inner.Tier, out _) && (int)inner.Tier > (int)tier) tier = inner.Tier;
            }
            return tier;
        }

        const string GameBusyMessage = "The game did not respond in time (it may be loading, frozen, or minimized without 'Run in background'). Try again shortly.";
    }
}
