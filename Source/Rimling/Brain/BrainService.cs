using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;
using Rimling.Core.Compat;
using Verse;

namespace Rimling.Brain
{
    // IBrainService implementation: conversation state, turn lifecycle, plans, wakes.
    // Public API may be called from any thread (it marshals itself); all state changes and the
    // Changed event happen on the MAIN THREAD. Model calls run on worker threads (AgentLoop).
    internal sealed class BrainService : IBrainService
    {
        public readonly ConversationStore Store = new ConversationStore();
        public readonly BrainPresenter Presenter;
        public readonly BrainModes Modes;
        public readonly ExternalActivity External;
        public readonly HelpOffers Offers;
        public readonly SecretReveals Secrets;
        readonly AgentLoop loop;
        bool trustWasActive;
        int slowTicks;

        TurnJob active;          // running on a worker (Busy)
        TurnJob planJob;         // waiting for the player's decision on its plan
        string queuedText;
        InputSource queuedSource;
        int jobSeq;
        double sessionCost;
        string busyLabel = "";

        public event Action Changed;

        public BrainService()
        {
            Presenter = new BrainPresenter(this);
            Modes = new BrainModes(this);
            loop = new AgentLoop(this);
            External = new ExternalActivity(this);
            Offers = new HelpOffers(this);
            Secrets = new SecretReveals(this);
        }

        // ---------- IBrainService ----------

        public bool Busy => active != null;
        public string BusyLabel => active != null ? busyLabel : "";
        public IReadOnlyList<ChatEntry> Entries => Store.Entries;
        public double SessionCostUsd => sessionCost;
        public bool HasOwnPlanPending => planJob != null;
        internal bool ActiveIsChat => active != null && active.Kind == TurnKind.Chat;

        public PendingPlan CurrentPlan
        {
            get
            {
                var p = PlanBroker.Current;
                return p != null && p.Decision == null ? p : null;
            }
        }

