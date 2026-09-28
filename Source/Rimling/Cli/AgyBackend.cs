using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // EXPERIMENTAL: Google Antigravity CLI (agy) as a persistent stream-json process
    // (research/cli-motors.md §C, live-verified with 1.2.10). Only with the player's consent:
    // it runs with a private HOME (AgyHome) whose token file links to the player's Google login.
    // agy has no system-prompt option, so Rimling's instructions go into the first turn of a session.
    // No interrupt channel is known: cancelling kills the process; the conversation is resumed with
    // --conversation <id> on the next message.
    public sealed class AgyBackend : CliBackendBase
    {
        public AgyBackend() : base(CliKind.Antigravity) { }

        protected override bool SupportsResume => true;
        protected override bool InstructionsInFirstTurn => true;

        public override bool IsReady(out string whyNot)
        {
            if (!AgyHome.Consent)
            {
                // With agy still running, CliModule's consent watcher stops it first and then removes the link.
                if (!CliProcess.AnyLive("agy")) AgyHome.RemoveLink();
                whyNot = CliText.T("Rimling.Cli.Err.AgyConsent");
                return false;
            }
            if (!AgyHome.UserSignedIn)
            {
                whyNot = CliText.T("Rimling.Cli.Err.AgyNotSignedIn");
                return false;
            }
            return BaseReady(out whyNot);
        }

        protected override bool StartSession(CliSessionSpec s, string resumeId, CancellationToken ct, out string error)
        {
            if (!AgyHome.Prepare(s.McpUrl, s.McpToken, out error)) return false;
            var args = new List<string>
            {
                "--output-format", "stream-json", "--input-format", "stream-json",
                "--model", s.Model,
                "--disable-slash-commands",
            };
            if (!string.IsNullOrEmpty(resumeId)) { args.Add("--conversation"); args.Add(resumeId); }
            args.Add("-p");
            args.Add(""); // -p needs a value; the prompts come from stdin (§C.1)

            var env = CliEnv.ForBinary(s.Exe, AgyHome.Root);
            var q = new CliQueue();
            var p = CliProcess.Start("agy", s.Exe, args, s.WorkDir, env,
                line => { var v = JsonValue.Parse(line); if (v != null && v.IsObject) q.Push(v); },
                q.Close, s.McpToken, out string startErr);
            if (p == null)
            {
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, CliErrors.Short(startErr));
                return false;
            }
            SetSession(p, q);
            // Argument errors exit at once (rc 2); everything else only shows up with the first turn.
            if (p.WaitExit(400) && p.Exited)
            {
                string tail = p.StderrTail();
                error = CliText.T("Rimling.Cli.Err.StartFailed", Name, tail.Length > 0 ? CliErrors.Short(tail, 160) : "exit");
                return false;
            }
            return true;
        }

        protected override CliTurnResult RunTurn(CliSessionSpec s, string text, CancellationToken ct, TurnClock clock)
        {
            var r = new CliTurnResult();
            CliProcess p; CliQueue q;
            string resumedFrom;
            lock (StateGate) { p = Proc; q = Events; resumedFrom = ResumeId; }
            if (p == null || q == null) { r.ProcessDied = true; return r; }
            q.Clear();
            if (!p.SendJson(CliJson.Obj("event", "user", "message", CliJson.Obj("role", "user", "content", text))))
            {
                if (StoppedOnPurpose(p, ct)) r.Cancelled = true;
                else { r.ProcessDied = true; r.Detail = p.StderrTail(); }
                return r;
            }

            var deltas = new StringBuilder();
            var publicStep = new StringBuilder();
            string model = null;
            while (true)
            {
                if (ct.IsCancellationRequested || clock.Expired)
                {
                    r.Cancelled = ct.IsCancellationRequested;
                    r.TimedOut = !r.Cancelled;
                    StopSession(false); // no interrupt channel; the conversation continues via --conversation
                    return r;
                }
                var ev = q.Take(250, out bool eof);
                if (eof)
                {
                    // A queue closed by Reset/Shutdown on another thread is a cancel, not a crash (no backoff).
                    if (StoppedOnPurpose(p, ct)) { r.Cancelled = true; return r; }
                    r.Detail = p.StderrTail();
                    if (resumedFrom != null && r.Detail.ToLowerInvariant().Contains("conversation")) r.ResumeFailed = true;
                    else r.ProcessDied = true;
                    return r;
                }
                if (ev == null) continue;
                if (ev.GetString("event") == "step_update" || ev.GetString("event") == "result") clock.Touch();

                switch (ev.GetString("event"))
                {
                    case "init":
                    {
                        var init = ev["init"];
                        model = init?.GetString("model") ?? model;
                        string conv = ev.GetString("conversation_id") ?? init?.GetString("conversation_id");
                        if (!string.IsNullOrEmpty(conv)) r.SessionId = conv;
                        break;
                    }
                    case "step_update":
                    {
                        var su = ev["step_update"];
                        if (su == null) break;
                        string conv = su.GetString("conversation_id");
                        if (!string.IsNullOrEmpty(conv)) r.SessionId = conv;
                        string stepType = su.GetString("step_type"), state = su.GetString("state");
                        if (stepType == "agent_response")
                        {
                            string d = su.GetString("text_delta");
                            if (!string.IsNullOrEmpty(d)) { deltas.Append(d); publicStep.Append(d); }
                            if (state == "DONE" && publicStep.Length > 0)
                            {
                                string visible = Rimling.Llm.ChatWire.StripThinking(publicStep.ToString());
                                SessionLog.Write("cli_text", o => o.Set("cli", Id).Set("text", visible));
                                publicStep.Clear();
                            }
                            var u = su["usage"];
                            if (state == "DONE" && u != null && u.IsObject)
                            {
                                r.InputTokens += u.GetInt("input_tokens");
                                r.OutputTokens += u.GetInt("output_tokens") + u.GetInt("thinking_tokens");
                                r.CachedTokens += u.GetInt("cache_read_tokens");
                            }
                        }
                        else if (stepType == "tool" && state == "DONE")
                        {
                            r.ToolCalls++;
                            RLog.Debug("cli: agy used " + su.GetString("tool_name"));
                        }
                        break;
                    }
                    case "result":
                    {
                        var res = ev["result"];
                        string conv = res?.GetString("conversation_id");
                        if (!string.IsNullOrEmpty(conv)) r.SessionId = conv;
                        r.Model = model ?? s.Model;
                        string status = res?.GetString("status");
                        if (status == "SUCCESS")
                        {
                            r.Ok = true;
                            string resp = res.GetString("response");
                            r.Text = !string.IsNullOrWhiteSpace(resp) ? resp : deltas.ToString();
                        }
                        else
                        {
                            string err = CliJson.Str(res, "error");
                            if (string.IsNullOrEmpty(err)) err = p.StderrTail();
                            r.Error = string.IsNullOrEmpty(err) ? (status ?? "ERROR") : err;
                            if (resumedFrom != null && err != null && err.ToLowerInvariant().Contains("conversation")) r.ResumeFailed = true;
                        }
                        var denied = res?["denied_actions"];
                        if (denied != null && denied.IsArray && denied.Count > 0) RLog.Debug("cli: agy denied " + denied.Count + " built-in action(s)");
                        return r;
                    }
                }
            }
        }
    }
}
