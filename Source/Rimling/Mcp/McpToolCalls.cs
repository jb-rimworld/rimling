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
        const int ListTimeoutMs = 10000;
        const int PreviewTimeoutMs = 15000;
        const int CallTimeoutMs = 60000;
        const string BatchTool = "apply_actions";
        static int batchSeq;

        // Who MCP calls act as. ToolCaller.Mcp by default (approval rules for Mcp apply).
        public static ToolCaller Caller = ToolCaller.Mcp;

        // ---------- tools/list ----------

        public static JsonValue ListTools()
        {
            List<ToolDef> defs;
            try { defs = RimlingMainThread.Run(() => ToolRegistry.Available(), ListTimeoutMs); }
            catch (TimeoutException) { throw new McpRpcException(McpRpc.InternalError, GameBusyMessage); }
            var s = RimlingMod.Settings;
            bool askFirst = s != null && s.confirmMode == ConfirmMode.AskFirst;
            var tools = JsonValue.NewArray();
            if (defs != null) foreach (var d in defs) if (d != null) tools.Add(Describe(d, askFirst));
            return JsonValue.NewObject().Set("tools", tools);
        }

        static JsonValue Describe(ToolDef d, bool askFirst)
        {
            var schema = JsonValue.ParseOrNull(d.ParametersSchema);
            if (schema == null || !schema.IsObject) schema = JsonValue.NewObject();
            if (!schema.Has("type")) schema.Set("type", "object");
            if (schema["properties"] == null || !schema["properties"].IsObject) schema["properties"] = JsonValue.NewObject();

            bool mayChange = d.Mutates || d.Name == BatchTool;
            string desc = d.Description ?? "";
            if (d.Mutates) desc += askFirst ? " [Changes the game; waits for the player's approval in-game.]" : " [Changes the game.]";
            var annotations = JsonValue.NewObject()
                .Set("readOnlyHint", !mayChange)
                .Set("destructiveHint", d.Tier == ToolTier.Destructive)
                .Set("idempotentHint", !mayChange)
                .Set("openWorldHint", false);
            return JsonValue.NewObject()
                .Set("name", d.Name)
                .Set("description", desc)
                .Set("inputSchema", schema)
                .Set("annotations", annotations);
        }

        // ---------- tools/call ----------

        public static JsonValue CallTool(JsonValue prms)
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
                var parsed = JsonValue.ParseOrNull(args.Str);
                if (parsed == null || !parsed.IsObject) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: 'arguments' must be a JSON object.");
                args = parsed;
            }
            else if (!args.IsObject) throw new McpRpcException(McpRpc.InvalidParams, "Invalid params: 'arguments' must be a JSON object.");

            ToolResult r;
            string missing = MissingRequired(def, args);
            if (missing != null) r = ToolResult.Fail("invalid_args", "Missing required argument(s): " + missing + ". See the tool's inputSchema.");
            else
            {
                try { r = Execute(def, args) ?? ToolResult.Fail("failed", "The tool returned nothing."); }
                catch (TimeoutException) { r = ToolResult.Fail("failed", GameBusyMessage); }
                catch (Exception e)
                {
                    McpLog.Warn("call-" + name, "tools/call " + name + " failed: " + e);
                    r = ToolResult.Fail("failed", name + " failed: " + e.Message);
                }
            }
            var content = JsonValue.NewArray();
            content.Add(JsonValue.NewObject().Set("type", "text").Set("text", r.ToModelString()));
            return JsonValue.NewObject().Set("content", content).Set("isError", !r.Ok);
        }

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

        static ToolResult Execute(ToolDef def, JsonValue args)
        {
            var caller = Caller;
            string batchId = "mcp-" + Interlocked.Increment(ref batchSeq);
            PlannedCall held = null;

            bool needsApproval = PlanBroker.NeedsApproval(def, caller);
            if (needsApproval && def.Name == BatchTool) needsApproval = BatchNeedsApproval(args, caller);
            if (needsApproval)
            {
                // Preview first (also enforces tier + scope, so a forbidden call never bothers the player).
                // For apply_actions the registry's preview lists every inner change on its own line.
                var preview = ToolRegistry.InvokeFromWorker(def.Name, args, new ToolContext { Caller = caller, DryRun = true, BatchId = batchId }, PreviewTimeoutMs);
                if (!preview.Ok) return preview;
                held = new PlannedCall
                {
                    Tool = def.Name,
                    Args = args,
                    Preview = string.IsNullOrEmpty(preview.Text) ? ToolRegistry.DefaultPreview(def, args) : preview.Text,
                    Tier = def.Name == BatchTool ? HighestInnerTier(args) : def.Tier
                };
                bool accepted = PlanBroker.HoldForApproval(held, caller);
                if (!accepted)
                {
                    var declined = ToolResult.Fail("declined_by_user", "The player declined this action (or did not answer in time). Do not retry it unless the player asks for it.");
                    held.Result = declined;
                    return declined;
                }
            }

            var result = ToolRegistry.InvokeFromWorker(def.Name, args, new ToolContext { Caller = caller, BatchId = batchId }, CallTimeoutMs);
            if (held != null) held.Result = result;
            return result;
        }

        // A batch only needs the player's OK when it really changes something: not for dry_run previews and
        // not when every inner action is a read.
        static bool BatchNeedsApproval(JsonValue args, ToolCaller caller)
        {
            if (args.GetBool("dry_run")) return false;
            var list = args["actions"];
            if (list == null || !list.IsArray) return false;
            foreach (var item in list.Arr)
            {
                if (item == null || !item.IsObject) continue;
                var inner = ToolRegistry.Get(item.GetString("tool"));
                if (inner != null && inner.Name != BatchTool && PlanBroker.NeedsApproval(inner, caller)) return true;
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
