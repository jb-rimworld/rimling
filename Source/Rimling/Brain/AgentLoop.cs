using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Brain
{
    // The agent loop. Every method here runs on a WORKER thread and blocks on network calls; game
    // access goes through ToolRegistry.InvokeFromWorker / RimlingMainThread.Run, UI updates through
    // the BrainService (which enqueues them onto the main thread).
    internal sealed class AgentLoop
    {
        readonly BrainService host;
        int callSeq;

        public AgentLoop(BrainService host) { this.host = host; }

        // Runs a turn from the beginning. Switches once to the fallback backend when the very first
        // call fails and the fallback works differently (e.g. CLI subscription -> OpenRouter).
        public TurnOutcome Run(TurnJob job)
        {
            while (true)
            {
                TurnOutcome o = job.IsCli ? RunCli(job) : RunToolLoop(job);
                if (o.Kind == OutcomeKind.Error && CanSwitchBackendKind(job))
                {
                    BrainLog.Debug("switching to fallback backend " + job.Fallback.Id + " after: " + o.Error);
                    job.Backend = job.Fallback;
                    job.Fallback = null;
                    job.UsedFallback = true;
                    job.Messages = Clone(job.BaseMessages);
                    job.Trace.Clear();
                    continue;
                }
                return o;
            }
        }

        bool CanSwitchBackendKind(TurnJob job)
        {
            if (job.Fallback == null || job.UsedFallback || job.Token.IsCancellationRequested) return false;
            if (job.Fallback == job.Backend || job.Fallback.DrivesToolsItself == job.Backend.DrivesToolsItself) return false;
            int actions;
            lock (job.Actions) actions = job.Actions.Count;
            if (actions > 0 || job.Trace.Count > 0 || job.RoundsUsed > 1) return false;
            try { return job.Fallback.IsReady(out _); } catch { return false; }
        }

        // ---------- CLI backends: the CLI calls our MCP tools itself ----------

        // PreRound binds an AgentTurn to the job, so the MCP calls the CLI makes meanwhile follow this turn's
        // policy and action limit; it ends as soon as the CLI is done (or the turn is cancelled).
        TurnOutcome RunCli(TurnJob job)
        {
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            try
            {
                var pre = PreRound(job);
                if (pre.Block != null) return pre.Block;
                host.PostStatus(job, "Rimling.Brain.Busy.Working", 0);
                var resp = Call(job, MakeRequest(job, Clone(job.BaseMessages), pre.Tools));
                if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
                if (!resp.Ok) return TurnOutcome.Of(OutcomeKind.Error, null, RLog.Redact(resp.Error ?? "unknown error"));
                return TurnOutcome.Of(OutcomeKind.Done, resp.Text);
            }
            finally { BrainService.EndAgentTurn(job); }
        }

        // ---------- tool-driving backends (OpenRouter / custom) ----------

        TurnOutcome RunToolLoop(TurnJob job)
        {
            int maxRounds = Math.Max(2, job.MaxRounds);
            while (true)
            {
                if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
                var pre = PreRound(job);
                if (pre.Block != null) return pre.Block;

                if (job.RoundsUsed >= maxRounds - 1 && job.Trace.Count > 0)
                    return FinalWithoutTools(job, "You reached the step limit for this turn. Tell the player in 1-2 short sentences what you found or did, and what is still open.");

                host.PostStatus(job, job.Trace.Count == 0 ? FirstStatusKey(job) : "Rimling.Brain.Busy.Thinking", 0);
                var resp = Call(job, MakeRequest(job, job.Messages, pre.Tools));
                if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
                if (!resp.Ok) return TurnOutcome.Of(OutcomeKind.Error, null, RLog.Redact(resp.Error ?? "unknown error"));
                if (resp.ToolCalls == null || resp.ToolCalls.Count == 0)
                {
                    // Self-check for multi-step requests: models (esp. fast ones) often stop halfway and announce
                    // the next step instead of doing it. If this chat turn already used tools and rounds remain,
                    // ask once whether anything the player asked for is still open; if so the model continues.
                    if (job.Kind == TurnKind.Chat && job.Policy == ToolPolicy.Full && job.ActionsDone > 0 && job.ContinueNudges < (job.PreGame ? 2 : 1)
                        && job.RoundsUsed < maxRounds - 2 && !job.Token.IsCancellationRequested)
                    {
                        job.ContinueNudges++;
                        job.Messages.Add(LlmMessage.Assistant(resp.Text ?? ""));
                        job.Messages.Add(LlmMessage.User("[SELF-CHECK] Re-read the player's LATEST message (older ones are done). If ANY part of it is not done yet and you are able to do it, " +
                            "continue NOW by calling the next tools (do not ask for permission, do not announce it). If everything is done or you are blocked, " +
                            "reply with the final short message for the player in " + job.LanguageName + " (you may repeat your last message)."));
                        continue;
                    }
                    // Autopilot: a turn that changed only one or two things usually stopped too early (big models especially).
                    if (job.Kind == TurnKind.Autopilot && job.Policy == ToolPolicy.Full && job.ActionsDone > 0 && job.ActionsDone < 3
                        && job.ContinueNudges < 1 && job.RoundsUsed < maxRounds - 2 && job.Cycle != BrainModes.Cycle.Defence && !job.Token.IsCancellationRequested)
                    {
                        job.ContinueNudges++;
                        job.Messages.Add(LlmMessage.Assistant(resp.Text ?? ""));
                        job.Messages.Add(LlmMessage.User("[SELF-CHECK] You changed only " + job.ActionsDone + " thing(s) this turn. Look at the alerts, your notebook plan " +
                            "and the colony once more: is there anything else that would clearly help now (work, bills, zones, building, research, animals, " +
                            "prisoners, a wake-up, a notebook update)? If yes, do it NOW with several parallel tool calls. Otherwise reply with your final short " +
                            "report in " + job.LanguageName + "."));
                        continue;
                    }
                    return TurnOutcome.Of(OutcomeKind.Done, resp.Text);
                }

                foreach (var c in resp.ToolCalls)
                {
                    if (string.IsNullOrEmpty(c.Id)) c.Id = "call_" + job.Id + "_" + (++callSeq);
                    if (c.Name == null) c.Name = "";
                }
                job.Messages.Add(LlmMessage.Assistant(resp.Text, resp.ToolCalls));

                var units = new List<CallUnit>();
                foreach (var c in resp.ToolCalls) units.Add(ToolRunner.Parse(c));
                host.PostStatus(job, "Rimling.Brain.Busy.Tools", units.Count);

                var needApproval = new List<CallUnit>();
                foreach (var u in units)
                {
                    if (job.Token.IsCancellationRequested) break;
                    if (!u.IsMutation) { ToolRunner.Execute(u, job); continue; }
                    switch (job.Policy)
                    {
                        case ToolPolicy.ReadsOnly:
                            ToolRunner.Reject(u, "not_allowed", "This is an observation-only moment: do not change anything now. Offer the change to the player instead.", job);
                            break;
                        case ToolPolicy.ReadsPlusPact:
                            if (ToolRunner.IsApprovalExempt(u)) ToolRunner.Execute(u, job);
                            else ToolRunner.Reject(u, "not_allowed", "Only offer_pact may change anything in this moment. Offer other changes to the player instead.", job);
                            break;
                        case ToolPolicy.Closing:
                            ToolRunner.Reject(u, "not_now", "No more changes in this turn. Tell the player what was done.", job);
                            break;
                        case ToolPolicy.ReadsPlusListed:
                            if (!OnlyListedMutations(u, job))
                                ToolRunner.Reject(u, "not_allowed", ListedRefusal(job), job);
                            else if (!job.AutoApprove && !ToolRunner.IsApprovalExempt(u) && NeedsApproval(u, job.Caller)) needApproval.Add(u);
                            else ToolRunner.Execute(u, job);
                            break;
                        default:
                            if (!job.AutoApprove && !ToolRunner.IsApprovalExempt(u) && NeedsApproval(u, job.Caller)) needApproval.Add(u);
                            else ToolRunner.Execute(u, job);
                            break;
                    }
                }
                if (job.Token.IsCancellationRequested) { PostNewActions(job); return TurnOutcome.Of(OutcomeKind.Cancelled); }

                if (needApproval.Count > 0)
                {
                    host.PostStatus(job, "Rimling.Brain.Busy.Planning", 0);
                    var calls = ToolRunner.BuildPlan(needApproval, job);
                    if (calls.Count > 0)
                    {
                        PostNewActions(job);
                        job.PendingUnits = units;
                        job.PlanText = resp.Text;
                        var o = TurnOutcome.Of(OutcomeKind.AwaitingPlan);
                        o.PlanCalls = calls;
                        return o;
                    }
                }

                AppendToolMessages(job, units);
                PostNewActions(job);
            }
        }

        // After the player decided on a plan. withModel=false: the Brain is busy with another turn, so
        // only execute/decline and report, without a closing model call.
        public TurnOutcome ContinueAfterPlan(TurnJob job, bool accepted, bool withModel)
        {
            var units = job.PendingUnits ?? new List<CallUnit>();
            job.PendingUnits = null;
            if (accepted)
            {
                host.PostStatus(job, "Rimling.Brain.Busy.Applying", 0);
                foreach (var u in units)
                {
                    if (u.Resolved) continue;
                    ToolRunner.Execute(u, job);
                }
                AppendToolMessages(job, units);
                PostNewActions(job);
                if (!withModel) return TurnOutcome.Of(OutcomeKind.Done);
                if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
                // Keep working on the rest of the request ("…and then click Next"): the normal loop continues
                // with the remaining rounds; further changes get their own plan card again.
                if (job.Policy == ToolPolicy.Full) return RunToolLoop(job);
                job.Policy = ToolPolicy.Closing;
                return ClosingAfterPlan(job);
            }

            foreach (var u in units)
                if (!u.Resolved) ToolRunner.Reject(u, "declined_by_user", "The player declined this change.", job);
            AppendToolMessages(job, units);
            if (!withModel) return TurnOutcome.Of(OutcomeKind.Done);
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            string planNote = string.IsNullOrWhiteSpace(job.PlanText) ? "" : " Your plan message was: \"" + BrainText.OneLine(job.PlanText, 300) + "\".";
            return FinalWithoutTools(job, "The player declined your plan." + planNote +
                " Accept it kindly in one short sentence and do not propose it again unless asked.");
        }

        // Exactly ONE model call after an accepted plan. Tools stay offered (the history ends with tool
        // traffic, which some providers reject without tool definitions), but mutations are
        // auto-rejected: tool calls in this answer are never executed and no further round follows.
        // Its text is the closing message; an empty one falls back to a localized "Done!" (ChatReply).
        TurnOutcome ClosingAfterPlan(TurnJob job)
        {
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            var pre = PreRound(job);
            if (pre.Block != null) return pre.Block;
            host.PostStatus(job, "Rimling.Brain.Busy.Thinking", 0);
            var resp = Call(job, MakeRequest(job, job.Messages, pre.Tools));
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            if (!resp.Ok) return TurnOutcome.Of(OutcomeKind.Error, null, RLog.Redact(resp.Error ?? "unknown error"));
            if (resp.ToolCalls != null && resp.ToolCalls.Count > 0)
                BrainLog.Debug("closing call after plan asked for " + resp.ToolCalls.Count + " tool call(s); not executed");
            // Models often answer an accepted plan with more tool calls and no text: ask once more, tool-free,
            // so the player gets a real sentence in the right language instead of a generic "Done!".
            if (string.IsNullOrWhiteSpace(resp.Text))
                return FinalWithoutTools(job, "The player accepted your plan and it has been carried out (results above). Tell them in one or two short, in-character sentences what changed.");
            return TurnOutcome.Of(OutcomeKind.Done, resp.Text);
        }

        // A closing call without any tool blocks: the tool traffic is summarised as text, so every
        // provider accepts the request even though no tools are offered.
        TurnOutcome FinalWithoutTools(TurnJob job, string instruction)
        {
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            var msgs = Clone(job.BaseMessages);
            string text = PromptBuilder.ToolLogSummary(job, instruction + " Reply in " + job.LanguageName + ". Do not call tools.");
            ConversationStore.Append(msgs, LlmMessage.User(text));
            host.PostStatus(job, "Rimling.Brain.Busy.Thinking", 0);
            var resp = Call(job, MakeRequest(job, msgs, new List<ToolDef>()));
            if (job.Token.IsCancellationRequested) return TurnOutcome.Of(OutcomeKind.Cancelled);
            if (!resp.Ok) return TurnOutcome.Of(OutcomeKind.Error, null, RLog.Redact(resp.Error ?? "unknown error"));
            return TurnOutcome.Of(OutcomeKind.Done, resp.Text);
        }

        // ---------- helpers ----------

        static string FirstStatusKey(TurnJob job)
        {
            switch (job.Kind)
            {
                case TurnKind.Autopilot: return "Rimling.Brain.Busy.Autopilot";
                case TurnKind.Observe:
                case TurnKind.Random: return "Rimling.Brain.Busy.Observing";
                default: return "Rimling.Brain.Busy.Thinking";
            }
        }

        // settings.approvalMode via PlanBroker: AlwaysAsk = every change; Auto = only calls the model marked with
        // "confirm": true; AlwaysAllow = never. Time trust ("approve everything for X minutes") covers Brain/Autopilot.
        static bool NeedsApproval(CallUnit u, ToolCaller caller)
        {
            foreach (var i in u.Items)
                if (i.Mutates && PlanBroker.NeedsApproval(i.Def, caller, u.ConfirmRequested)) return true;
            return false;
        }

        static bool OnlyListedMutations(CallUnit u, TurnJob job)
        {
            foreach (var i in u.Items)
                if (i.Mutates && (job.AllowedMutations == null || !job.AllowedMutations.Contains(i.Tool))) return false;
            return true;
        }

        static string ListedRefusal(TurnJob job)
        {
            if (job.AllowedMutations == null || job.AllowedMutations.Count == 0)
                return "This moment is for looking only: do not change anything now. Offer the change to the player instead.";
            return "In this moment you may only change things with: " + string.Join(", ", new List<string>(job.AllowedMutations).ToArray()) + ". Offer other changes to the player instead.";
        }

        const double MaxGameWaitSeconds = 180;

        // Main-thread checks before every model call. While the game loads, settles or generates a map, the turn
        // waits here (no model call, no tool) and continues once the game is ready; after 3 minutes, or when the
        // player cancels, it ends quietly as cancelled.
        PreRoundInfo PreRound(TurnJob job)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            bool announced = false;
            while (true)
            {
                PreRoundInfo info;
                try { info = RimlingMainThread.Run(() => host.PreRound(job), 15000) ?? new PreRoundInfo(); }
                catch (TimeoutException)
                {
                    return new PreRoundInfo { Block = TurnOutcome.Of(OutcomeKind.Error, null, "timeout: the game did not respond") };
                }
                catch (Exception e)
                {
                    BrainLog.Exception("pre-round", e);
                    return new PreRoundInfo { Block = TurnOutcome.Of(OutcomeKind.Error, null, e.Message) };
                }
                if (!info.WaitForGame) return info;
                if (job.Token.IsCancellationRequested) return new PreRoundInfo { Block = TurnOutcome.Of(OutcomeKind.Cancelled) };
                if (waited.Elapsed.TotalSeconds >= MaxGameWaitSeconds)
                {
                    BrainLog.Debug("turn " + job.Id + " gave up waiting for the game to finish loading");
                    return new PreRoundInfo { Block = TurnOutcome.Of(OutcomeKind.Cancelled) };
                }
                if (!announced) { announced = true; host.PostStatus(job, "Rimling.Brain.Busy.WaitingForGame", 0); }
                System.Threading.Thread.Sleep(500);
            }
        }

        LlmRequest MakeRequest(TurnJob job, List<LlmMessage> messages, List<ToolDef> tools)
        {
            return new LlmRequest
            {
                Model = null,
                Messages = messages,
                Tools = tools ?? new List<ToolDef>(),
                Temperature = job.Temperature,
                MaxTokens = job.MaxTokens,
                Purpose = job.Purpose,
                Cancel = job.Token
            };
        }

        // One model call with same-kind fallback (e.g. a second OpenRouter model) on failure.
        LlmResponse Call(TurnJob job, LlmRequest req)
        {
            job.RoundsUsed++;
            var r = SafeComplete(job.Backend, req);
            Account(job, job.Backend, r);
            if (!r.Ok && !job.Token.IsCancellationRequested && job.Fallback != null && job.Fallback != job.Backend
                && job.Fallback.DrivesToolsItself == job.Backend.DrivesToolsItself && BrainText.Classify(r.Error) != ErrorKind.Cancelled)
            {
                bool ready;
                try { ready = job.Fallback.IsReady(out _); } catch { ready = false; }
                if (ready)
                {
                    BrainLog.Warn("fallback", "Chat backend failed (" + BrainText.Trunc(r.Error, 200) + "); trying the fallback " + job.Fallback.Id + ".");
                    var r2 = SafeComplete(job.Fallback, req);
                    Account(job, job.Fallback, r2);
                    if (r2.Ok)
                    {
                        job.Backend = job.Fallback;
                        job.Fallback = null;
                        job.UsedFallback = true;
                        return r2;
                    }
                }
            }
            return r;
        }

        // Records the call's cost as money only for paid backends (see TurnJob.AddPaidCost).
        static void Account(TurnJob job, ILlmBackend backend, LlmResponse r)
        {
            if (r == null) return;
            if (backend != null && (!backend.DrivesToolsItself || backend.BillsPerUse)) job.AddPaidCost(r.CostUsd);
            if (r.CostIsEstimate) job.CostIsEstimate = true;
            if (!string.IsNullOrEmpty(r.ModelUsed)) job.ModelUsed = r.ModelUsed;
        }

        static LlmResponse SafeComplete(ILlmBackend backend, LlmRequest req)
        {
            if (backend == null) return new LlmResponse { Ok = false, Error = "no backend" };
            try
            {
                var r = backend.Complete(req);
                if (r == null) return new LlmResponse { Ok = false, Error = "empty response" };
                if (r.ToolCalls == null) r.ToolCalls = new List<LlmToolCall>();
                return r;
            }
            catch (OperationCanceledException) { return new LlmResponse { Ok = false, Error = "cancelled" }; }
            catch (Exception e)
            {
                BrainLog.Exception("backend " + backend.Id, e);
                return new LlmResponse { Ok = false, Error = (e.InnerException ?? e).Message };
            }
        }

        // Tool results go back as tool messages. Images a tool returned (e.g. a screenshot) stay on their tool
        // message (LlmMessage.ToolWithImages); the backend's wire code sends them as a user message with image parts
        // right after the tool results when the model can see images, and otherwise replaces them with a short
        // "screenshot unavailable for this model" note (Llm/ChatWire). Older pictures are left out there too.
        static void AppendToolMessages(TurnJob job, List<CallUnit> units)
        {
            foreach (var u in units)
            {
                string content = u.ModelResult ?? ToolResult.Fail("failed", "Not executed.").ToModelString();
                var imgs = ValidImages(u.Images);
                if (imgs.Count > MaxImagesPerCall) imgs = imgs.GetRange(imgs.Count - MaxImagesPerCall, MaxImagesPerCall);
                job.Messages.Add(imgs.Count > 0
                    ? LlmMessage.ToolWithImages(u.Call?.Id ?? "", u.Call?.Name ?? "", content, imgs)
                    : LlmMessage.Tool(u.Call?.Id ?? "", u.Call?.Name ?? "", content));
            }
        }

        const int MaxImagesPerCall = 3;

        static List<LlmImage> ValidImages(List<LlmImage> src)
        {
            var res = new List<LlmImage>();
            if (src == null) return res;
            foreach (var i in src) if (i != null && i.IsValid) res.Add(i);
            return res;
        }

        // Hands newly executed actions to the main thread for the transcript (snapshot, no shared list).
        void PostNewActions(TurnJob job)
        {
            List<ExecutedAction> fresh;
            lock (job.Actions)
            {
                if (job.ActionsPosted >= job.Actions.Count) return;
                fresh = job.Actions.GetRange(job.ActionsPosted, job.Actions.Count - job.ActionsPosted);
                job.ActionsPosted = job.Actions.Count;
            }
            host.PostActions(job, fresh);
        }

        public static List<LlmMessage> Clone(List<LlmMessage> src)
        {
            var res = new List<LlmMessage>(src != null ? src.Count : 0);
            if (src == null) return res;
            foreach (var m in src)
            {
                if (m == null) continue;
                res.Add(m.Clone());   // keeps Images
            }
            return res;
        }
    }
}
