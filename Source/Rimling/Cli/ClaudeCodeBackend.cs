using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // Claude Code as a persistent `claude -p --input-format stream-json --output-format stream-json` process
    // (research/cli-motors.md §A, live-verified with 2.1.173):
    //  - MCP only via --mcp-config (file in the private work dir, token through ${RIMLING_MCP_TOKEN} expansion)
    //    + --strict-mcp-config; built-in tools off (--tools ""), only mcp__rimling allowed.
    //  - system prompt via --system-prompt-file (relative path: no spaces/long text in argv, no Windows
    //    command-line limit). Both file forms live-verified 24.09.2026 with 2.1.173 (cwd with a space):
    //    mcp_status "connected" after 0.9 s, server saw the expanded bearer token, persona from the file
    //    was followed, mcp__rimling__* tool ran without permission denial, stderr empty.
    //  - waits for control_request mcp_status == connected before the first turn (race in §A.5-1).
    //  - interrupt via control_request {subtype:"interrupt"}; cost = delta of the per-process total_cost_usd.
    //  - after a crash the same conversation is resumed with --resume <session_id>.
    //  - ClaudeCompatibleBackend reuses all of this with another provider's endpoint (only the environment differs).
    public class ClaudeCodeBackend : CliBackendBase
    {
        const string PromptFile = "system-prompt.txt";
        const string McpFile = "mcp.json";
        double lastCumulativeCost;
        string initModel;

        public ClaudeCodeBackend() : this(CliKind.ClaudeCode) { }
        protected ClaudeCodeBackend(CliKind kind) : base(kind) { }

        protected override bool SupportsResume => true;

        // Extra per-process environment (ClaudeCompatible: provider address, key, models). Never logged.
        protected virtual void AdjustEnv(System.Collections.Generic.Dictionary<string, string> env, CliSessionSpec s) { }
        // Claude Code prices every turn with Anthropic's prices; for other providers that number is meaningless.
        protected virtual bool TrustsReportedCost => true;

        protected override bool StartSession(CliSessionSpec s, string resumeId, CancellationToken ct, out string error)
        {
            error = null;
            try
            {
                CliPaths.WriteText(Path.Combine(s.WorkDir, PromptFile), s.SystemPrompt);
                var server = CliJson.Obj("type", "http", "url", s.McpUrl,
                    "headers", CliJson.Obj("Authorization", "Bearer ${RIMLING_MCP_TOKEN}"));
                CliPaths.WriteText(Path.Combine(s.WorkDir, McpFile), CliJson.Obj("mcpServers", CliJson.Obj("rimling", server)).ToJson());
            }
            catch (Exception e)
            {
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(e.Message));
                return false;
            }

            var args = new List<string>
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--include-partial-messages", // token-level events: lets the turn deadline see that the model is still working
                "--mcp-config", McpFile, "--strict-mcp-config",
                "--tools", "",
                "--allowedTools", "mcp__rimling", // server-level rule covers every mcp__rimling__* tool (§A.1)
                "--permission-mode", "dontAsk",
                "--setting-sources", "",
                "--disable-slash-commands",
            };
            if (!string.IsNullOrWhiteSpace(s.SystemPrompt)) { args.Add("--system-prompt-file"); args.Add(PromptFile); }
            if (!string.IsNullOrEmpty(s.Model)) { args.Add("--model"); args.Add(s.Model); }
            if (!string.IsNullOrEmpty(s.Effort)) { args.Add("--effort"); args.Add(s.Effort); }
            if (!string.IsNullOrEmpty(resumeId)) { args.Add("--resume"); args.Add(resumeId); }

            var env = CliEnv.ForBinary(s.Exe);
            env["RIMLING_MCP_TOKEN"] = s.McpToken;
            env["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1";
            env["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
            env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            env["DISABLE_AUTOUPDATER"] = "1";
            env["MCP_TOOL_TIMEOUT"] = "210000"; // plan cards may hold a tool call for up to 180 s
            AdjustEnv(env, s);

            var q = new CliQueue();
            var p = CliProcess.Start("claude", s.Exe, args, s.WorkDir, env,
                line => { var v = JsonValue.Parse(line); if (v != null && v.IsObject) q.Push(v); },
                q.Close, s.McpToken, out string startErr);
            if (p == null)
            {
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(startErr));
                return false;
            }
            SetSession(p, q);
            lastCumulativeCost = 0;
            initModel = null;
            return WaitMcpConnected(p, q, ct, out error);
        }

        // Polls control_request mcp_status until the rimling server is connected (never logs the reply: it
        // contains the expanded Authorization header).
        bool WaitMcpConnected(CliProcess p, CliQueue q, CancellationToken ct, out string error)
        {
            error = null;
            var until = DateTime.UtcNow.AddSeconds(20);
            int n = 0, unsupported = 0;
            while (DateTime.UtcNow < until)
            {
                if (ct.IsCancellationRequested) { error = CliText.T("Rimling.Cli.Err.Cancelled"); return false; }
                string rid = "rimling-st" + (++n);
                if (!p.SendJson(CliJson.Obj("type", "control_request", "request_id", rid, "request", CliJson.Obj("subtype", "mcp_status"))))
                {
                    error = Died(p);
                    return false;
                }
                var answerBy = DateTime.UtcNow.AddMilliseconds(2000);
                while (DateTime.UtcNow < answerBy)
                {
                    var ev = q.Take(200, out bool eof);
                    if (eof) { error = Died(p); return false; }
                    if (ev == null || ev.GetString("type") != "control_response") continue;
                    var resp = ev["response"];
                    if (resp == null || resp.GetString("request_id") != rid) continue;
                    if (resp.GetString("subtype") != "success")
                    {
                        if (++unsupported >= 3) return true; // older CLI without mcp_status: go ahead
                        break;
                    }
                    string status = RimlingStatus(CliJson.Path(resp, "response", "mcpServers"));
                    if (status == "connected") return true;
                    if (status == "failed" || status == "needs-auth")
                    {
                        error = CliText.T("Rimling.Cli.Err.ToolsNotConnected", Name);
                        return false;
                    }
                    break; // pending
                }
                Thread.Sleep(250);
            }
            error = CliText.T("Rimling.Cli.Err.ToolsNotConnected", Name);
            return false;
        }

        static string RimlingStatus(JsonValue servers)
        {
            if (servers == null || !servers.IsArray) return null;
            foreach (var srv in servers.Arr)
                if (srv != null && srv.GetString("name") == "rimling") return srv.GetString("status");
            return null;
        }

        string Died(CliProcess p)
        {
            string tail = p.StderrTail();
            string low = tail.ToLowerInvariant();
            if (CliErrors.IsAuth(low) || CliErrors.IsLimit(low) || CliErrors.IsModel(low)) return CliErrors.Friendly(Kind, tail, null);
            if (tail.Length > 0) RLog.Warn("cli: claude stopped during start: " + CliErrors.Short(tail, 400));
            return CliText.T("Rimling.Cli.Err.StartFailed", Name, tail.Length > 0 ? CliErrors.Short(tail, 160) : "exit");
        }

        protected override CliTurnResult RunTurn(CliSessionSpec s, string text, CancellationToken ct, TurnClock clock)
        {
            var r = new CliTurnResult();
            CliProcess p; CliQueue q;
            lock (StateGate) { p = Proc; q = Events; }
            if (p == null || q == null) { r.ProcessDied = true; return r; }
            q.Clear();
            if (!p.SendJson(CliJson.Obj("type", "user", "message", CliJson.Obj("role", "user", "content", text))))
            {
                if (StoppedOnPurpose(p, ct)) r.Cancelled = true;
                else { r.ProcessDied = true; r.Detail = p.StderrTail(); }
                return r;
            }

            string lastText = null, model = null;
            bool interrupted = false;
            DateTime interruptAt = DateTime.MinValue;
            while (true)
            {
                if (!interrupted && (ct.IsCancellationRequested || clock.Expired))
                {
                    r.Cancelled = ct.IsCancellationRequested;
                    r.TimedOut = !r.Cancelled;
                    p.SendJson(CliJson.Obj("type", "control_request", "request_id", "rimling-int-" + Guid.NewGuid().ToString("N"),
                        "request", CliJson.Obj("subtype", "interrupt")));
                    interrupted = true;
                    interruptAt = DateTime.UtcNow;
                }
                if (interrupted && (DateTime.UtcNow - interruptAt).TotalSeconds > 8)
                {
                    StopSession(false); // the CLI did not stop; next turn resumes in a new process
                    return r;
                }

                var ev = q.Take(250, out bool eof);
                if (eof)
                {
                    // Reset/Shutdown close the queue from another thread and can wake Take() before the
                    // cancellation check above runs: that is a cancel, not a crash (no backoff).
                    if (!interrupted)
                    {
                        if (StoppedOnPurpose(p, ct)) r.Cancelled = true;
                        else { r.ProcessDied = true; r.Detail = p.StderrTail(); }
                    }
                    return r;
                }
                if (ev == null) continue;
                if (ModelProgress(ev)) clock.Touch();

                switch (ev.GetString("type"))
                {
                    case "system":
                        if (ev.GetString("subtype") == "init")
                        {
                            initModel = ev.GetString("model") ?? initModel;
                            string sid = ev.GetString("session_id");
                            if (!string.IsNullOrEmpty(sid)) r.SessionId = sid;
                        }
                        break;
                    case "assistant":
                    {
                        var msg = ev["message"];
                        model = msg?.GetString("model") ?? model;
                        clock.NoteUsage(msg);
                        var content = msg?["content"];
                        if (content != null && content.IsArray)
                            foreach (var b in content.Arr)
                            {
                                string bt = b?.GetString("type");
                                if (bt == "text") { string t = b.GetString("text"); if (!string.IsNullOrWhiteSpace(t)) { lastText = t; SessionLog.Write("cli_text", o => o.Set("cli", "claude").Set("text", Rimling.Llm.ChatWire.StripThinking(t))); } }
                                // Thinking blocks are transport activity only; never audit or display their contents.
                                else if (bt == "tool_use") { r.ToolCalls++; RLog.Debug("cli: claude uses " + b.GetString("name")); }
                            }
                        break;
                    }
                    case "control_request":
                        // We never enable permission prompts; answer anything unexpected so the CLI does not wait.
                        p.SendJson(CliJson.Obj("type", "control_response", "response",
                            CliJson.Obj("subtype", "error", "request_id", ev.GetString("request_id"), "error", "not supported by Rimling")));
                        break;
                    case "rate_limit_event":
                        RLog.Debug("cli: claude rate limit status " + CliJson.Str(CliJson.Path(ev, "rate_limit_info"), "status"));
                        break;
                    case "result":
                        ParseResult(ev, r, lastText, model, interrupted);
                        return r;
                }
            }
        }

        internal static bool ModelProgress(JsonValue ev)
        {
            string type = ev.GetString("type");
            if (type == "assistant" || type == "result") return true;
            if (type != "stream_event") return false;
            string eventType = ev["event"]?.GetString("type");
            return eventType == "content_block_delta" || eventType == "content_block_start" || eventType == "message_delta";
        }

        void ParseResult(JsonValue ev, CliTurnResult r, string lastText, string model, bool interrupted)
        {
            bool isError = ev.GetBool("is_error");
            string result = ev.GetString("result");
            string sid = ev.GetString("session_id");
            if (!string.IsNullOrEmpty(sid)) r.SessionId = sid;

            var u = ev["usage"];
            if (u != null && u.IsObject)
            {
                int inp = u.GetInt("input_tokens"), cw = u.GetInt("cache_creation_input_tokens"), cr = u.GetInt("cache_read_input_tokens");
                r.InputTokens = inp + cw + cr;
                r.CachedTokens = cr;
                r.OutputTokens = u.GetInt("output_tokens");
            }
            double total = ev.GetDouble("total_cost_usd", -1);
            if (total >= 0 && TrustsReportedCost)
            {
                r.CostUsd = Math.Round(Math.Max(0, total - lastCumulativeCost), 6);
                r.CostKnown = true;
                lastCumulativeCost = total;
            }
            r.Model = model ?? initModel;
            if (r.Model == null)
            {
                var mu = ev["modelUsage"];
                if (mu != null && mu.IsObject) foreach (var k in mu.Keys) { r.Model = k; break; }
            }

            if (!isError)
            {
                r.Ok = true;
                r.Cancelled = r.TimedOut = false;
                r.Text = Rimling.Llm.ChatWire.StripThinking(!string.IsNullOrWhiteSpace(result) ? result : lastText ?? "");
                return;
            }
            if (interrupted) return; // Cancelled/TimedOut already set
            string err = result;
            if (string.IsNullOrWhiteSpace(err))
            {
                var errors = ev.GetStringList("errors");
                err = errors.Count > 0 ? string.Join("; ", errors.ToArray()) : ev.GetString("subtype");
            }
            string api = ev.GetString("api_error_status");
            if (!string.IsNullOrEmpty(api)) err = "HTTP " + api + ": " + err;
            r.Error = err;
        }
    }
}
