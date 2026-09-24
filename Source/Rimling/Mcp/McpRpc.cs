using System;
using Rimling.Core;

namespace Rimling.Mcp
{
    // A JSON-RPC protocol error (becomes an "error" object instead of a tool result).
    internal sealed class McpRpcException : Exception
    {
        public readonly int Code;
        public McpRpcException(int code, string message) : base(message) { Code = code; }
    }

    // Outcome of one HTTP POST body: status code, JSON body (null = empty body) and whether a new session began.
    internal sealed class McpRpcOutcome
    {
        public int Status;
        public string Json;
        public bool NewSession;
    }

    // JSON-RPC 2.0 dispatcher for MCP over Streamable HTTP (non-SSE: every reply is application/json).
    // Runs on the MCP request thread; everything that touches the game is marshalled by McpToolCalls.
    internal static class McpRpc
    {
        public const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, InternalError = -32603;
        public const string LatestProtocol = "2025-06-18";
        static readonly string[] SupportedProtocols = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };

        const string Instructions =
            "Rimling is a companion creature mod running INSIDE the player's live RimWorld game. Every tool here reads or changes the real, " +
            "running game right now (main menu, new-game setup pages, or a loaded colony) and the player sees the result immediately. " +
            "Look before acting: start with an observe tool such as get_screen. Batch related changes into ONE apply_actions call " +
            "instead of many single calls. Changing tools may block until the player approves them in the game; if a call returns " +
            "'declined_by_user', do not retry it - ask the player instead. 'forbidden' means the player's permission settings lock that " +
            "tool. 'not_allowed' or 'limit_reached' means you may not change more right now - tell the player instead. 'game_changed' " +
            "means another game was loaded meanwhile: look again before acting. 'wrong_scope' means the tool does not work on the current " +
            "screen (see the note in its description). 'unavailable' can mean the game is busy loading or generating a map: wait a moment. " +
            "The ui_* tools (if present) are a last-resort fallback for windows without a dedicated tool. Keep changes minimal " +
            "and tell the player what you did.";

        // agent: the request was authenticated with the AgentToken (Rimling's own CLI brain session).
        public static McpRpcOutcome HandleBody(string body, bool agent = false)
        {
            string trimmed = body?.Trim() ?? "";
            // Core's JsonValue.Parse is tolerant (partial objects on truncated input) and recursive: validate strictly
            // first so malformed bodies get -32700 and absurd nesting never reaches the recursive parser.
            string syntaxError = McpJsonCheck.Validate(trimmed);
            if (syntaxError != null)
                return new McpRpcOutcome { Status = 400, Json = Error(null, ParseError, "Parse error: " + syntaxError + ".").ToJson() };
            JsonValue root = JsonValue.Parse(trimmed);
            var outcome = new McpRpcOutcome();
            if (root.IsArray)
            {
                if (root.Count == 0)
                {
                    outcome.Status = 400;
                    outcome.Json = Error(null, InvalidRequest, "Invalid Request: empty batch.").ToJson();
                    return outcome;
                }
                var responses = JsonValue.NewArray();
                foreach (var item in root.Arr)
                {
                    var r = HandleOne(item, outcome, agent, out _);
                    if (r != null) responses.Add(r);
                }
                if (responses.Count == 0) { outcome.Status = 202; return outcome; }
                outcome.Status = 200;
                outcome.Json = responses.ToJson();
                return outcome;
            }
            if (root.IsObject)
            {
                var r = HandleOne(root, outcome, agent, out bool invalid);
                if (r == null) { outcome.Status = 202; return outcome; }
                outcome.Status = invalid ? 400 : 200;
                outcome.Json = r.ToJson();
                return outcome;
            }
            // Well-formed JSON, but a bare string/number/bool/null is not a JSON-RPC message.
            return new McpRpcOutcome { Status = 400, Json = Error(null, InvalidRequest, "Invalid Request: the body must be a JSON-RPC object or batch array.").ToJson() };
        }

