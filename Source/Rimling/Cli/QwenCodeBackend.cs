using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // EXPERIMENTAL / UNVERIFIED: Qwen Code (`qwen`, Alibaba, open source) as a persistent stream-json process.
    // qwen was not installed on the development machine, so this follows Qwen Code's own SDK and source
    // (github.com/QwenLM/qwen-code, main branch, read 24.09.2026) and has not run against a real qwen yet:
    //  - launch like the official TypeScript SDK (ProcessTransport.buildCliArguments):
    //    qwen --input-format stream-json --output-format stream-json --channel=SDK [--model m] [--resume id] …
    //  - the FIRST line must be control_request {subtype:"initialize"} (session.ts: only then the control channel
    //    and tool-permission requests are on). It carries Rimling's MCP server {httpUrl, headers, trust, timeout}
    //    (systemController.handleInitialize → config.addMcpServers), so the token only travels over stdin.
    //  - --allowed-mcp-server-names rimling keeps the player's own MCP servers out; --core-tools todo_write
    //    unregisters every built-in core tool except a harmless to-do list (permission-manager.ts: a non-empty
    //    coreTools allowlist hard-disables the rest; MCP tools named mcp__rimling__* are exempt); --exclude-tools
    //    denies the non-core helpers (agents, skills, code runner, …). Anything that still asks
    //    (control_request can_use_tool) is refused unless it is one of Rimling's own tools.
    //  - system prompt: QWEN_SYSTEM_MD=<file> replaces qwen's base prompt (prompts.ts), no long text in argv.
    //  - messages: {"type":"user","message":{"role":"user","content":…}}; answers like Claude Code's stream-json
    //    (system / assistant / result, result.error.message on failure); interrupt = control_request "interrupt".
    // Sign-in: `qwen auth` was removed; the player sets up a provider once with /auth inside qwen (or provider
    // environment variables). Rimling only reads whether that happened (QwenSetup) and never writes qwen's files.
    public sealed class QwenCodeBackend : CliBackendBase
    {
        // Qwen OAuth is a free/flat login; any API-key setup (DashScope, OpenAI-compatible, OpenRouter …) bills per use.
        public override bool BillsPerUse
        {
            get { try { QwenSetup.Configured(out var at); return at != "qwen-oauth"; } catch { return true; } }
        }

        const string PromptFile = "system-prompt.md";
        const string InitId = "rimling-init";

        // Built-in tools outside the coreTools allowlist that Rimling never needs (tool-names.ts, main 24.09.2026).
        static readonly string[] ExcludedTools =
        {
            "run_shell_command", "write_file", "edit", "notebook_edit", "read_file", "glob", "grep_search", "list_directory",
            "web_fetch", "web_search", "save_memory", "exec", "agent", "skill", "image_gen", "workflow", "artifact",
            "create_sub_session", "cron_create", "cron_delete", "loop_wakeup", "monitor", "team_create", "team_delete",
            "send_message", "task_create", "enter_worktree", "exit_worktree", "lsp", "zoom_image", "read_mcp_resource",
            "record_artifact", "record_source",
        };

        string sessionId;

        public QwenCodeBackend() : base(CliKind.QwenCode) { }

        protected override bool SupportsResume => true;

        protected override void OnSessionStopped() { sessionId = null; }

        protected override bool StartSession(CliSessionSpec s, string resumeId, CancellationToken ct, out string error)
        {
            error = null;
            string promptPath = Path.Combine(s.WorkDir, PromptFile);
            try { CliPaths.WriteText(promptPath, string.IsNullOrWhiteSpace(s.SystemPrompt) ? "You are Rimling, a helper inside the game RimWorld." : s.SystemPrompt); }
            catch (Exception e)
            {
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(e.Message));
                return false;
            }

            var args = new List<string>
            {
                "--input-format", "stream-json", "--output-format", "stream-json", "--channel=SDK",
                "--approval-mode", "default",
                "--allowed-mcp-server-names", "rimling",
                "--core-tools", "todo_write",
                "--exclude-tools", string.Join(",", ExcludedTools),
            };
            if (!string.IsNullOrEmpty(s.Model)) { args.Add("--model"); args.Add(s.Model); }
            if (!string.IsNullOrEmpty(resumeId)) { args.Add("--resume"); args.Add(resumeId); }

            var env = QwenEnv.Build(s.Exe);
            env["QWEN_SYSTEM_MD"] = Path.GetFullPath(promptPath);

            var q = new CliQueue();
            CliProcess p = null;
            p = CliProcess.Start("qwen", s.Exe, args, s.WorkDir, env,
                line => { var v = JsonValue.Parse(line); if (v != null && v.IsObject) q.Push(v); },
                q.Close, s.McpToken, out string startErr);
            if (p == null)
            {
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(startErr));
                return false;
            }
            SetSession(p, q);
            sessionId = null;

            var server = CliJson.Obj(
                "httpUrl", s.McpUrl,
                "headers", CliJson.Obj("Authorization", "Bearer " + s.McpToken),
                "trust", true,
                "timeout", 210000); // plan cards may hold a tool call for up to 180 s
            var init = CliJson.Obj("type", "control_request", "request_id", InitId,
                "request", CliJson.Obj("subtype", "initialize", "mcpServers", CliJson.Obj("rimling", server)));
            if (!p.SendJson(init)) { error = Died(p); return false; }

            var until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until)
            {
                if (ct.IsCancellationRequested) { error = CliText.T("Rimling.Cli.Err.Cancelled"); return false; }
                var ev = q.Take(250, out bool eof);
                if (eof) { error = Died(p); return false; }
                if (ev == null) continue;

                string type = ev.GetString("type");
                if (type == "control_request") { AnswerControl(p, ev); continue; }
                if (type != "control_response") continue;
                var resp = ev["response"];
                if (resp?.GetString("request_id") != InitId) continue;
                if (resp.GetString("subtype") != "success")
                {
                    string msg = CliJson.Str(resp, "error");
                    var errObj = resp["error"];
                    if (errObj != null && errObj.IsObject) msg = errObj.GetString("message") ?? msg;
                    error = msg != null ? CliErrors.Friendly(Kind, msg, s.Model) : CliText.T("Rimling.Cli.Err.StartFailed", Name, "initialize");
                    return false;
                }
                string sid = CliJson.Path(resp, "response")?.GetString("session_id");
                if (!string.IsNullOrEmpty(sid)) sessionId = sid;
                return true;
            }
            error = CliText.T("Rimling.Cli.Err.StartFailed", Name, "no answer");
            return false;
        }

        string Died(CliProcess p)
        {
            string tail = p.StderrTail();
            string low = tail.ToLowerInvariant();
            if (CliErrors.IsAuth(low) || CliErrors.IsLimit(low) || CliErrors.IsModel(low)) return CliErrors.Friendly(Kind, tail, null);
            if (low.Contains("auth") || low.Contains("api key") || low.Contains("api_key")) return CliText.T("Rimling.Cli.Err.QwenNotSetUp", Name);
            if (tail.Length > 0) RLog.Warn("cli: qwen stopped during start: " + CliErrors.Short(tail, 400));
            return CliText.T("Rimling.Cli.Err.StartFailed", Name, tail.Length > 0 ? CliErrors.Short(tail, 160) : "exit");
        }

        // Tool permission requests and anything else the CLI asks: only Rimling's own MCP tools are allowed.
        void AnswerControl(CliProcess p, JsonValue ev)
        {
            string rid = ev.GetString("request_id");
            var req = ev["request"];
            string sub = req?.GetString("subtype");
            JsonValue reply;
            if (sub == "can_use_tool")
            {
                string tool = req.GetString("tool_name") ?? "";
                bool ok = IsRimlingTool(tool, req["input"]);
                reply = CliJson.Obj("subtype", "success", "request_id", rid, "response", ok
                    ? CliJson.Obj("behavior", "allow")
                    : CliJson.Obj("behavior", "deny", "message", "Only Rimling's own game tools are allowed here."));
                if (!ok) RLog.Debug("cli: qwen asked for " + tool + " (refused)");
            }
            else
            {
                reply = CliJson.Obj("subtype", "error", "request_id", rid, "error", "not supported by Rimling");
            }
            p.SendJson(CliJson.Obj("type", "control_response", "response", reply));
        }

        static bool IsRimlingTool(string name, JsonValue input)
        {
            if (name.StartsWith("mcp__rimling__", StringComparison.Ordinal)) return true;
            if (name == "tool_search") return true; // finds deferred tools, runs nothing
            if (name == "tool_call" && input != null && input.IsObject)
            {
                foreach (var k in new[] { "name", "tool_name", "tool" })
                {
                    string target = input.GetString(k);
                    if (target != null) return target.StartsWith("mcp__rimling__", StringComparison.Ordinal);
                }
            }
            return false;
        }

        protected override CliTurnResult RunTurn(CliSessionSpec s, string text, CancellationToken ct, TurnClock clock)
        {
            var r = new CliTurnResult();
            CliProcess p; CliQueue q;
            string resumedFrom;
            lock (StateGate) { p = Proc; q = Events; resumedFrom = ResumeId; }
            if (p == null || q == null) { r.ProcessDied = true; return r; }
            q.Clear();
            r.SessionId = sessionId;
            var msg = CliJson.Obj("type", "user", "session_id", sessionId ?? "",
                "message", CliJson.Obj("role", "user", "content", text), "parent_tool_use_id", null);
            if (!p.SendJson(msg))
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
                    StopSession(false); // did not stop; the next turn resumes in a new process
                    return r;
                }

                var ev = q.Take(250, out bool eof);
                if (eof)
                {
                    if (!interrupted)
                    {
                        if (StoppedOnPurpose(p, ct)) r.Cancelled = true;
                        else
                        {
                            r.Detail = p.StderrTail();
                            if (resumedFrom != null && r.Detail.ToLowerInvariant().Contains("session")) r.ResumeFailed = true;
                            else r.ProcessDied = true;
                        }
                    }
                    return r;
                }
                if (ev == null) continue;


                if (ClaudeCodeBackend.ModelProgress(ev)) clock.Touch();
                switch (ev.GetString("type"))
                {
                    case "system":
                    {
                        string sid = ev.GetString("session_id");
                        if (!string.IsNullOrEmpty(sid)) { r.SessionId = sid; sessionId = sid; }
                        model = ev.GetString("model") ?? model;
                        var servers = ev["mcp_servers"];
                        if (servers != null && servers.IsArray)
                            foreach (var srv in servers.Arr)
                                if (srv?.GetString("name") == "rimling" && srv.GetString("status") != "connected")
                                    RLog.Debug("cli: qwen reports Rimling's tool server as " + srv.GetString("status"));
                        break;
                    }
                    case "assistant":
                    {
                        var m = ev["message"];
                        model = m?.GetString("model") ?? model;
                        clock.NoteUsage(m);
                        var content = m?["content"];
                        if (content != null && content.IsArray)
                            foreach (var b in content.Arr)
                            {
                                string bt = b?.GetString("type");
                                if (bt == "text") { string t = b.GetString("text"); if (!string.IsNullOrWhiteSpace(t)) { lastText = Rimling.Llm.ChatWire.StripThinking(t); SessionLog.Write("cli_text", o => o.Set("cli", Id).Set("text", lastText)); } }
                                else if (bt == "tool_use") { r.ToolCalls++; RLog.Debug("cli: qwen uses " + b.GetString("name")); }
                            }
                        else if (content != null && content.IsString && !string.IsNullOrWhiteSpace(content.AsString()))
                        {
                            lastText = Rimling.Llm.ChatWire.StripThinking(content.AsString());
                            SessionLog.Write("cli_text", o => o.Set("cli", Id).Set("text", lastText));
                        }
                        break;
                    }
                    case "control_request":
                        AnswerControl(p, ev);
                        break;
                    case "result":
                        ParseResult(ev, r, lastText, model, interrupted, resumedFrom != null);
                        return r;
                }
            }
        }

        void ParseResult(JsonValue ev, CliTurnResult r, string lastText, string model, bool interrupted, bool resumed)
        {
            string sid = ev.GetString("session_id");
            if (!string.IsNullOrEmpty(sid)) { r.SessionId = sid; sessionId = sid; }
            var u = ev["usage"];
            if (u != null && u.IsObject)
            {
                int inp = u.GetInt("input_tokens"), cw = u.GetInt("cache_creation_input_tokens"), cr = u.GetInt("cache_read_input_tokens");
                r.InputTokens = inp + cw + cr;
                r.CachedTokens = cr;
                r.OutputTokens = u.GetInt("output_tokens");
            }
            double cost = ev.GetDouble("total_cost_usd", -1);
            if (cost >= 0) { r.CostUsd = cost; r.CostKnown = true; } // qwen does not report cost as far as known
            r.Model = model;

            if (!ev.GetBool("is_error") && (ev.GetString("subtype") ?? "success") == "success")
            {
                r.Ok = true;
                r.Cancelled = r.TimedOut = false;
                string result = ev.GetString("result");
                r.Text = !string.IsNullOrWhiteSpace(result) ? result : lastText ?? "";
                return;
            }
            if (interrupted) return;
            string err = null;
            var eo = ev["error"];
            if (eo != null && eo.IsObject) err = eo.GetString("message");
            else if (eo != null && eo.IsString) err = eo.AsString();
            if (string.IsNullOrWhiteSpace(err)) err = ev.GetString("result");
            if (string.IsNullOrWhiteSpace(err)) err = ev.GetString("subtype") ?? "error";
            if (resumed && err.ToLowerInvariant().Contains("session") && err.ToLowerInvariant().Contains("not found")) r.ResumeFailed = true;
            r.Error = err;
        }
    }

    // Environment for qwen: like every CLI (CliEnv), plus provider variables Qwen Code reads for its sign-in when the
    // game happens to have them (qwen's removal notice for `qwen auth` names them) and QWEN_HOME.
    internal static class QwenEnv
    {
        static readonly string[] Passthrough =
        {
            "QWEN_HOME", "OPENAI_API_KEY", "OPENAI_BASE_URL", "OPENAI_MODEL", "BAILIAN_CODING_PLAN_API_KEY",
            "BAILIAN_TOKEN_PLAN_API_KEY", "DASHSCOPE_API_KEY", "OPENROUTER_API_KEY", "REQUESTY_API_KEY",
        };

        public static Dictionary<string, string> Build(string exe)
        {
            var env = CliEnv.ForBinary(exe);
            foreach (var k in Passthrough)
            {
                string v = Environment.GetEnvironmentVariable(k);
                if (!string.IsNullOrEmpty(v)) env[k] = v;
            }
            env.Remove("QWEN_SYSTEM_MD");        // only Rimling's own prompt file (set by the backend)
            env.Remove("QWEN_WRITE_SYSTEM_MD");
            return env;
        }
    }

    // Read-only check whether the player has set up a provider in Qwen Code (the CLI has no status command since
    // `qwen auth` was removed). Looks at <QWEN_HOME or ~/.qwen>/settings.json (security.auth.selectedType, older
    // selectedAuthType, modelProviders), oauth_creds.json and the provider variables. UNVERIFIED against a real
    // installation: returns null (unknown) when the files cannot be read.
    internal static class QwenSetup
    {
        static string Home
        {
            get
            {
                string h = Environment.GetEnvironmentVariable("QWEN_HOME");
                return string.IsNullOrEmpty(h) ? Path.Combine(CliPaths.UserHome, ".qwen") : h;
            }
        }

        public static bool? Configured(out string authType)
        {
            authType = null;
            try
            {
                foreach (var k in new[] { "OPENAI_API_KEY", "BAILIAN_CODING_PLAN_API_KEY", "BAILIAN_TOKEN_PLAN_API_KEY", "DASHSCOPE_API_KEY", "OPENROUTER_API_KEY" })
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))) { authType = "env"; return true; }

                string dir = Home;
                bool oauth = File.Exists(Path.Combine(dir, "oauth_creds.json"));
                string settingsPath = Path.Combine(dir, "settings.json");
                if (!File.Exists(settingsPath)) return oauth ? (bool?)true : false;
                var j = JsonValue.Parse(StripComments(File.ReadAllText(settingsPath)));
                if (j == null || !j.IsObject) return oauth ? (bool?)true : null;
                authType = CliJson.Path(j, "security", "auth", "selectedType")?.AsString() ?? j.GetString("selectedAuthType");
                if (!string.IsNullOrEmpty(authType))
                {
                    if (authType == "qwen-oauth") return oauth;
                    return true;
                }
                var providers = j["modelProviders"];
                if (providers != null && (providers.IsObject || providers.IsArray)) return true;
                return oauth ? (bool?)true : false;
            }
            catch (Exception e)
            {
                RLog.Debug("cli: reading Qwen Code settings failed: " + e.Message);
                return null;
            }
        }

        // settings.json may contain // comments (Gemini-CLI heritage). Strings are kept intact.
        static string StripComments(string text)
        {
            var sb = new System.Text.StringBuilder(text.Length);
            bool inStr = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; sb.Append(c); continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; sb.Append('\n'); continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