        public void SubmitUserMessage(string text, InputSource source)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => SubmitUserMessage(text, source)); return; }
            try
            {
                text = text?.Trim();
                if (string.IsNullOrEmpty(text)) return;
                SyncContext();
                if (Busy && active.Kind != TurnKind.Chat) AbortActiveWake();   // the player always goes first
                if (Busy)
                {
                    if (queuedText == null)
                    {
                        queuedText = text;
                        queuedSource = source;
                        Presenter.UserEntry(text, source);
                        Presenter.SystemEntry("Rimling.Brain.Queued");
                    }
                    else Presenter.SystemEntry("Rimling.Brain.StillBusy");
                    return;
                }
                StartChat(text, source, false);
            }
            catch (Exception e) { BrainLog.Exception("submit", e); Presenter.Error(null, e.Message); }
        }

        public void Wake(WakeReason reason, string detail)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => Wake(reason, detail)); return; }
            try { StartWake(reason, detail); }
            catch (Exception e) { BrainLog.Exception("wake", e); }
        }

        public void Cancel()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(Cancel); return; }
            try
            {
                queuedText = null;
                AutopilotState.ResetDanger();   // the player takes over (the game stays paused as it is)
                var job = active;
                if (job != null)
                {
                    job.CancelReason = "player_cancel";
                    try { job.Cts?.Cancel(); } catch { }
                    EndAgentTurn(job);   // declines its waiting MCP approval cards, refuses its queued changes
                    active = null;
                    busyLabel = "";
                    AccountCost(job);
                    Presenter.Cancelled(job);
                }
                if (planJob != null)
                {
                    var pj = planJob;
                    planJob = null;
                    var cur = PlanBroker.Current;
                    if (cur != null && cur.Id == pj.PendingPlanId && cur.Decision == null) PlanBroker.Clear();
                    Presenter.SystemEntry("Rimling.Brain.PlanCancelled");
                }
                try { RimlingServices.Voice?.StopSpeaking(); } catch { }
                Presenter.Rest();
                RaiseChanged();
            }
            catch (Exception e) { BrainLog.Exception("cancel", e); }
        }

        // Silently stops a running autopilot cycle (the temporary autopilot was stopped by the player or the game changed).
        // A danger arrived: an autopilot cycle that is not already a defence turn stops so the defence starts now.
        internal void AbortCalmAutopilot()
        {
            var job = active;
            if (job == null || job.Kind != TurnKind.Autopilot) return;
            if (job.Cycle == BrainModes.Cycle.Defence) return;
            AbortActiveWake();
        }

        // The temporary autopilot ended while one of its turns runs: that turn may still answer, but not change anything.
        internal void RevokeActiveAutopilotMutations()
        {
            var job = active;
            if (job == null || job.Kind != TurnKind.Autopilot) return;
            try { job.LocalTurn?.RevokeMutations(); job.AgentTurn?.RevokeMutations(); } catch { }
        }

        internal bool AbortActiveAutopilot(string reason = null)
        {
            if (active == null || active.Kind != TurnKind.Autopilot) return false;
            if (reason != null) active.CancelReason = active.CancelReason ?? reason;
            AbortActiveWake();
            return true;
        }

        // Silently stops a running observation/random/autopilot turn (no chat entry).
        internal void AbortActiveWake()
        {
            var job = active;
            if (job == null || job.Kind == TurnKind.Chat) return;
            job.CancelReason = job.CancelReason ?? "superseded_or_mode_changed";
            // Work already queued for the main thread must not change anything after the stop either.
            try { job.LocalTurn?.RevokeMutations(); job.AgentTurn?.RevokeMutations(); } catch { }
            try { job.Cts?.Cancel(); } catch { }
            EndAgentTurn(job);
            active = null;
            busyLabel = "";
            AccountCost(job);
            Presenter.Rest();
            RaiseChanged();
        }

        public void ResolvePlan(bool accept)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => ResolvePlan(accept)); return; }
            try { PlanBroker.Resolve(accept); }
            catch (Exception e) { BrainLog.Exception("resolve plan", e); }
        }

        // ---------- round 2: temporary autopilot + help offers ----------

        public void StartTemporaryAutopilot(float minutes, string goal) => StartTemporaryAutopilot(minutes, goal, null);

        // displayGoal: the goal as the chat shows it (player's language); null = goal.
        internal void StartTemporaryAutopilot(float minutes, string goal, string displayGoal)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => StartTemporaryAutopilot(minutes, goal, displayGoal)); return; }
            try
            {
                if (minutes <= 0f || float.IsNaN(minutes)) { StopTemporaryAutopilot(); return; }
                SyncContext();
                if (!Store.InGame) return;   // only inside a colony
                Modes.StartTemporary(minutes, goal, displayGoal);
                RaiseChanged();
            }
            catch (Exception e) { BrainLog.Exception("temp autopilot", e); }
        }

        public void StopTemporaryAutopilot()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(StopTemporaryAutopilot); return; }
            try { Modes.StopTemporary(TempStop.Player, null); RaiseChanged(); }
            catch (Exception e) { BrainLog.Exception("temp autopilot stop", e); }
        }

        public bool TemporaryAutopilotActive => Modes.TempActive;
        public float TemporaryAutopilotSecondsLeft => Modes.TempSecondsLeft;

        public void OfferHelp(string situationId, string prompt)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => OfferHelp(situationId, prompt)); return; }
            try { SyncContext(); Offers.Offer(situationId, prompt); }
            catch (Exception e) { BrainLog.Exception("offer help", e); }
        }

        // MAIN THREAD. Is a chat backend available at all (quietly, no chat entry)?
        internal bool HasBackend()
        {
            try { return ResolveBackend(out _, out _) != null; } catch { return false; }
        }

        // MAIN THREAD. The player said yes to a help offer: a focused turn with the offer's prompt (English).
        // kind (HelpOffers): "Trade" may only fill in/clear the trade screen (the player still presses the button),
        // "Caravan"/"Quest" are advice only; nothing else can change the game from an offer turn.
        internal void StartOfferTurn(string prompt, string question, string kind = null)
        {
            SyncContext();
            if (Busy && active.Kind != TurnKind.Chat) AbortActiveWake();   // the player's choice goes first
            if (Busy) { Presenter.SystemEntry("Rimling.Brain.StillBusy"); return; }
            var backend = ResolveBackend(out var fallback, out var whyNot);
            if (backend == null) { Presenter.NoBackend(whyNot); return; }
            Presenter.Entry("user", "Rimling.Brain.Offer.Accepted".Translate(question ?? "").Resolve());
            var s = RimlingMod.Settings;
            var job = NewJob(TurnKind.Chat, backend, fallback);
            job.Source = InputSource.System;
            job.IsOffer = true;
            if (kind == "Trade")
            {
                job.Policy = ToolPolicy.ReadsPlusListed;
                job.AllowedMutations = new HashSet<string> { "propose_trade", "reset_trade" };
            }
            else job.Policy = ToolPolicy.ReadsOnly;
            string shortText = BrainText.OneLine(prompt, 160);
            job.HistoryUserText = shortText;
            BuildMessages(job, prompt);
            Store.AddTurn("event", shortText);
            Launch(job);
        }

        public void ClearConversation()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(ClearConversation); return; }
            try
            {
                Cancel();
                Store.Clear();
                External.Reset();
                try { RimlingServices.Llm?.ResetSessions(); } catch (Exception e) { BrainLog.Exception("reset sessions", e); }
                RaiseChanged();
            }
            catch (Exception e) { BrainLog.Exception("clear", e); }
        }

        internal void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch (Exception e) { BrainLog.Exception("changed handler", e); }
        }

        // ---------- starting turns (main thread) ----------

        void StartChat(string text, InputSource source, bool alreadyShown)
        {
            if (!alreadyShown) Presenter.UserEntry(text, source);
            var backend = ResolveBackend(out var fallback, out var whyNot);
            if (backend == null) { Presenter.NoBackend(whyNot); return; }
            var s = RimlingMod.Settings;
            var job = NewJob(TurnKind.Chat, backend, fallback);
            job.Source = source;
            job.HistoryUserText = text;
            BuildMessages(job, text);
            Store.AddTurn("user", text);
            Launch(job);
        }

        // MAIN THREAD. A random-mode moment with a personality flavor (BrainModes).
        internal void WakeRandom(WakeFlavor flavor)
        {
            try { StartWake(WakeReason.Random, flavor?.Text, flavor); }
            catch (Exception e) { BrainLog.Exception("wake", e); }
        }

        internal bool AutopilotBackendReady() => ResolveBackend(out _, out _) != null;

        internal void RequestActiveAutopilotHint(string text)
        {
            var job = active;
            if (job == null || job.Kind != TurnKind.Autopilot || string.IsNullOrEmpty(text)) return;
            job.LocalTurn?.RequestHint(text);
            job.AgentTurn?.RequestHint(text);
            if (job.Backend is ILlmSteerable steerable) steerable.TrySteer(text);
        }

        void StartWake(WakeReason reason, string detail, WakeFlavor flavor = null)
        {
            SyncContext();
            if (Busy || planJob != null || CurrentPlan != null) return;
            if (reason == WakeReason.Autopilot && Modes.BackingOff) return;   // no brain can answer now (BrainModes backoff)
            if (!Store.InGame && reason != WakeReason.Signal) return;   // modes only run inside a colony
            var backend = ResolveBackend(out var fallback, out _);
            if (backend == null)
            {
                if (reason == WakeReason.Autopilot) Modes.NotifyNoBackend();
                return;
            }
            var s = RimlingMod.Settings;
            TurnJob job;
            string prompt;
            switch (reason)
            {
                case WakeReason.Autopilot:
                {
                    var cycle = Modes.NextCycle(detail);
                    job = NewJob(TurnKind.Autopilot, backend, fallback);
                    job.Caller = ToolCaller.Autopilot;
                    job.Policy = ToolPolicy.Full;
                    job.Cycle = cycle;
                    if (cycle == BrainModes.Cycle.Defence && AutopilotState.DangerPauseHold) Modes.PrepareDefence();
                    job.DangerRevision = AutopilotState.DangerRevision;
                    // Urgency affects scheduling and instructions, not the player's reasoning preference - except the tuned
                    // quick (low effort) Defence answer while autopilotAdaptiveEffort is on (the default).
                    bool defence = cycle == BrainModes.Cycle.Defence;
                    job.ReasoningEffort = defence && (s == null || s.autopilotAdaptiveEffort) ? "low" : job.Effort.Level;
                    // A healthy calm turn continues (idle/progress watchdogs and the CLI backstop remain). A Defence turn
                    // keeps its short absolute deadline: the game stays paused while it thinks (EnforceDangerPause).
                    job.DeadlineSeconds = defence ? Math.Max(60, Math.Min(s?.autopilotTurnSeconds ?? 300, 300)) : 0;
                    // Enough room to really play: a turn may make many changes (parallel tool calls), and taking stock or
                    // reviewing needs many reads first. Big reasoning models also need output room for their thinking.
                    job.MaxActions = int.MaxValue;
                    job.MaxRounds = 0; // no total round quota
                    job.MaxTokens = job.Effort.OutputTokens;
                    // Fair play: unless the player allowed it, the autopilot only uses normal player actions (no spawning, healing, events).
                    if (s == null || !s.autopilotAllowCheats) job.TierCap = ToolTier.Help;
                    job.Temperature = 0.4f;
                    job.Purpose = "autopilot";
                    prompt = Modes.TempActive
                        ? PromptBuilder.AutopilotPrompt(detail, Modes.TempGoal, Modes.TempSecondsLeft, cycle)
                        : PromptBuilder.AutopilotPrompt(detail, cycle);
                    break;
                }
                case WakeReason.Random:
                {
                    var f = flavor ?? Personality.FromText(detail);
                    job = NewJob(TurnKind.Random, backend, fallback);
                    job.FlavorId = f.Id;
                    job.Policy = f.Policy;
                    job.Purpose = "wake";
                    job.MaxRounds = job.Effort.RepeatedRoundTolerance + 2;
                    job.Temperature = 0.9f;
                    // Unrequested moments: never above Cheat, and at most one change.
                    job.TierCap = ToolTier.Cheat;
                    if (f.Policy == ToolPolicy.ReadsPlusListed)
                    {
                        job.AllowedMutations = Personality.UsableTools(f, s);
                        job.MaxActions = 1;
                        job.MaxRounds = job.Effort.RepeatedRoundTolerance + 3;   // look (a def name, the colony), act once, reply
                    }
                    else if (f.Policy == ToolPolicy.ReadsPlusPact) job.MaxActions = 1;
                    prompt = PromptBuilder.RandomPrompt(f, job.AllowedMutations);
                    break;
                }
                default:
                    job = NewJob(TurnKind.Observe, backend, fallback);
                    job.Policy = ToolPolicy.ReadsOnly;
                    job.Purpose = "wake";
                    job.MaxRounds = job.Effort.RepeatedRoundTolerance + 1;
                    job.TierCap = ToolTier.Cheat;
                    prompt = PromptBuilder.ObservationPrompt(detail ?? "something happened") + Personality.ObservationTone(Personality.Current());
                    break;
            }
            job.Trigger = detail;
            // Autopilot turns: the saved history carries the game time, so a later turn never mistakes an old raid for a new one.
            job.HistoryUserText = job.Kind == TurnKind.Random ? "[RANDOM]"
                : job.Kind == TurnKind.Autopilot ? "[AUTOPILOT " + PromptBuilder.GameTimeStamp() + (string.IsNullOrEmpty(detail) ? " regular check]" : "] " + BrainText.OneLine(detail, 300))
                : "[OBSERVATION] " + BrainText.OneLine(detail, 300);
            BuildMessages(job, prompt);
            Launch(job);
        }

        static bool SafePreGame() { try { return ToolRegistry.CurrentScope() == ToolScope.PreGame; } catch { return false; } }

        TurnJob NewJob(TurnKind kind, ILlmBackend backend, ILlmBackend fallback)
        {
            var s = RimlingMod.Settings;
            var effort = EffortProfile.ForSettings(s);
            return new TurnJob
            {
                Id = ++jobSeq,
                Kind = kind,
                Backend = backend,
                Fallback = fallback,
                MaxRounds = 0,
                Effort = effort,
                ReasoningEffort = effort.Level,
                MaxTokens = effort.OutputTokens,
                ContextKey = Store.ContextKey,
                StartedAt = PlanBroker.RealtimeApprox(),
                PreGame = SafePreGame()
            };
        }

        void BuildMessages(TurnJob job, string promptText)
        {
            job.SystemPrompt = PromptBuilder.BuildSystemPrompt();
            job.LanguageName = PromptBuilder.LanguageName();
            var msgs = new List<LlmMessage> { LlmMessage.System(job.SystemPrompt) };
            var effort = job.Effort ?? EffortProfile.ForSettings(RimlingMod.Settings);
            msgs.AddRange(Store.BuildHistory(effort.HistoryTurns, effort.HistoryCharacters));
            string context = PromptBuilder.BuildContext(Store, true, job.Kind == TurnKind.Autopilot);
            ConversationStore.Append(msgs, LlmMessage.User(PromptBuilder.WrapWithContext(promptText, context)));
            job.BaseMessages = msgs;
            job.Messages = AgentLoop.Clone(msgs);
        }

        ILlmBackend ResolveBackend(out ILlmBackend fallback, out string whyNot)
        {
            fallback = null;
            whyNot = null;
            var llm = RimlingServices.Llm;
            if (llm == null) { BrainLog.Debug("Llm module not loaded."); return null; }
            try
            {
                var b = llm.GetChatBackend(out fallback, out whyNot);
                if (b == null && fallback != null)
                {
                    bool ready;
                    try { ready = fallback.IsReady(out _); } catch { ready = false; }
                    if (ready) { b = fallback; fallback = null; }
                }
                return b;
            }
            catch (Exception e)
            {
                BrainLog.Exception("resolve backend", e);
                whyNot = null;
                return null;
            }
        }

        void Launch(TurnJob job)
        {
            active = job;
            if (job.Kind == TurnKind.Autopilot) AutopilotState.SetActiveTurn(job.Id, job.Cycle.ToString());
            LogTurnStart(job);
            // In-process tool calls carry the job's rules to ToolRegistry (policy, action budget, tier cap) and tell
            // Brain tools that Rimling's own brain is calling (start_temporary_autopilot, secret_prank).
            if (job.LocalTurn == null)
                job.LocalTurn = new AgentTurn(job.Caller, ToAgentPolicy(job.Policy), job.MaxActions, job.AllowedMutations, job.TierCap) { MapId = Find.CurrentMap?.uniqueID ?? -1, GameGeneration = AgentTurnContext.GameGeneration };
            job.LocalTurn.BrainTurnId = job.Id;
            job.LocalTurn.DangerRevision = job.DangerRevision;
            job.Cts = new CancellationTokenSource();
            if (job.DeadlineSeconds > 0) job.Cts.CancelAfter(Math.Max(1, (int)((job.DeadlineSeconds - (PlanBroker.RealtimeApprox() - job.StartedAt)) * 1000)));
            job.LocalTurn.CancelToken = job.Token;
            busyLabel = BusyText("Rimling.Brain.Busy.Thinking", 0);
            Presenter.OnTurnStart(job);
            RaiseChanged();
            Task.Run(() =>
            {
                TurnOutcome o;
                try { o = loop.Run(job); }
                catch (Exception e) { BrainLog.Exception("agent loop", e); o = TurnOutcome.Of(OutcomeKind.Error, null, e.Message); }
                RimlingMainThread.Enqueue(() => OnJobFinished(job, o));
            });
        }

        // ---------- session protocol (SessionLog) ----------

        static string lastSystemHash;

        static void LogTurnStart(TurnJob job)
        {
            if (!SessionLog.Enabled) return;
            try
            {
                string sys = job.SystemPrompt ?? "";
                string hash = sys.Length + ":" + sys.GetHashCode();
                if (hash != lastSystemHash)
                {
                    lastSystemHash = hash;
                    SessionLog.Write("system_prompt", o => o.Set("chars", sys.Length).Set("text", sys));
                }
                string user = null;
                for (int i = job.BaseMessages.Count - 1; i >= 0; i--)
                    if (job.BaseMessages[i]?.Role == "user") { user = job.BaseMessages[i].Content; break; }
                var s = RimlingMod.Settings;
                string model = "", effort = "";
                try
                {
                    if (job.IsCli && s != null)
                    {
                        var kind = s.cliKind;
                        model = s.CliModelFor(kind); effort = s.CliEffortFor(kind);
                    }
                }
                catch { }
                SessionLog.Write("turn_start", o =>
                {
                    o.Set("turn", job.Id).Set("kind", job.Kind.ToString()).Set("cycle", job.Cycle.ToString())
                     .Set("backend", job.Backend?.Id ?? "?").Set("model", model ?? "").Set("effort", effort ?? "")
                     .Set("buildHash", SessionLog.BuildHash).Set("dangerRevision", job.DangerRevision)
                     .Set("requestedEffort", job.ReasoningEffort ?? effort ?? "").Set("deadlineSeconds", job.DeadlineSeconds)
                     .Set("maxActions", job.MaxActions).Set("maxRounds", job.MaxRounds)
                     .Set("trigger", job.Trigger ?? "").Set("historyMessages", job.BaseMessages.Count)
                     .Set("prompt", user ?? "");
                    o["snapshot"] = PromptBuilder.Snapshot();
                });
            }
            catch (Exception e) { BrainLog.Exception("session log start", e); }
        }

        static void LogTurnEnd(TurnJob job, TurnOutcome o)
        {
            if (!SessionLog.Enabled || job == null) return;
            try
            {
                int actions;
                lock (job.Actions) actions = job.Actions.Count;
                double secs = PlanBroker.RealtimeApprox() - job.StartedAt;
                SessionLog.Write("turn_end", x => x
                    .Set("turn", job.Id).Set("kind", job.Kind.ToString()).Set("cycle", job.Cycle.ToString())
                    .Set("outcome", o?.Kind.ToString() ?? "?").Set("seconds", Math.Round(secs, 1))
                    .Set("rounds", job.RoundsUsed).Set("actions", actions).Set("costUsd", job.CostUsd)
                    .Set("modelUsed", job.ModelUsed ?? "").Set("usedFallback", job.UsedFallback)
                    .Set("text", o?.Text ?? "").Set("error", o?.Error ?? "")
                    .Set("cancelReason", job.CancelReason ?? (job.Token.IsCancellationRequested ? "turn_deadline" : ""))
                    .Set("snapshot", PromptBuilder.Snapshot()));
            }
            catch (Exception e) { BrainLog.Exception("session log end", e); }
        }

        // ---------- worker callbacks ----------

        // MAIN THREAD (via RimlingMainThread.Run): budget/cap checks and the tool list for this round.
        internal PreRoundInfo PreRound(TurnJob job)
        {
            var info = new PreRoundInfo();
            if (job != active || job.Token.IsCancellationRequested) { info.Block = TurnOutcome.Of(OutcomeKind.Cancelled); return info; }
            // Loading a save, settling or generating a map: the game is rebuilt on another thread and no tool may
            // touch it. The worker waits and asks again (AgentLoop.PreRound); no model call starts meanwhile.
            if (ToolRegistry.GameBusy()) { info.WaitForGame = true; return info; }
            var s = RimlingMod.Settings;
            if (s != null && BrainPresenter.CountsAsMoney(job) && RimlingServices.Llm != null)
            {
                try
                {
                    if (s.capUsdPerHour > 0f && RimlingServices.Llm.SpentLastHourUsd >= s.capUsdPerHour) { info.Block = TurnOutcome.Of(OutcomeKind.Budget, null, "hour"); return info; }
                    if (s.capUsdPerDay > 0f && RimlingServices.Llm.SpentTodayUsd >= s.capUsdPerDay) { info.Block = TurnOutcome.Of(OutcomeKind.Budget, null, "day"); return info; }
                }
                catch (Exception e) { BrainLog.Exception("spend check", e); }
                if (job.Kind == TurnKind.Autopilot && s.autopilotCapUsdPerHour > 0f && Modes.AutopilotSpendLastHour() + job.CostUsd >= s.autopilotCapUsdPerHour)
                {
                    info.Block = TurnOutcome.Of(OutcomeKind.AutopilotCap);
                    return info;
                }
            }
            info.Tools = ToolsFor(job);
            if (job.IsCli) BindAgentTurn(job);
            return info;
        }

        // MAIN THREAD. A CLI backend reaches our tools through MCP on its own, so the turn's rules must travel
        // there: MCP calls made while this AgentTurn is current follow its policy, action limit and approval trust.
        static void BindAgentTurn(TurnJob job)
        {
            if (job.AgentTurn != null && !job.AgentTurn.Ended && ReferenceEquals(AgentTurnContext.Current, job.AgentTurn)) return;
            job.AgentTurn = AgentTurnContext.Begin(job.Caller, ToAgentPolicy(job.Policy), job.MaxActions, job.AllowedMutations, job.TierCap);
            job.AgentTurn.GameGeneration = job.LocalTurn?.GameGeneration ?? AgentTurnContext.GameGeneration;
            job.AgentTurn.MapId = job.LocalTurn?.MapId ?? (Find.CurrentMap?.uniqueID ?? -1);
            job.AgentTurn.BrainTurnId = job.Id;
            job.AgentTurn.DangerRevision = job.DangerRevision;
            job.AgentTurn.CancelToken = job.Token;
        }

        static AgentTurnPolicy ToAgentPolicy(ToolPolicy p)
        {
            switch (p)
            {
                case ToolPolicy.Full: return AgentTurnPolicy.Full;
                case ToolPolicy.ReadsPlusPact: return AgentTurnPolicy.ReadsPlusPact;
                case ToolPolicy.ReadsPlusListed: return AgentTurnPolicy.ReadsPlusListed;
                default: return AgentTurnPolicy.ReadsOnly;   // ReadsOnly, Closing
            }
        }

        // Any thread, idempotent: the job's CLI work is over (done, failed, cancelled, superseded).
        internal static void EndAgentTurn(TurnJob job)
        {
            var t = job?.AgentTurn;
            if (t != null) AgentTurnContext.End(t);
        }

        // The tools the model sees in this round, with the reserved "confirm" argument in every changing tool's schema
        // (ToolRegistry.SchemaWithReserved). Tools with a cap above the turn's TierCap are left out.
        static List<ToolDef> ToolsFor(TurnJob job)
        {
            List<ToolDef> all;
            try { all = ToolRegistry.Available(); } catch (Exception e) { BrainLog.Exception("tool list", e); return new List<ToolDef>(); }
            var policy = job.Policy;
            var res = new List<ToolDef>();
            foreach (var d in all)
            {
                if (job.TierCap.HasValue && (int)d.Tier > (int)job.TierCap.Value) continue;
                if (d.Name == AgentTurn.PrankTool && !job.IsPrank) continue;   // only in sneaky moments
                if (d.Name == BrainActionTools.StartTempTool && job.Kind != TurnKind.Chat) continue;   // only the player can ask for it
                if (policy == ToolPolicy.Full || policy == ToolPolicy.Closing) { res.Add(WithReservedSchema(d)); continue; }
                if (d.Name == ToolRunner.BatchTool) continue;
                if (d.Name == ToolRunner.RememberTool) continue;   // lasting notes only in conversations with the player
                if (d.Name == AutopilotTools.NotebookTool || d.Name == AutopilotTools.WakeupTool) continue;
                if (d.Name == BrainActionTools.StartTempTool || d.Name == BrainActionTools.StopTempTool) continue;
                if (!d.Mutates
                    || (policy == ToolPolicy.ReadsPlusPact && d.Name == ToolRunner.PactTool)
                    || (policy == ToolPolicy.ReadsPlusListed && job.AllowedMutations != null && job.AllowedMutations.Contains(d.Name)))
                    res.Add(WithReservedSchema(d));
            }
            return ToolCatalog.Compact(res);
        }

        // Copies of the registered tools whose schema carries the reserved arguments (cached per tool and schema).
        static readonly Dictionary<ToolDef, KeyValuePair<string, ToolDef>> reservedCache = new Dictionary<ToolDef, KeyValuePair<string, ToolDef>>();

        static ToolDef WithReservedSchema(ToolDef d)
        {
            if (d == null) return d;
            if (reservedCache.TryGetValue(d, out var kv) && ReferenceEquals(kv.Key, d.ParametersSchema) && kv.Value.Description == d.Description) return kv.Value;
            ToolDef copy;
            try
            {
                copy = new ToolDef
                {
                    Name = d.Name, Description = d.Description, ParametersSchema = ToolRegistry.SchemaWithReserved(d), Tier = d.Tier, Scope = d.Scope,
                    Mutates = d.Mutates, Category = d.Category, Execute = d.Execute, ExecuteWorker = d.ExecuteWorker, Preview = d.Preview
                };
            }
            catch (Exception e) { BrainLog.Exception("reserved schema", e); return d; }
            if (reservedCache.Count > 400) reservedCache.Clear();
            reservedCache[d] = new KeyValuePair<string, ToolDef>(d.ParametersSchema, copy);
            return copy;
        }

        internal void PostStatus(TurnJob job, string key, int n)
        {
            RimlingMainThread.Enqueue(() =>
            {
                if (job != active) return;
                busyLabel = BusyText(key, n);
                RaiseChanged();
            });
        }

        internal void PostActions(TurnJob job, List<ExecutedAction> actions)
        {
            if (actions == null || actions.Count == 0) return;
            RimlingMainThread.Enqueue(() =>
            {
                try
                {
                    if (!ReferenceEquals(job.ContextKey, Store.ContextKey)) return;
                    Presenter.Actions(job, actions);
                }
                catch (Exception e) { BrainLog.Exception("post actions", e); }
            });
        }

        static string BusyText(string key, int n)
        {
            try { return n > 0 ? key.Translate(n).Resolve() : key.Translate().Resolve(); } catch { return "…"; }
        }

        // ---------- finishing turns (main thread) ----------

        void OnJobFinished(TurnJob job, TurnOutcome o)
        {
            AutopilotState.ClearActiveTurn(job?.Id ?? 0);
            LogTurnEnd(job, o);
            EndAgentTurn(job);   // also drops the "do all of it" trust of this turn only (never a newer turn's)
            // Provider limit / turns failing at once: the backoff is decided before the defence hold is judged.
            bool absorbed = false;
            if (job == active && ReferenceEquals(job.ContextKey, Store.ContextKey))
            {
                try { absorbed = Modes.NoteTurnFinished(job, o); } catch (Exception e) { BrainLog.Exception("autopilot backoff", e); }
            }
            if (job.Kind == TurnKind.Autopilot && job.Cycle == BrainModes.Cycle.Defence && job == active)
            {
                try { Modes.DefenceTurnEnded(job, o); } catch (Exception e) { BrainLog.Exception("defence end", e); }
            }
            try
            {
                AccountCost(job);
                if (job != active) return;               // cancelled or superseded: result is dropped
                active = null;
                busyLabel = "";
                try { job.Cts?.Dispose(); } catch { }
                job.Cts = null;
                if (!ReferenceEquals(job.ContextKey, Store.ContextKey)) { Presenter.Rest(); RaiseChanged(); return; }

                switch (o.Kind)
                {
                    case OutcomeKind.AwaitingPlan: ProposePlan(job, o.PlanCalls); break;
                    case OutcomeKind.Cancelled: Presenter.Cancelled(job); break;
                    case OutcomeKind.Budget: Presenter.Budget(job, o.Error); break;
                    case OutcomeKind.AutopilotCap: Modes.OnAutopilotCapReached(); Presenter.Rest(); break;
                    case OutcomeKind.Error: if (absorbed) Presenter.Rest(); else Presenter.Error(job, o.Error); break;
                    default:
                        if (job.Kind == TurnKind.Chat) Presenter.ChatReply(job, o.Text);
                        else if (job.Kind == TurnKind.Autopilot) Presenter.AutopilotReply(job, o.Text);
                        else Presenter.WakeReply(job, o.Text);
                        break;
                }
                LocalModelNotices(job, o);
            }
            catch (Exception e) { BrainLog.Exception("finish turn", e); Presenter.Rest(); }
            RaiseChanged();
            StartQueued();
        }

        // Own-provider path only: a model on this computer with too little context (Llm/LocalServerCheck) and a model that
        // answers but never uses a tool (Core/ToolUseWatch). Each is said once, in plain words, in the chat.
        readonly ToolUseWatch toolUseWatch = new ToolUseWatch();

        void LocalModelNotices(TurnJob job, TurnOutcome o)
        {
            try
            {
                if (job?.Backend == null || job.Backend.Id != "custom") return;
                string ctx = LocalModelNotice.Take();
                if (!string.IsNullOrEmpty(ctx)) Presenter.SystemEntryText(ctx);
                var s = RimlingMod.Settings;
                bool chat = job.Kind == TurnKind.Chat && job.Policy == ToolPolicy.Full, autopilot = job.Kind == TurnKind.Autopilot;
                bool eligible = job.ToolsOffered && (chat || autopilot) && (o.Kind == OutcomeKind.Done || o.Kind == OutcomeKind.AwaitingPlan);
                bool mustAct = autopilot && (job.Cycle == BrainModes.Cycle.Defence || job.Cycle == BrainModes.Cycle.Orientation);
                bool expected = eligible && ToolUseWatch.ActionExpected(chat, autopilot, job.IsOffer, mustAct, o.Text, job.OfferedToolNames);
                string key = (s?.customTextBaseUrl ?? "").Trim() + "|" + (s?.customTextModel ?? "").Trim();
                if (toolUseWatch.NoteTurn(eligible, expected, key, job.ModelToolCalls))
                {
                    BrainLog.Warn("never-acts", "The own-provider model answered " + ToolUseWatch.Threshold + " turns in a row without using any tool.");
                    Presenter.SystemEntryText("Rimling.Brain.NeverActs".Translate((s?.customTextModel ?? "").Trim()).Resolve());
                    Presenter.Bubble("Rimling.Brain.NeverActsBubble".Translate().Resolve(), 8f);
                }
            }
            catch (Exception e) { BrainLog.Exception("local model notices", e); }
        }

        void StartQueued()
        {
            if (Busy || queuedText == null) return;
            string t = queuedText;
            var src = queuedSource;
            queuedText = null;
            try { StartChat(t, src, true); } catch (Exception e) { BrainLog.Exception("queued message", e); }
        }

        // Adds the not-yet-counted part of a turn's cost to the session total (and the autopilot budget).
        // Safe while the job's worker is still running (Cancel): the take is atomic, and whatever the
        // worker adds afterwards is picked up by OnJobFinished once it unwinds.
        void AccountCost(TurnJob job)
        {
            if (job == null) return;
            double delta = job.TakeUnaccountedCost();   // paid calls only (TurnJob.AddPaidCost)
            if (delta <= 0) return;
            sessionCost += delta;
            if (job.Kind == TurnKind.Autopilot) Modes.AddAutopilotSpend(delta);
        }

        // ---------- plans ----------

        void ProposePlan(TurnJob job, List<PlannedCall> calls)
        {
            if (calls == null || calls.Count == 0) { Presenter.Rest(); return; }
            string summary = BrainText.CleanForDisplay(job.PlanText);
            if (string.IsNullOrEmpty(summary)) summary = "Rimling.Brain.PlanSummary".Translate(calls.Count).Resolve();
            summary = BrainText.OneLine(summary, 300);
            if (planJob != null) { planJob = null; Presenter.SystemEntry("Rimling.Brain.PlanDropped"); }
            var plan = PlanBroker.Propose(calls, ToolCaller.Brain, summary, p => OnPlanResolved(job, p));
            if (plan == null) { Presenter.Rest(); return; }
            job.PendingPlanId = plan.Id;
            planJob = job;
            Presenter.PlanEntry(plan, summary);
            Presenter.PlanProposed();
        }

        // Called by PlanBroker.Resolve on the main thread.
        void OnPlanResolved(TurnJob job, PendingPlan plan)
        {
            if (job != planJob) return;
            planJob = null;
            job.PlanResolvedByCallback = true;
            bool accepted = plan != null && plan.Decision == true;
            // Timed trust is re-checked per call (PlanBroker.NeedsApproval); only a trust-less "all" latches the turn.
            if (accepted && plan.AcceptAll && plan.TrustMinutesGranted <= 0) job.AutoApprove = true;
            if (accepted && plan.TrustMinutesGranted > 0)
                Presenter.Entry("system", "Rimling.Brain.PlanAcceptedTrust".Translate(plan.TrustMinutesGranted).Resolve());
            else Presenter.SystemEntry(accepted ? "Rimling.Brain.PlanAccepted" : "Rimling.Brain.PlanDeclined");
            if (accepted) Presenter.React(CreatureMood.Happy, 2f);
            bool withModel = active == null && ReferenceEquals(job.ContextKey, Store.ContextKey);
            job.LocalTurn.BrainTurnId = job.Id;
            job.LocalTurn.DangerRevision = job.DangerRevision;
            job.Cts = new CancellationTokenSource();
            if (job.DeadlineSeconds > 0) job.Cts.CancelAfter(Math.Max(1, (int)((job.DeadlineSeconds - (PlanBroker.RealtimeApprox() - job.StartedAt)) * 1000)));
            job.LocalTurn.CancelToken = job.Token;
            if (withModel)
            {
                active = job;
                busyLabel = BusyText(accepted ? "Rimling.Brain.Busy.Applying" : "Rimling.Brain.Busy.Thinking", 0);
                Presenter.OnTurnStart(job);
            }
            RaiseChanged();
            Task.Run(() =>
            {
                TurnOutcome o;
                try { o = loop.ContinueAfterPlan(job, accepted, withModel); }
                catch (Exception e) { BrainLog.Exception("plan continuation", e); o = TurnOutcome.Of(OutcomeKind.Error, null, e.Message); }
                if (withModel) RimlingMainThread.Enqueue(() => OnJobFinished(job, o));
                else RimlingMainThread.Enqueue(() =>
                {
                    AccountCost(job);
                    if (accepted && ReferenceEquals(job.ContextKey, Store.ContextKey))
                    {
                        Presenter.SystemEntry("Rimling.Brain.PlanDoneLater");
                        string note = BrainPresenter.ActionsNote(job);
                        if (note.Length > 0) Store.AddTurn("assistant", note);   // keeps the model aware of what changed
                    }
                    RaiseChanged();
                });
            });
        }

        // PlanBroker.Changed (main thread): notices when our own plan was replaced or cleared, then lets
        // the ExternalActivity watcher handle plans made through MCP.
        internal void OnPlanChanged()
        {
            try
            {
                var cur = PlanBroker.Current;
                if (planJob != null && (cur == null || cur.Id != planJob.PendingPlanId || (cur.Decision != null && !planJob.PlanResolvedByCallback)))
                {
                    planJob = null;
                    Presenter.SystemEntry("Rimling.Brain.PlanDropped");
                }
                External.OnPlanChanged(cur, active);
            }
            catch (Exception e) { BrainLog.Exception("plan changed", e); }
            RaiseChanged();
        }

        internal void OnActionLogChanged()
        {
            try { External.OnActionLogChanged(active); }
            catch (Exception e) { BrainLog.Exception("action log", e); }
        }

        // ---------- context (game <-> menu) ----------

        internal void SyncContext()
        {
            if (!Store.Sync()) return;
            // A different conversation is now active: drop everything that belonged to the old one.
            if (active != null)
            {
                try { active.Cts?.Cancel(); } catch { }
                EndAgentTurn(active);
                AccountCost(active);
                active = null;
                busyLabel = "";
            }
            if (planJob != null)
            {
                var pj = planJob;
                planJob = null;
                var cur = PlanBroker.Current;
                if (cur != null && cur.Id == pj.PendingPlanId && cur.Decision == null) PlanBroker.Clear();
            }
            queuedText = null;
            External.Reset();
            Offers.Reset();
            try { RimlingServices.Llm?.ResetSessions(); } catch (Exception e) { BrainLog.Exception("reset sessions", e); }
            Modes.StopTemporary(TempStop.GameChanged, null);
            Modes.Reset();
            Presenter.Rest();
            RaiseChanged();
        }

        bool resumedForOrientation;
        string lastOrientationBlock;
        // MAIN THREAD: take over the one setup/start pause present when autopilot was explicitly started. Later player
        // pauses are never owned. A mature colony resumes immediately; a fresh start resumes after a real game action
        // package and in every case no later than 30 real seconds when safe.
        internal void ResumeAfterFirstOrientationAction()
        {
            var job = active;
            if (job == null || job.Kind != TurnKind.Autopilot || job.Cycle != BrainModes.Cycle.Orientation) { resumedForOrientation = false; lastOrientationBlock = null; return; }
            if (resumedForOrientation) return;
            if (!AutopilotState.OrientationOwnsPause) return;
            int useful = job.AgentTurn?.UsefulGameActions ?? job.LocalTurn?.UsefulGameActions ?? 0;
            double now = PlanBroker.RealtimeApprox();
            if (useful == 0 && now < AutopilotState.OrientationResumeDeadline) return;
            string block = null;
            try
            {
                var tm = Find.TickManager;
                if (LongEventHandler.AnyEventNowOrWaiting || ToolRegistry.GameBusy()) block = "game_loading";
                else if (AutopilotState.PlayerPaused) block = "player_pause";
                else if (AutopilotState.DangerPauseHold || CombatWatcher.AnyFight) block = "acute_danger";
                else if (tm == null) block = "no_tick_manager";
                else if (GameCompat.ForcePaused(tm)) block = "blocking_dialog_or_game_state";
                if (block != null)
                {
                    AutopilotState.SetOrientationBlock(block);
                    if (block != lastOrientationBlock)
                    {
                        lastOrientationBlock = block;
                        SessionLog.Write("orientation_resume_blocked", o => o.Set("turn", job.Id).Set("reason", block)
                            .Set("usefulGameActions", useful).Set("deadlineReached", now >= AutopilotState.OrientationResumeDeadline));
                    }
                    return;
                }
                resumedForOrientation = true;
                AutopilotState.FinishOrientationResume();
                if (tm.Paused) { tm.CurTimeSpeed = TimeSpeed.Normal; AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "orientation_resume"); }
                SessionLog.Write("orientation_resume", o => o.Set("turn", job.Id).Set("reason", useful > 0 ? "useful_action_package" : "deadline")
                    .Set("usefulGameActions", useful).Set("seconds", Math.Round(now - AutopilotState.OrientationStartedAt, 1)));
            }
            catch { }
        }

        internal void SlowUpdate()
        {
            BrainText.RefreshErrorSignatures();   // cheap unless the game language changed
            try { SyncContext(); } catch (Exception e) { BrainLog.Exception("sync", e); }
            try { Presenter.Update(); } catch (Exception e) { BrainLog.Exception("presenter", e); }
            if (active?.Kind == TurnKind.Autopilot && active.Cycle != BrainModes.Cycle.Defence && active.Cycle != BrainModes.Cycle.Orientation && !active.SlowHintQueued &&
                !active.Token.IsCancellationRequested && (active.AgentTurn?.UsefulActions ?? active.LocalTurn?.UsefulActions ?? 0) == 0 &&
                (active.AgentTurn?.ReadCalls ?? active.LocalTurn?.ReadCalls ?? 0) > 0)
            {
                double firstAction = (active.Effort ?? EffortProfile.ForSettings(RimlingMod.Settings)).IdleSeconds;
                if (PlanBroker.RealtimeApprox() - active.StartedAt >= Math.Max(20, firstAction - 30))
                {
                    active.SlowHintQueued = true;
                    const string hint = "[FOCUS CHECK] You have live observations but no useful action yet. Use new evidence to resolve the best evidenced bottleneck, or record a concrete blocker and recheck condition. Do not restart the audit or mutate merely to beat the timer.";
                    RequestActiveAutopilotHint(hint);
                    SessionLog.Write("turn_hint_pending", o => o.Set("turn", active.Id).Set("cycle", active.Cycle.ToString())
                        .Set("afterSeconds", Math.Round(PlanBroker.RealtimeApprox() - active.StartedAt, 1)).Set("reason", "reads_without_action"));
                }
            }
            // Reading/diagnosis is legitimate progress; never force a mutation to beat a timer.
            if (active?.Kind == TurnKind.Autopilot && active.Cycle == BrainModes.Cycle.Defence && !active.SlowHintQueued &&
                !active.Token.IsCancellationRequested && (active.AgentTurn?.UsefulGameActions ?? active.LocalTurn?.UsefulGameActions ?? 0) == 0 &&
                PlanBroker.RealtimeApprox() - active.StartedAt >= 120)
            {
                active.SlowHintQueued = true;
                const string hint = "[DEFENCE CHECK] The game may continue under safe existing orders. Re-read the concrete halt reason before changing anything; do not restart valid jobs or claim a resolved danger without live evidence.";
                active.LocalTurn?.RequestHint(hint);
                active.AgentTurn?.RequestHint(hint);
                SessionLog.Write("turn_hint_pending", o => o.Set("turn", active.Id).Set("cycle", "Defence").Set("afterSeconds", 120));
            }
            try { CombatWatcher.Poll(); } catch (Exception e) { BrainLog.Exception("combat watch", e); }
            try { Modes.SlowUpdate(); } catch (Exception e) { BrainLog.Exception("modes", e); }
            if (++slowTicks % 4 != 0) return;   // the rest every ~2 s
            try { Secrets.Poll(); } catch (Exception e) { BrainLog.Exception("secrets", e); }
            try { CheckTrustEnded(); } catch (Exception e) { BrainLog.Exception("trust", e); }
        }

        // "Approve everything for X minutes" ran out (or the player ended it): say so once, when it mattered.
        void CheckTrustEnded()
        {
            bool now = PlanBroker.TrustActive;
            if (trustWasActive && !now)
            {
                var s = RimlingMod.Settings;
                if (s != null && s.approvalMode != ApprovalMode.AlwaysAllow) Presenter.SystemEntry("Rimling.Brain.TrustEnded");
            }
            trustWasActive = now;
        }

        internal void OnSignal(GameSignal s)
        {
            try
            {
                if (s == null) return;
                if (s.Kind == SignalKind.GameLoaded || s.Kind == SignalKind.NewGameStarted) SyncContext();
                Modes.OnSignal(s);
                Offers.OnSignal(s);
            }
            catch (Exception e) { BrainLog.Exception("signal", e); }
        }
    }
}
