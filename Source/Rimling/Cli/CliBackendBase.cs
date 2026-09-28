using System;
using System.Diagnostics;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // Everything the three CLI engines share: readiness, MCP wiring, session lifecycle (persistent child
    // process, restart with backoff after crashes, resume where the CLI supports it), turn composition,
    // timeouts (paused while a plan card waits for the player) and error mapping.
    public abstract class CliBackendBase : ILlmBackend
    {
        protected readonly CliKind Kind;
        readonly object turnGate = new object();
        protected readonly object StateGate = new object();

        // Current session (swapped under StateGate; the running turn works on its own captured copies).
        protected CliProcess Proc;
        protected CliQueue Events;
        protected string ResumeId;           // claude session_id / agy conversation_id

        string sessionSystem;                // system prompt the session was started with
        string sessionSignature;
        string sessionConversationKey;
        string lastSentTail = "";
        bool needsReplay;
        int sessionTurns;
        int generation;
        int failures;
        DateTime retryAfterUtc = DateTime.MinValue;

        protected CliBackendBase(CliKind kind) { Kind = kind; }

        public string Id => CliKinds.BackendId(Kind);
        public string DisplayName => CliKinds.DisplayName(Kind);
        public bool DrivesToolsItself => true;
        // Subscription CLIs (Claude, Codex, agy) are flat; see ClaudeCompatibleBackend / QwenCodeBackend.
        public virtual bool BillsPerUse => false;
        protected string Name => CliKinds.DisplayName(Kind);

        // ---------------- subclass hooks ----------------

        // Start a process for spec (resumeId != null: continue that CLI session). Must set Proc/Events.
        protected abstract bool StartSession(CliSessionSpec spec, string resumeId, CancellationToken ct, out string error);
        // Send one user turn on the current session and collect the answer.
        protected abstract CliTurnResult RunTurn(CliSessionSpec spec, string text, CancellationToken ct, TurnClock clock);
        protected virtual bool SupportsResume => false;
        protected virtual bool InstructionsInFirstTurn => false;
        protected virtual void OnSessionStopped() { }

        // ---------------- ILlmBackend ----------------

        public virtual bool IsReady(out string whyNot) => BaseReady(out whyNot);

        protected bool BaseReady(out string whyNot)
        {
            whyNot = null;
            var s = RimlingMod.Settings;
            if (s != null && !s.mcpEnabled) { whyNot = CliText.T("Rimling.Cli.Err.McpOff"); return false; }
            if (RimlingServices.Mcp == null) { whyNot = CliText.T("Rimling.Cli.Err.McpOff"); return false; }
            string exe = RimlingMainThread.IsMainThread ? CliLocator.FindQuick(Kind) : CliLocator.Find(Kind);
            if (exe != null) return true;
            if (RimlingMainThread.IsMainThread && !CliLocator.ShellSearchDone(Kind))
            {
                CliLocator.FindInBackground(Kind);
                whyNot = CliText.T("Rimling.Cli.Status.Looking", Name);
                return false;
            }
            whyNot = CliText.T("Rimling.Cli.Status.NotFound", Name);
            return false;
        }

        public LlmResponse Complete(LlmRequest req)
        {
            var sw = Stopwatch.StartNew();
            var ct = req != null ? req.Cancel : CancellationToken.None;
            if (req == null) return Fail(CliText.T("Rimling.Cli.Err.NoMessage"));
            if (RimlingMainThread.IsMainThread)
            {
                RLog.Error("cli: " + Id + ".Complete called on the main thread — refusing (would freeze the game).");
                return Fail(CliText.T("Rimling.Cli.Err.Failed", Name, "main thread"));
            }
            var waitUntil = DateTime.UtcNow.AddSeconds(20);
            bool entered = false;
            try
            {
                while (!(entered = Monitor.TryEnter(turnGate, 200)))
                {
                    if (ct.IsCancellationRequested) return Fail(CliText.T("Rimling.Cli.Err.Cancelled"));
                    if (DateTime.UtcNow > waitUntil) return Fail(CliText.T("Rimling.Cli.Err.Busy", Name));
                }
                var r = CompleteLocked(req, ct);
                r.LatencyMs = sw.Elapsed.TotalMilliseconds;
                // Metered CLIs count toward the same hourly/daily (and autopilot) caps as paid API calls.
                if (r.CostUsd > 0 && BillsPerUse) RimlingServices.Llm?.RecordSpend(r.CostUsd, req.Purpose);
                return r;
            }
            catch (Exception e)
            {
                RLog.Exception("cli " + Id, e);
                return Fail(CliText.T("Rimling.Cli.Err.Failed", Name, CliErrors.Short(e.Message)));
            }
            finally
            {
                if (entered) Monitor.Exit(turnGate);
            }
        }

        public void Reset()
        {
            lock (StateGate)
            {
                generation++;
                ResumeId = null;
                sessionSignature = null;
                sessionConversationKey = null;
                sessionSystem = null;
                sessionTurns = 0;
                lastSentTail = "";
            }
            StopSession(false);
        }

        // Also used by LlmBackends.Invalidate when settings change (main thread): stop in the background there.
        // On quit, CliModule has already stopped every process (CliProcess.StopAll, at most ~2 s on the main thread).
        public void Shutdown()
        {
            lock (StateGate)
            {
                generation++;
                sessionSignature = null;
                sessionSystem = null;
            }
            StopSession(!RimlingMainThread.IsMainThread);
        }

        // ---------------- core flow ----------------

        LlmResponse CompleteLocked(LlmRequest req, CancellationToken ct)
        {
            if (!IsReady(out string why)) return Fail(why);
            string exe = CliLocator.Find(Kind);
            if (exe == null) return Fail(CliText.T("Rimling.Cli.Status.NotFound", Name));
            if (!EnsureMcp(out string url, out string token, out string mcpErr)) return Fail(mcpErr);

            string system = CliPrompt.SystemOf(req);
            string user = CliPrompt.LastUserText(req);
            if (string.IsNullOrWhiteSpace(user)) return Fail(CliText.T("Rimling.Cli.Err.NoMessage"));
            var history = CliPrompt.PriorHistory(req);
            var spec = BuildSpec(exe, req, url, token, system);

            int gen;
            bool alive, sameSig, sameConversation, material, cleared;
            lock (StateGate)
            {
                gen = generation;
                alive = Proc != null && !Proc.Exited;
                sameSig = sessionSignature == spec.Signature;
                sameConversation = sessionConversationKey == spec.ConversationKey;
                material = sessionSystem != null && CliPrompt.IsMaterialChange(sessionSystem, system);
                cleared = history.Count == 0 && sessionTurns > 0;
            }

            bool resumed = false;
            if (!alive || !sameSig || material || cleared)
            {
                if (material) RLog.Debug("cli: " + Id + " system prompt changed materially -> new session");
                if (cleared) RLog.Debug("cli: " + Id + " conversation was cleared -> new session");
                // Crash, or only the MCP address/token changed: continue the same CLI conversation where possible.
                bool mayResume = SupportsResume && sameConversation && !material && !cleared && ResumeId != null;
                if (!mayResume) ResumeId = null;
                StopSession(mayResume); // let the old process finish writing its session before resuming it
                if (!BackoffGate(ct, out string backoffErr)) return Fail(backoffErr);

                bool ok = StartSession(spec, mayResume ? ResumeId : null, ct, out string startErr);
                if (!ok && mayResume && !ct.IsCancellationRequested)
                {
                    RLog.Debug("cli: " + Id + " resume failed, starting a fresh session");
                    StopSession(true);
                    ResumeId = null;
                    mayResume = false;
                    ok = StartSession(spec, null, ct, out startErr);
                }
                if (!ok)
                {
                    StopSession(false);
                    // A start interrupted by Cancel/Reset/Shutdown is no crash: no backoff.
                    if (ct.IsCancellationRequested || ResetSince(gen)) return Fail(CliText.T("Rimling.Cli.Err.Cancelled"));
                    RegisterFailure();
                    return Fail(startErr ?? CliText.T("Rimling.Cli.Err.StartFailed", Name, "?"));
                }
                resumed = mayResume;
                // Info level on purpose: the player can check in Player.log which model really runs.
                RLog.Msg("cli: " + Name + " session " + (resumed ? "resumed" : "started") + " (model " + (string.IsNullOrEmpty(spec.Model) ? "default" : spec.Model)
                         + ", effort " + (string.IsNullOrEmpty(spec.Effort) ? "default" : spec.Effort) + ")");
                lock (StateGate)
                {
                    sessionSystem = system;
                    sessionSignature = spec.Signature;
                    sessionConversationKey = spec.ConversationKey;
                    lastSentTail = "";
                    needsReplay = !resumed;
                    sessionTurns = resumed ? Math.Max(1, sessionTurns) : 0;
                }
                // Reset/Shutdown while the process was starting: do not spend a turn on a dropped session.
                if (ResetSince(gen))
                {
                    StopSession(false);
                    return Fail(CliText.T("Rimling.Cli.Err.Cancelled"));
                }
            }

            var result = SendTurn(spec, user, history, system, resumed, req.Purpose, ct);

            // Stale --resume id that the CLI only rejects when the first message arrives (agy): retry fresh once.
            if (result.ResumeFailed && resumed && !ct.IsCancellationRequested && !ResetSince(gen))
            {
                RLog.Debug("cli: " + Id + " stored session is gone, starting fresh");
                StopSession(true);
                ResumeId = null;
                if (!StartSession(spec, null, ct, out string err2))
                {
                    StopSession(false);
                    if (ct.IsCancellationRequested || ResetSince(gen)) return Fail(CliText.T("Rimling.Cli.Err.Cancelled"));
                    RegisterFailure();
                    return Fail(err2);
                }
                lock (StateGate) { sessionSystem = system; sessionSignature = spec.Signature; sessionConversationKey = spec.ConversationKey; lastSentTail = ""; needsReplay = true; sessionTurns = 0; }
                result = SendTurn(spec, user, history, system, false, req.Purpose, ct);
            }

            if (ResetSince(gen)) return Fail(CliText.T("Rimling.Cli.Err.Cancelled"));
            return ToResponse(result, spec);
        }

        bool ResetSince(int gen)
        {
            lock (StateGate) return gen != generation;
        }

        CliTurnResult SendTurn(CliSessionSpec spec, string user, System.Collections.Generic.List<LlmMessage> history, string system, bool resumed, string purpose, CancellationToken ct)
        {
            string tail, instructions, sendTail;
            bool replay;
            lock (StateGate)
            {
                tail = CliPrompt.ContextTail(sessionSystem, system);
                replay = needsReplay;
                instructions = InstructionsInFirstTurn && sessionTurns == 0 && !resumed ? sessionSystem : null;
                sendTail = tail == lastSentTail ? "" : tail;
            }
            string text = CliPrompt.ComposeTurn(user, instructions, replay ? history : null, sendTail, spec.Profile);
            SessionLog.Write("cli_input", o => o.Set("cli", Id).Set("model", spec.Model ?? "").Set("effort", spec.Effort ?? "")
                .Set("text", text).Set("system", system ?? "").Set("phase", "cli_boundary")
                .Set("context", "Actual Rimling-to-CLI input; the CLI's internal provider messages, compaction and private reasoning are not observed."));

            var clock = new TurnClock(spec.Profile, BillsPerUse ? purpose ?? "chat" : null);
            var r = RunTurn(spec, text, ct, clock) ?? new CliTurnResult { ProcessDied = true };
            if (!r.Ok && r.TimedOut && r.FriendlyError == null)
            {
                if (clock.BudgetError != null) r.FriendlyError = clock.BudgetError;
                else if (clock.BackstopReached) r.FriendlyError = CliText.T("Rimling.Cli.Err.TurnLimit", Name, spec.Profile.TurnBackstopSeconds / 60);
            }

            if (r.Ok)
            {
                failures = 0;
                lock (StateGate)
                {
                    sessionTurns++;
                    needsReplay = false;
                    lastSentTail = tail;
                    if (!string.IsNullOrEmpty(r.SessionId) && SupportsResume) ResumeId = r.SessionId;
                }
            }
            else if (r.ProcessDied)
            {
                RegisterFailure();
            }
            else if (!string.IsNullOrEmpty(r.SessionId) && SupportsResume)
            {
                lock (StateGate) ResumeId = r.SessionId;
            }
            SessionLog.Write("cli_turn", o => o.Set("cli", Id).Set("ok", r.Ok).Set("model", r.Model ?? spec.Model ?? "").Set("effort", spec.Effort ?? "")
                .Set("ms", (long)clock.ElapsedMs).Set("toolCalls", r.ToolCalls).Set("inTokens", r.InputTokens).Set("outTokens", r.OutputTokens)
                .Set("cachedTokens", r.CachedTokens).Set("costUsd", r.CostKnown ? r.CostUsd : -1).Set("timedOut", r.TimedOut).Set("cancelled", r.Cancelled)
                .Set("stopReason", r.TimedOut ? clock.StopReason ?? "" : "")
                .Set("error", SessionLog.Cap(r.Error ?? r.Detail ?? "", 1500)));
            RLog.Msg("cli: " + Id + " turn " + (r.Ok ? "ok" : "failed") + " (model " + (r.Model ?? spec.Model ?? "?") + ")"
                     + " in " + (int)clock.ElapsedMs + " ms, tools=" + r.ToolCalls);
            RLog.Debug("cli: " + Id + " turn " + (r.Ok ? "ok" : "failed") + " in " + (int)clock.ElapsedMs + " ms, tools=" + r.ToolCalls
                       + ", in=" + r.InputTokens + ", out=" + r.OutputTokens + (r.CostKnown ? ", $" + r.CostUsd.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : ""));
            return r;
        }

        // Pay-per-use providers without a reported price: a deliberately high estimate (1 $ per million input tokens,
        // 0.10 $ cached, 4 $ output; above the listed prices of MiniMax, GLM, Kimi, DeepSeek and Qwen in 09/2026), so
        // the spending caps stop too early rather than too late.
        static double EstimateCost(CliTurnResult r) => EstimateUsd(r.InputTokens - r.CachedTokens, r.CachedTokens, r.OutputTokens);

        static double EstimateUsd(double input, double cached, double output)
            => Math.Round((Math.Max(0, input) * 1.0 + Math.Max(0, cached) * 0.1 + Math.Max(0, output) * 4.0) / 1000000.0, 6);

        LlmResponse ToResponse(CliTurnResult r, CliSessionSpec spec)
        {
            var resp = new LlmResponse
            {
                Ok = r.Ok,
                Text = r.Ok ? Rimling.Llm.ChatWire.StripThinking(r.Text ?? "") : null,
                InputTokens = r.InputTokens,
                OutputTokens = r.OutputTokens,
                CachedTokens = r.CachedTokens,
                CostUsd = r.CostKnown ? r.CostUsd : (BillsPerUse ? EstimateCost(r) : 0),
                CostIsEstimate = !r.CostKnown,
                ModelUsed = r.Model ?? spec.Model,
                SessionId = r.SessionId,
            };
            if (!r.Ok)
            {
                if (r.Cancelled) resp.Error = CliText.T("Rimling.Cli.Err.Cancelled");
                else if (r.TimedOut) resp.Error = r.FriendlyError ?? CliText.T("Rimling.Cli.Err.Timeout", Name, spec.Profile.IdleSeconds);
                else if (r.ProcessDied)
                {
                    resp.Error = CliText.T("Rimling.Cli.Err.Crashed", Name);
                    if (!string.IsNullOrEmpty(r.Detail))
                    {
                        string low = r.Detail.ToLowerInvariant();
                        if (CliErrors.IsAuth(low) || CliErrors.IsLimit(low) || CliErrors.IsModel(low)) resp.Error = CliErrors.Friendly(Kind, r.Detail, spec.Model);
                        RLog.Warn("cli: " + Id + " stopped: " + CliErrors.Short(r.Detail, 400));
                    }
                }
                else resp.Error = r.FriendlyError ?? CliErrors.Friendly(Kind, r.Error ?? r.Detail, spec.Model);
            }
            return resp;
        }

        // Model and effort per CLI kind (round 2): an explicit request value wins, then the player's choice for this
        // program (settings.CliModelFor/CliEffortFor), then Rimling's default. The effort is checked against what the
        // chosen model supports (CliModelCatalog; e.g. Claude's haiku has no effort switch, Codex gpt-5.5 stops at
        // xhigh) and left out where the program has none. Model/effort/provider are part of the session signature,
        // so a model/provider change starts a new conversation. Effort can change per Codex turn,
        // or restart-and-resume other CLIs without discarding their native history.
        protected CliSessionSpec BuildSpec(string exe, LlmRequest req, string url, string token, string system)
        {
            var s = RimlingMod.Settings;
            string model = null;
            if (!string.IsNullOrWhiteSpace(req.Model) && req.Model.IndexOf('/') < 0) model = req.Model.Trim();
            if (model == null && s != null)
            {
                string chosen = s.CliModelFor(Kind);
                if (!string.IsNullOrWhiteSpace(chosen)) model = chosen.Trim();
            }
            // Nothing chosen, or a family alias (opus/sonnet/fable): the newest model the program offers. An exact id stays.
            model = CliModelCatalog.ResolveModel(Kind, model ?? "");

            string effort = CliModelCatalog.Normalize(req.ReasoningEffort);
            if (effort.Length == 0 && s != null) effort = CliModelCatalog.Normalize(s.CliEffortFor(Kind));
            if (effort.Length == 0) effort = CliKinds.DefaultEffort(Kind);
            effort = CliModelCatalog.EffectiveEffort(Kind, model, effort);
            if (Kind == CliKind.Antigravity)
            {
                // agy takes the level as part of the model id (gemini-3.8-flash + low → gemini-3.8-flash-low).
                model = CliModelCatalog.AgyModelId(model, effort);
                CliModelCatalog.SplitLevel(model, out effort);
            }
            return new CliSessionSpec
            {
                Exe = exe,
                WorkDir = CliPaths.WorkDir(Kind),
                Model = model,
                Effort = effort,
                SessionEffort = Kind == CliKind.Codex ? "" : effort,
                Profile = EffortProfile.For(req.ReasoningEffort),
                McpUrl = url,
                McpToken = token,
                SystemPrompt = system ?? "",
                EnvKey = SessionEnvKey(),
            };
        }

        // Extra settings that need a new session when they change (ClaudeCompatible: provider, address, key hash).
        protected virtual string SessionEnvKey() => "";

        bool EnsureMcp(out string url, out string token, out string error)
        {
            url = token = error = null;
            var mcp = RimlingServices.Mcp;
            if (mcp == null) { error = CliText.T("Rimling.Cli.Err.McpOff"); return false; }
            if (!mcp.Running)
            {
                try { RimlingMainThread.Run(() => { mcp.Start(); return true; }, 10000); }
                catch (Exception e) { RLog.Exception("cli: start MCP server", e); }
            }
            url = mcp.Url;
            // Rimling's own CLI sessions use the separate agent token: only its calls are bound to the Brain's running
            // turn (policy, action limit, approvals). The normal token is for external clients.
            token = mcp.AgentToken;
            if (string.IsNullOrEmpty(token)) token = mcp.Token;
            if (!mcp.Running || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
            {
                error = CliText.T("Rimling.Cli.Err.McpOff");
                return false;
            }
            return true;
        }

        // ---------------- session helpers ----------------

        protected void StopSession(bool wait)
        {
            CliProcess p;
            CliQueue q;
            lock (StateGate)
            {
                p = Proc; q = Events;
                Proc = null; Events = null;
            }
            q?.Close();
            if (p != null)
            {
                if (wait) p.Stop(300);
                else p.StopAsync(1500);
            }
            try { OnSessionStopped(); } catch (Exception e) { RLog.Exception("cli: session stopped", e); }
        }

        protected void SetSession(CliProcess p, CliQueue q)
        {
            lock (StateGate) { Proc = p; Events = q; }
        }

        // True when the turn's process went away because Rimling stopped it (Cancel, Reset, Shutdown,
        // settings change) rather than a crash. StopSession swaps Proc before closing the queue, so a
        // stopped session is no longer the current one. Such turns must not count toward the crash backoff.
        protected bool StoppedOnPurpose(CliProcess p, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return true;
            lock (StateGate) return !ReferenceEquals(Proc, p);
        }

        void RegisterFailure()
        {
            failures++;
            double secs = Math.Min(30, Math.Pow(2, Math.Max(0, failures - 1)));
            retryAfterUtc = DateTime.UtcNow.AddSeconds(secs);
        }

        bool BackoffGate(CancellationToken ct, out string error)
        {
            error = null;
            var wait = retryAfterUtc - DateTime.UtcNow;
            if (wait <= TimeSpan.Zero) return true;
            if (wait.TotalSeconds <= 4)
            {
                var until = retryAfterUtc;
                while (DateTime.UtcNow < until) { if (ct.IsCancellationRequested) { error = CliText.T("Rimling.Cli.Err.Cancelled"); return false; } Thread.Sleep(100); }
                return true;
            }
            error = CliText.T("Rimling.Cli.Err.Backoff", Name, (int)Math.Ceiling(wait.TotalSeconds));
            return false;
        }

        protected static LlmResponse Fail(string error) => new LlmResponse { Ok = false, Error = error, CostIsEstimate = true };

        // Turn watchdog. Liveness comes only from this turn's own signals: model progress on the CLI's stream (Touch)
        // and tool calls bound to this turn's AgentTurn (AgentTurn.NoteActivity; calls from external MCP clients never
        // count). A big model that thinks long but keeps working is not cut off by the idle limit, and repeated
        // unchanged tool results are detected separately; the absolute backstop (EffortProfile.TurnBackstopSeconds)
        // still ends a turn that never finishes. Time while a plan card waits for the player counts toward neither.
        // Metered CLIs also re-check the spending caps during the turn, including an estimate of its own usage so far.
        public sealed class TurnClock
        {
            const double BudgetCheckMs = 15000;
            readonly Stopwatch sw = Stopwatch.StartNew();
            readonly double limitMs, backstopMs;
            readonly int repeatedLimit;
            readonly AgentTurn turn;             // the Brain turn this CLI turn serves (null: not a Brain turn)
            readonly string budgetPurpose;       // metered CLIs only; null = flat subscription (not capped)
            readonly System.Collections.Generic.Dictionary<string, double> usageUsd = new System.Collections.Generic.Dictionary<string, double>();
            double lastProgressMs, lastCheckMs, pausedMs, lastBudgetCheckMs, runningUsd;
            bool stagnationHint;

            public TurnClock(EffortProfile profile, string budgetPurpose = null)
            {
                limitMs = profile.IdleSeconds * 1000.0;
                backstopMs = profile.TurnBackstopSeconds * 1000.0;
                repeatedLimit = profile.RepeatedRoundTolerance * 4;
                turn = AgentTurnContext.Current;
                this.budgetPurpose = budgetPurpose;
            }
            public void Touch() { lastProgressMs = sw.Elapsed.TotalMilliseconds; }
            public double ElapsedMs => sw.Elapsed.TotalMilliseconds;
            public bool BackstopReached => StopReason == "backstop";
            public string BudgetError { get; private set; }   // "budget_reached: …" when a cap ended the turn
            public string StopReason { get; private set; }     // backstop | budget | repeated | idle (null: not expired)

            // Metered CLIs: running cost estimate from the usage each streamed model message reports (per message id,
            // so the repeated blocks of one message count once), at the same deliberately high rates as EstimateCost.
            public void NoteUsage(JsonValue message)
            {
                var u = message?["usage"];
                if (budgetPurpose == null || u == null || !u.IsObject) return;
                string id = message.GetString("id") ?? ("#" + usageUsd.Count);
                usageUsd[id] = EstimateUsd(u.GetInt("input_tokens") + u.GetInt("cache_creation_input_tokens"), u.GetInt("cache_read_input_tokens"), u.GetInt("output_tokens"));
                double sum = 0;
                foreach (var v in usageUsd.Values) sum += v;
                runningUsd = sum;
            }

            public bool Expired
            {
                get
                {
                    double now = sw.Elapsed.TotalMilliseconds;
                    bool waitingForPlayer = PlanPending();
                    if (waitingForPlayer) { lastProgressMs += now - lastCheckMs; pausedMs += now - lastCheckMs; }
                    lastCheckMs = now;
                    if (waitingForPlayer) return false;
                    if (now - pausedMs > backstopMs) { StopReason = "backstop"; return true; }
                    if (budgetPurpose != null && now - lastBudgetCheckMs >= BudgetCheckMs)
                    {
                        lastBudgetCheckMs = now;
                        var llm = Rimling.Llm.LlmService.Instance;
                        if (llm != null && !llm.CheckBudget(budgetPurpose, runningUsd, out string budget)) { BudgetError = budget; StopReason = "budget"; return true; }
                    }
                    int repeats = turn?.ConsecutiveRepeatedCalls ?? 0;
                    if (repeats >= repeatedLimit && !stagnationHint)
                    {
                        stagnationHint = true;
                        turn.RequestHint("[NO NEW EVIDENCE] Identical tool calls returned unchanged results repeatedly. Change the approach, record a blocker/wait condition in colony_tasks, or finish. Do not mutate merely to keep the turn alive.");
                    }
                    if (repeats == 0) stagnationHint = false;
                    if (repeats >= repeatedLimit * 2) { StopReason = "repeated"; return true; }
                    double idle = now - lastProgressMs;
                    if (turn != null) idle = Math.Min(idle, turn.MsSinceActivity);
                    if (idle <= limitMs) return false;
                    StopReason = "idle";
                    return true;
                }
            }

            static bool PlanPending()
            {
                try { var p = PlanBroker.Current; return p != null && p.Decision == null; }
                catch (Exception) { return false; }
            }
        }
    }

    public sealed class CliTurnResult
    {
        public bool Ok;
        public string Text = "";
        public string Error;            // raw error text from the CLI (mapped by CliErrors)
        public string FriendlyError;    // already translated error (takes precedence)
        public string Detail;           // stderr tail etc.
        public bool Cancelled, TimedOut, ProcessDied, ResumeFailed;
        public int InputTokens, OutputTokens, CachedTokens;
        public double CostUsd;
        public bool CostKnown;
        public string Model, SessionId;
        public int ToolCalls;
    }
}
