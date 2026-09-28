using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // Codex as a persistent `codex app-server` (JSON-RPC over stdio, one JSON per line, no "jsonrpc" field;
    // research/cli-motors.md §B.4, live-verified with 0.153.4):
    //   initialize → initialized → config/read (verify the player's own MCP servers are off)
    //   → thread/start {baseInstructions = our system prompt, sandbox read-only, approvals never, ephemeral}
    //   → turn/start per message → stream until turn/completed; interrupt = turn/interrupt.
    // Rimling's MCP server is configured per process with -c overrides (token via bearer_token_env_var);
    // shell/web/plugins/... are disabled with --disable. The player's config.toml is never written.
    public sealed class CodexBackend : CliBackendBase, ILlmSteerable
    {
        static readonly string[] DisabledFeatures =
        {
            "shell_tool", "unified_exec", "apps", "plugins", "memories", "multi_agent", "image_generation", "view_image",
            "browser_use", "computer_use", "goals", "skill_search", "tool_suggest", "sleep_tool", "hooks",
        };

        sealed class Pending
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public JsonValue Msg;
        }

        readonly Dictionary<long, Pending> pending = new Dictionary<long, Pending>();
        readonly HashSet<string> extraDisabled = new HashSet<string>(StringComparer.Ordinal);
        long nextId;
        string threadId, threadModel, activeTurnId;
        long totIn, totCached, totOut;   // thread-cumulative token usage

        public CodexBackend() : base(CliKind.Codex) { }

        protected override void OnSessionStopped()
        {
            threadId = null; activeTurnId = null;
            lock (pending)
            {
                foreach (var p in pending.Values) p.Done.Set();
                pending.Clear();
            }
        }

        protected override bool StartSession(CliSessionSpec s, string resumeId, CancellationToken ct, out string error)
        {
            error = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var off = new HashSet<string>(UserMcpServerNames(), StringComparer.Ordinal);
                off.UnionWith(extraDisabled);
                off.Remove("rimling");

                var env = CliEnv.ForBinary(s.Exe);
                env["RIMLING_MCP_TOKEN"] = s.McpToken;
                var q = new CliQueue();
                CliProcess p = null;
                p = CliProcess.Start("codex", s.Exe, BuildArgs(s, off), s.WorkDir, env,
                    line => HandleLine(p, q, line), q.Close, s.McpToken, out string startErr);
                if (p == null)
                {
                    error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(startErr));
                    return false;
                }
                SetSession(p, q);

                var init = Rpc(p, "initialize", CliJson.Obj(
                    "clientInfo", CliJson.Obj("name", "rimling", "title", "Rimling (RimWorld mod)", "version", ModVersion()),
                    "capabilities", CliJson.Obj("experimentalApi", true)), 20000, ct);
                if (init == null || init["result"] == null)
                {
                    error = RpcFailure(p, init, ct);
                    return false;
                }
                p.SendJson(CliJson.Obj("method", "initialized"));

                // The app-server has no --ignore-user-config: make sure none of the player's MCP servers is active.
                var cfg = Rpc(p, "config/read", CliJson.Obj("includeLayers", false), 10000, ct);
                if (cfg == null || cfg["result"] == null)
                {
                    if (ct.IsCancellationRequested || p.Exited) { error = RpcFailure(p, cfg, ct); return false; }
                    // Cannot verify that the player's own MCP servers are off: fail closed.
                    RLog.Warn("cli: codex config/read gave no result - cannot verify the player's MCP servers are off: "
                              + CliErrors.Short(CliJson.Str(CliJson.Path(cfg, "error"), "message") ?? "no answer", 200));
                    error = CliText.T("Rimling.Cli.Err.CodexForeignTools", Name);
                    return false;
                }
                var stillOn = EnabledForeignServers(CliJson.Path(cfg, "result", "config", "mcp_servers"));
                stillOn.ExceptWith(off);
                if (stillOn.Count > 0)
                {
                    if (attempt == 0)
                    {
                        extraDisabled.UnionWith(stillOn);
                        RLog.Debug("cli: codex restarting to switch off " + stillOn.Count + " of the player's MCP servers");
                        StopSession(true);
                        continue;
                    }
                    // Fail closed: the player's own tool servers may reach files or a shell; never run the
                    // game-driven agent with them attached.
                    RLog.Warn("cli: codex still has " + stillOn.Count + " of the player's MCP servers active - not starting");
                    error = CliText.T("Rimling.Cli.Err.CodexForeignTools", Name);
                    return false;
                }

                var ts = Rpc(p, "thread/start", CliJson.Obj(
                    "model", string.IsNullOrEmpty(s.Model) ? CliKinds.DefaultModel(Kind) : s.Model,
                    "cwd", s.WorkDir,
                    "approvalPolicy", "never",
                    "sandbox", "read-only",
                    "ephemeral", true,
                    "baseInstructions", s.SystemPrompt), 30000, ct);
                var thread = CliJson.Path(ts, "result", "thread");
                string tid = thread?.GetString("id");
                if (string.IsNullOrEmpty(tid))
                {
                    string msg = CliJson.Str(CliJson.Path(ts, "error"), "message");
                    error = msg != null ? CliErrors.Friendly(Kind, msg, s.Model) : RpcFailure(p, ts, ct);
                    return false;
                }
                threadId = tid;
                threadModel = thread.GetString("model") ?? s.Model;
                totIn = totCached = totOut = 0;
                return true;
            }
            error = CliText.T("Rimling.Cli.Err.StartFailed", Name, "config");
            return false;
        }

        List<string> BuildArgs(CliSessionSpec s, HashSet<string> off)
        {
            // Values without quotes: codex parses them as TOML and falls back to the raw string (verified).
            var a = new List<string>
            {
                "app-server",
                "-c", "mcp_servers.rimling.url=" + s.McpUrl,
                "-c", "mcp_servers.rimling.bearer_token_env_var=RIMLING_MCP_TOKEN",
                "-c", "mcp_servers.rimling.default_tools_approval_mode=approve",
                "-c", "mcp_servers.rimling.tool_timeout_sec=200",
                "-c", "mcp_servers.rimling.enabled=true",
                "-c", "web_search=disabled",
                "-c", "skills.include_instructions=false",
                "-c", "include_permissions_instructions=false",
                "-c", "include_environment_context=false",
                "-c", "tools.update_plan.enabled=false",
                "-c", "notify=[]",
            };
            foreach (var name in off)
            {
                a.Add("-c");
                a.Add("mcp_servers." + TomlKey(name) + ".enabled=false");
            }
            foreach (var f in DisabledFeatures) { a.Add("--disable"); a.Add(f); }
            return a;
        }

        static string TomlKey(string name) =>
            Regex.IsMatch(name, "^[A-Za-z0-9_-]+$") ? name : "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // Server names from the player's config.toml ([mcp_servers.<name>] tables). Read-only.
        static IEnumerable<string> UserMcpServerNames()
        {
            var res = new List<string>();
            try
            {
                string home = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrEmpty(home)) home = Path.Combine(CliPaths.UserHome, ".codex");
                string file = Path.Combine(home, "config.toml");
                if (!File.Exists(file)) return res;
                var rx = new Regex("^\\s*\\[\\s*mcp_servers\\s*\\.\\s*(?:\"([^\"]+)\"|'([^']+)'|([A-Za-z0-9_-]+))\\s*\\]", RegexOptions.Multiline);
                foreach (Match m in rx.Matches(File.ReadAllText(file)))
                {
                    string n = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                    if (!string.IsNullOrEmpty(n) && !res.Contains(n)) res.Add(n);
                }
            }
            catch (Exception e) { RLog.Debug("cli: reading codex config failed: " + e.Message); }
            return res;
        }

        static HashSet<string> EnabledForeignServers(JsonValue servers)
        {
            var res = new HashSet<string>(StringComparer.Ordinal);
            if (servers == null || !servers.IsObject) return res;
            foreach (var k in servers.Keys)
            {
                if (k == "rimling") continue;
                var v = servers[k];
                if (v == null || !v.IsObject || v.GetBool("enabled", true)) res.Add(k);
            }
            return res;
        }

        // ---------------- JSON-RPC plumbing ----------------

        void HandleLine(CliProcess p, CliQueue q, string line)
        {
            var m = JsonValue.Parse(line);
            if (m == null || !m.IsObject) return;
            bool hasId = m.Has("id"), hasMethod = m.Has("method");
            if (hasId && hasMethod) { AnswerServerRequest(p, m); return; }
            if (hasId)
            {
                long id = (long)m["id"].AsDouble(-1);
                Pending pd;
                lock (pending) pending.TryGetValue(id, out pd);
                if (pd != null) { pd.Msg = m; pd.Done.Set(); }
                return;
            }
            if (hasMethod) q.Push(m);
        }

        JsonValue Rpc(CliProcess p, string method, JsonValue prms, int timeoutMs, CancellationToken ct)
        {
            if (p == null) return null;
            long id = Interlocked.Increment(ref nextId);
            var pd = new Pending();
            lock (pending) pending[id] = pd;
            try
            {
                if (!p.SendJson(CliJson.Obj("id", id, "method", method, "params", prms ?? JsonValue.NewObject()))) return null;
                var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!pd.Done.Wait(200))
                {
                    if (ct.IsCancellationRequested || p.Exited || DateTime.UtcNow > until) return null;
                }
                return pd.Msg;
            }
            finally { lock (pending) pending.Remove(id); }
        }

        void SendNoWait(CliProcess p, string method, JsonValue prms)
        {
            long id = Interlocked.Increment(ref nextId);
            p?.SendJson(CliJson.Obj("id", id, "method", method, "params", prms));
        }

        string RpcFailure(CliProcess p, JsonValue resp, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return CliText.T("Rimling.Cli.Err.Cancelled");
            string msg = CliJson.Str(CliJson.Path(resp, "error"), "message");
            if (msg == null) msg = p.StderrTail();
            if (!string.IsNullOrEmpty(msg))
            {
                string low = msg.ToLowerInvariant();
                if (CliErrors.IsAuth(low) || CliErrors.IsLimit(low) || CliErrors.IsModel(low)) return CliErrors.Friendly(Kind, msg, null);
                RLog.Warn("cli: codex start problem: " + CliErrors.Short(msg, 400));
            }
            return CliText.T("Rimling.Cli.Err.StartFailed", Name, string.IsNullOrEmpty(msg) ? "no answer" : CliErrors.Short(msg, 160));
        }

        // Server → client requests must always be answered, or the turn hangs. Rimling only allows its MCP tools.
        void AnswerServerRequest(CliProcess p, JsonValue m)
        {
            if (p == null) { lock (StateGate) p = Proc; }
            if (p == null) return;
            string method = m.GetString("method");
            var prms = m["params"];
            JsonValue result = null;
            switch (method)
            {
                case "item/commandExecution/requestApproval":
                case "item/fileChange/requestApproval":
                    result = CliJson.Obj("decision", "decline");
                    break;
                case "execCommandApproval":
                case "applyPatchApproval":
                    result = CliJson.Obj("decision", CliJson.Obj("denied", CliJson.Obj("rejection", "Rimling only allows its own game tools.")));
                    break;
                case "item/permissions/requestApproval":
                    result = CliJson.Obj("permissions", JsonValue.NewObject(), "scope", "turn");
                    break;
                case "mcpServer/elicitation/request":
                    bool ours = prms?.GetString("serverName") == "rimling" && prms?.GetString("mode") != "url";
                    result = ours ? CliJson.Obj("action", "accept", "content", JsonValue.NewObject()) : CliJson.Obj("action", "decline");
                    break;
                case "item/tool/requestUserInput":
                    result = CliJson.Obj("answers", JsonValue.NewObject());
                    break;
                case "item/tool/call":
                    result = CliJson.Obj("success", false, "contentItems",
                        CliJson.Arr(CliJson.Obj("type", "inputText", "text", "Unknown tool. Use the rimling MCP tools.")));
                    break;
                case "currentTime/read":
                    result = CliJson.Obj("currentTimeAt", (double)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    break;
            }
            var reply = JsonValue.NewObject();
            reply["id"] = m["id"];
            if (result != null) reply["result"] = result;
            else reply["error"] = CliJson.Obj("code", -32601, "message", "not supported by Rimling");
            if (method != "currentTime/read") RLog.Debug("cli: codex asked " + method + (result != null ? " (answered)" : " (refused)"));
            p.SendJson(reply);
        }

        // ---------------- turns ----------------

        protected override CliTurnResult RunTurn(CliSessionSpec s, string text, CancellationToken ct, TurnClock clock)
        {
            var r = new CliTurnResult { Model = threadModel };
            CliProcess p; CliQueue q;
            lock (StateGate) { p = Proc; q = Events; }
            string tid = threadId;
            r.SessionId = tid;
            if (p == null || q == null || tid == null) { r.ProcessDied = true; return r; }
            q.Clear();
            long startIn = totIn, startCached = totCached, startOut = totOut;

            var turnParams = CliJson.Obj(
                "threadId", tid,
                "input", CliJson.Arr(CliJson.Obj("type", "text", "text", text)));
            if (!string.IsNullOrEmpty(s.Effort)) turnParams["effort"] = CliJson.Val(s.Effort); // "" = the model's own default
            var resp = Rpc(p, "turn/start", turnParams, 30000, ct);
            string turnId = CliJson.Path(resp, "result", "turn")?.GetString("id");
            if (turnId == null)
            {
                if (StoppedOnPurpose(p, ct)) { r.Cancelled = true; return r; }
                if (p.Exited) { r.ProcessDied = true; r.Detail = p.StderrTail(); return r; }
                r.Error = CliJson.Str(CliJson.Path(resp, "error"), "message") ?? "turn/start: no answer";
                StopSession(false); // unknown state: start clean next time
                return r;
            }

            activeTurnId = turnId;
            var finalParts = new List<string>();
            string lastMsg = null, errMsg = null;
            bool interrupted = false;
            DateTime interruptAt = DateTime.MinValue;
            while (true)
            {
                if (!interrupted && (ct.IsCancellationRequested || clock.Expired))
                {
                    r.Cancelled = ct.IsCancellationRequested;
                    r.TimedOut = !r.Cancelled;
                    SendNoWait(p, "turn/interrupt", CliJson.Obj("threadId", tid, "turnId", turnId));
                    interrupted = true;
                    interruptAt = DateTime.UtcNow;
                }
                if (interrupted && (DateTime.UtcNow - interruptAt).TotalSeconds > 8)
                {
                    StopSession(false);
                    return r;
                }

                var ev = q.Take(250, out bool eof);
                if (eof)
                {
                    // A queue closed by Reset/Shutdown on another thread is a cancel, not a crash (no backoff).
                    if (!interrupted)
                    {
                        if (StoppedOnPurpose(p, ct)) r.Cancelled = true;
                        else { r.ProcessDied = true; r.Detail = p.StderrTail(); }
                    }
                    return r;
                }
                if (ev == null) continue;
                string method = ev.GetString("method", "");
                var prm = ev["params"];
                string evTurn = prm?.GetString("turnId") ?? CliJson.Path(prm, "turn")?.GetString("id");
                if (evTurn != null && evTurn != turnId) continue;
                if (method.StartsWith("item/", StringComparison.Ordinal) || method == "turn/completed") clock.Touch();

                switch (ev.GetString("method"))
                {
                    case "item/completed":
                    {
                        var item = prm?["item"];
                        string type = item?.GetString("type");
                        if (type == "agentMessage")
                        {
                            string phase = item.GetString("phase", "");
                            if (phase == "analysis" || phase == "reasoning" || phase == "thinking") break;
                            string t = item.GetString("text");
                            if (!string.IsNullOrWhiteSpace(t))
                            {
                                t = Rimling.Llm.ChatWire.StripThinking(t);
                                lastMsg = t;
                                SessionLog.Write("cli_text", o => o.Set("cli", Id).Set("text", t).Set("phase", item.GetString("phase", "")));
                                if (item.GetString("phase") == "final_answer") finalParts.Add(t);
                            }
                        }
                        else if (type == "mcpToolCall")
                        {
                            r.ToolCalls++;
                            RLog.Debug("cli: codex used " + item.GetString("tool") + " (" + item.GetString("status") + ")");
                        }
                        else if (type == "commandExecution" || type == "fileChange")
                            RLog.Debug("cli: codex attempted " + type + " (should be disabled)");
                        break;
                    }
                    case "thread/tokenUsage/updated":
                    {
                        var tot = CliJson.Path(prm, "tokenUsage", "total");
                        if (tot != null)
                        {
                            totIn = (long)tot.GetDouble("inputTokens");
                            totCached = (long)tot.GetDouble("cachedInputTokens");
                            totOut = (long)tot.GetDouble("outputTokens");
                        }
                        break;
                    }
                    case "error":
                        if (!(prm?.GetBool("willRetry") ?? false))
                        {
                            var e = prm?["error"];
                            errMsg = e?.GetString("message") ?? errMsg;
                            string more = e?.GetString("additionalDetails");
                            if (!string.IsNullOrEmpty(more)) errMsg += " " + more;
                        }
                        break;
                    case "mcpServer/startupStatus/updated":
                        if (prm?.GetString("name") == "rimling" && prm.GetString("status") == "failed")
                            RLog.Warn("cli: codex could not reach Rimling's tool server");
                        break;
                    case "account/rateLimits/updated":
                        RLog.Debug("cli: codex weekly limit used " + CliJson.Str(CliJson.Path(prm, "rateLimits", "primary"), "usedPercent") + " %");
                        break;
                    case "turn/completed":
                    {
                        var turn = prm?["turn"];
                        string status = turn?.GetString("status");
                        r.InputTokens = (int)Math.Max(0, totIn - startIn);
                        r.CachedTokens = (int)Math.Max(0, totCached - startCached);
                        r.OutputTokens = (int)Math.Max(0, totOut - startOut);
                        if (status == "completed")
                        {
                            r.Ok = true;
                            r.Cancelled = r.TimedOut = false;
                            r.Text = finalParts.Count > 0 ? string.Join("\n\n", finalParts.ToArray()) : lastMsg ?? "";
                        }
                        else if (status != "interrupted" || !interrupted)
                        {
                            r.Error = CliJson.Str(CliJson.Path(turn, "error"), "message") ?? errMsg ?? status ?? "failed";
                        }
                        activeTurnId = null;
                        return r;
                    }
                }
            }
        }

        public bool TrySteer(string text)
        {
            CliProcess p; string tid, turn;
            lock (StateGate) { p = Proc; tid = threadId; turn = activeTurnId; }
            if (p == null || p.Exited || tid == null || turn == null || string.IsNullOrWhiteSpace(text)) return false;
            SendNoWait(p, "turn/steer", CliJson.Obj("threadId", tid, "expectedTurnId", turn,
                "input", CliJson.Arr(CliJson.Obj("type", "text", "text", text))));
            var context = AgentTurnContext.Current;
            using (SessionLog.BeginContext(context?.BrainTurnId ?? 0, context?.ModelRound ?? 0, context?.RequestId))
                SessionLog.Write("cli_input", o => o.Set("cli", Id).Set("phase", "steer_submitted").Set("text", text));
            return true; // submission only; stale-turn rejection is harmless; MCP hint remains queued
        }

        static string ModVersion()
        {
            try { return typeof(CodexBackend).Assembly.GetName().Version.ToString(); } catch (Exception) { return "0.1.0"; }
        }
    }
}