        // Returns the response object, or null for notifications / client responses (→ 202).
        static JsonValue HandleOne(JsonValue msg, McpRpcOutcome outcome, bool agent, out bool invalid)
        {
            invalid = false;
            if (msg == null || !msg.IsObject) { invalid = true; return Error(null, InvalidRequest, "Invalid Request: expected an object."); }
            var id = msg["id"];
            bool hasId = id != null && !id.IsNull;
            if (hasId && !id.IsString && !id.IsNumber) { invalid = true; return Error(null, InvalidRequest, "Invalid Request: id must be a string or number."); }
            if (msg.Has("jsonrpc") && msg.GetString("jsonrpc") != "2.0") { invalid = true; return Error(hasId ? id : null, InvalidRequest, "Invalid Request: jsonrpc must be \"2.0\"."); }
            var methodValue = msg["method"];
            if (methodValue == null || !methodValue.IsString || string.IsNullOrEmpty(methodValue.Str))
            {
                if (msg.Has("result") || msg.Has("error")) return null;   // a response from the client: accepted, nothing to answer
                invalid = true;
                return Error(hasId ? id : null, InvalidRequest, "Invalid Request: method is missing.");
            }
            string method = methodValue.Str;
            var prms = msg["params"];
            if (prms != null && !prms.IsNull && !prms.IsObject && !prms.IsArray)
            {
                if (!hasId) return null;
                return Error(id, InvalidParams, "Invalid params: params must be an object.");
            }
            if (!hasId)
            {
                RLog.Debug("mcp notification " + method);
                return null;   // notifications/initialized, notifications/cancelled, ... → 202
            }
            try
            {
                RLog.Debug("mcp " + method);
                return Result(id, Dispatch(method, prms, outcome, agent));
            }
            catch (McpRpcException e) { return Error(id, e.Code, e.Message); }
            catch (Exception e)
            {
                McpLog.Warn("dispatch-" + method, "MCP " + method + " failed: " + e);
                return Error(id, InternalError, "Internal error: " + e.Message);
            }
        }

        static JsonValue Dispatch(string method, JsonValue prms, McpRpcOutcome outcome, bool agent)
        {
            switch (method)
            {
                case "initialize":
                    outcome.NewSession = true;
                    return Initialize(prms);
                case "ping":
                case "logging/setLevel":
                    return JsonValue.NewObject();
                case "tools/list":
                    return McpToolCalls.ListTools();
                case "tools/call":
                    return McpToolCalls.CallTool(prms, agent);
                // Not advertised, but answered politely for clients that ask anyway.
                case "resources/list":
                    return JsonValue.NewObject().Set("resources", JsonValue.NewArray());
                case "resources/templates/list":
                    return JsonValue.NewObject().Set("resourceTemplates", JsonValue.NewArray());
                case "prompts/list":
                    return JsonValue.NewObject().Set("prompts", JsonValue.NewArray());
                default:
                    throw new McpRpcException(MethodNotFound, "Method not found: " + method);
            }
        }

        static JsonValue Initialize(JsonValue prms)
        {
            string requested = prms != null && prms.IsObject ? prms.GetString("protocolVersion") : null;
            string version = LatestProtocol;
            foreach (var v in SupportedProtocols) if (v == requested) version = v;
            var capabilities = JsonValue.NewObject().Set("tools", JsonValue.NewObject().Set("listChanged", false));
            var serverInfo = JsonValue.NewObject().Set("name", "rimling").Set("title", "Rimling").Set("version", ServerVersion());
            return JsonValue.NewObject()
                .Set("protocolVersion", version)
                .Set("capabilities", capabilities)
                .Set("serverInfo", serverInfo)
                .Set("instructions", Instructions);
        }

        public static string ServerVersion()
        {
            try
            {
                var v = typeof(McpRpc).Assembly.GetName().Version;
                return v == null ? "0.1.0" : v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
            catch { return "0.1.0"; }
        }

        static JsonValue Result(JsonValue id, JsonValue result) =>
            JsonValue.NewObject().Set("jsonrpc", "2.0").Set("id", id).Set("result", result ?? JsonValue.NewObject());

        public static JsonValue Error(JsonValue id, int code, string message) =>
            JsonValue.NewObject().Set("jsonrpc", "2.0").Set("id", id ?? JsonValue.Null())
                .Set("error", JsonValue.NewObject().Set("code", code).Set("message", message ?? "Error"));
    }
}
