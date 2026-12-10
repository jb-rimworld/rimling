using System;
using System.Collections.Generic;
using System.Text;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Everything the player sees or hears from the Brain: transcript entries, speech bubbles, voice,
    // creature activity/mood. MAIN THREAD ONLY. All texts are localized ("Rimling.Brain.*").
    internal sealed class BrainPresenter
    {
        readonly BrainService brain;
        bool talking;
        bool sawSpeaking;
        float talkWaitUntil;
        float lastWakeErrorAt = -9999f;
        float lastBudgetNoticeAt = -9999f;

        public BrainPresenter(BrainService brain) { this.brain = brain; }

        static RimlingSettings S => RimlingMod.Settings;
        static float Now { get { try { return UnityEngine.Time.realtimeSinceStartup; } catch { return 0f; } } }

        // ---------- entries ----------

        public ChatEntry Entry(string role, string text, string detail = null, double cost = 0, int actionLogId = -1)
        {
            var e = new ChatEntry { Role = role, Text = text ?? "", Detail = detail, CostUsd = cost, ActionLogId = actionLogId, RealTime = Now };
            brain.Store.AddEntry(e);
            brain.RaiseChanged();
            return e;
        }

        public void SystemEntry(string key) => Entry("system", key.Translate().Resolve());

        public void UserEntry(string text, InputSource source)
        {
            Entry("user", text, source == InputSource.Voice ? "Rimling.Brain.ViaVoice".Translate().Resolve() : null);
        }

        // ---------- creature / voice ----------

        public void SetActivity(CreatureActivity a)
        {
            try { RimlingServices.Creature?.SetActivity(a); } catch (Exception e) { BrainLog.Exception("creature activity", e); }
        }

        public void Bubble(string text, float seconds = -1f)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { RimlingServices.Creature?.ShowBubble(BrainText.BubbleText(text), seconds); } catch (Exception e) { BrainLog.Exception("bubble", e); }
        }

        public void React(CreatureMood mood, float seconds = 3f)
        {
            try { RimlingServices.Creature?.React(mood, seconds); } catch (Exception e) { BrainLog.Exception("react", e); }
        }

        public void Emote(string id)
        {
            try { RimlingServices.Creature?.Emote(id); } catch (Exception e) { BrainLog.Exception("emote", e); }
        }

        public CreatureActivity Resting()
        {
            var s = S;
            if (s != null && (s.mode == CompanionMode.Autopilot || brain.Modes.TempActive) && brain.Store.InGame) return CreatureActivity.Autopilot;
            return CreatureActivity.Idle;
        }

        public void Rest()
        {
            talking = false;
            SetActivity(Resting());
        }

        public void OnTurnStart(TurnJob job)
        {
            talking = false;
            if (job.Kind == TurnKind.Autopilot) SetActivity(CreatureActivity.Autopilot);
            else SetActivity(job.IsCli ? CreatureActivity.Working : CreatureActivity.Thinking);
        }

        // Shows the bubble, speaks (if enabled) and keeps the creature in Talking until speech ends.
        public void Say(string text, bool speak)
        {
            Bubble(text);
            var s = S;
            var output = s != null ? s.voiceOutput : VoiceOutput.Babble;
            bool voiced = speak && output != VoiceOutput.Off && RimlingServices.Voice != null;
            if (voiced)
            {
                try { RimlingServices.Voice.Speak(text); } catch (Exception e) { BrainLog.Exception("speak", e); voiced = false; }
            }
            talking = true;
            sawSpeaking = false;
            float read = Math.Min(10f, Math.Max(1.5f, text.Length * 0.045f));
            talkWaitUntil = Now + (voiced ? (output == VoiceOutput.Speech ? 15f : 3f) : read);
            SetActivity(CreatureActivity.Talking);
        }

        // Called from the slow update: ends Talking when the voice stopped (or never started).
        public void Update()
        {
            if (!talking) return;
            bool speaking = false;
            try { speaking = RimlingServices.Voice != null && RimlingServices.Voice.IsSpeaking; } catch { }
            if (speaking) { sawSpeaking = true; return; }
            if (sawSpeaking || Now > talkWaitUntil)
            {
                talking = false;
                if (!brain.Busy) SetActivity(Resting());
            }
        }

        // ---------- turn results ----------

        public void Actions(TurnJob job, List<ExecutedAction> actions)
        {
            if (job.Kind == TurnKind.Autopilot) return;   // autopilot gets one summary line per cycle
            foreach (var a in actions)
            {
                string text = a.Changes != null && a.Changes.Count > 0 ? string.Join("\n", a.Changes.ToArray()) : (a.Summary ?? a.Tool);
                Entry("action", BrainText.StripEmoji(text), a.Tool, 0, a.ActionLogId);
            }
        }

        public void ChatReply(TurnJob job, string text)
        {
            string clean = BrainText.IsSilent(text) ? "" : BrainText.CleanForDisplay(text);
            if (string.IsNullOrEmpty(clean))
                clean = (job.Actions.Count > 0 ? "Rimling.Brain.EmptyAfterActions" : "Rimling.Brain.EmptyReply").Translate().Resolve();
            Entry("assistant", clean, ModelDetail(job), EntryCost(job));
            brain.Store.AddTurn("assistant", clean + ActionsNote(job));
            Say(clean, true);
            if (job.Actions.Count > 0) React(CreatureMood.Proud, 2.5f);
            var comp = brain.Store.Component;
            if (comp != null) comp.friendship++;   // cosmetic: grows with every conversation
        }

        // Curious / random wakes: nothing at all when the model stays silent.
        public void WakeReply(TurnJob job, string text)
        {
            if (BrainText.IsSilent(text) && job.Actions.Count == 0) { Rest(); return; }
            string clean = BrainText.IsSilent(text) ? "" : BrainText.CleanForDisplay(text);
            if (string.IsNullOrEmpty(clean)) { Rest(); return; }
            brain.Store.AddTurn("event", job.HistoryUserText);
            brain.Store.AddTurn("assistant", clean + ActionsNote(job));
            Entry("assistant", clean, ModelDetail(job), EntryCost(job));
            Say(clean, true);
        }

        // Autopilot: one line per cycle that changed something, nothing when idle.
        public void AutopilotReply(TurnJob job, string text)
        {
            if (job.Actions.Count == 0) { Rest(); return; }
            string line = BrainText.IsSilent(text) ? "" : BrainText.CleanForDisplay(text);
            if (string.IsNullOrEmpty(line)) line = "Rimling.Brain.AutopilotDidN".Translate(job.Actions.Count).Resolve();
            line = BrainText.OneLine(line, 300);
            var changes = new List<string>();
            foreach (var a in job.Actions)
            {
                if (a.Changes != null && a.Changes.Count > 0) changes.AddRange(a.Changes);
                else if (!string.IsNullOrEmpty(a.Summary)) changes.Add(a.Summary);
            }
            string detail = BrainText.StripEmoji(string.Join("\n", changes.ToArray()));
            int id = job.Actions.Count == 1 ? job.Actions[0].ActionLogId : -1;
            Entry("action", "Rimling.Brain.AutopilotLine".Translate(line).Resolve(), detail, EntryCost(job), id);
            var hist = new StringBuilder("Autopilot: ").Append(line);
            for (int i = 0; i < changes.Count && i < 8; i++) hist.Append("\n- ").Append(BrainText.OneLine(changes[i], 120));
            brain.Store.AddTurn("action", hist.ToString());
            Say(line, false);
        }

        public void Cancelled(TurnJob job)
        {
            if (job != null && job.Kind == TurnKind.Chat)
            {
                SystemEntry("Rimling.Brain.Cancelled");
                Bubble("Rimling.Brain.Cancelled".Translate().Resolve(), 3f);
            }
            Rest();
        }

        public void Error(TurnJob job, string error)
        {
            BrainLog.Warn("llm-error", "Model call failed: " + error);
            if (job != null && job.Kind != TurnKind.Chat)
            {
                // Unrequested wakes must not flood the chat: at most one notice every 10 minutes.
                if (Now - lastWakeErrorAt < 600f) { Rest(); return; }
                lastWakeErrorAt = Now;
            }
            BrainText.RefreshErrorSignatures();
            string key;
            var kind = BrainText.Classify(error, out bool friendly);
            switch (kind)
            {
                case ErrorKind.Cancelled: Cancelled(job); return;
                case ErrorKind.Timeout: key = "Rimling.Brain.Error.Timeout"; break;
                case ErrorKind.Auth: key = "Rimling.Brain.Error.Auth"; break;
                case ErrorKind.Credits: key = "Rimling.Brain.Error.Credits"; break;
                case ErrorKind.RateLimit: key = "Rimling.Brain.Error.RateLimit"; break;
                case ErrorKind.Network: key = "Rimling.Brain.Error.Network"; break;
                case ErrorKind.ModelUnavailable: key = "Rimling.Brain.Error.Model"; break;
                default: key = "Rimling.Brain.Error.Generic"; break;
            }
            string detail = BrainText.Trunc(RLog.Redact(error ?? ""), 400);
            // The backends' own translated sentences say exactly what to do ("…isn't signed in, click Log in"): show
            // them as they are. Only raw/technical errors get the general explanation (the raw text as tooltip).
            if (friendly) Entry("error", BrainText.StripControl(detail));
            else Entry("error", key.Translate().Resolve(), detail);
            Bubble("Rimling.Brain.Error.Bubble".Translate().Resolve());
            React(CreatureMood.Sad, 2.5f);
            Rest();
        }

        public void Budget(TurnJob job, string which)
        {
            var s = S;
            if (job != null && job.Kind != TurnKind.Chat)
            {
                if (Now - lastBudgetNoticeAt < 3600f) { Rest(); return; }
            }
            lastBudgetNoticeAt = Now;
            bool day = which == "day";
            string cap = BrainText.Money(s == null ? 0 : (day ? s.capUsdPerDay : s.capUsdPerHour));
            Entry("error", (day ? "Rimling.Brain.Budget.Day" : "Rimling.Brain.Budget.Hour").Translate(cap).Resolve());
            Bubble("Rimling.Brain.Budget.Bubble".Translate().Resolve());
            React(CreatureMood.Sad, 2f);
            Rest();
        }

        public void AutopilotCap()
        {
            var s = S;
            Entry("system", "Rimling.Brain.AutopilotCap".Translate(BrainText.Money(s != null ? s.autopilotCapUsdPerHour : 0)).Resolve());
            Bubble("Rimling.Brain.AutopilotCapBubble".Translate().Resolve());
            Rest();
        }

        // The autopilot backs off because no brain can answer (BrainModes): said once per episode, not per failed turn.
        public void AutopilotBackingOff(bool limit, string when, string detail)
        {
            string key = limit ? "Rimling.Brain.AutopilotBackoff.Limit" : "Rimling.Brain.AutopilotBackoff.Errors";
            BrainText.RefreshErrorSignatures();
            if (!limit && BrainText.Classify(detail) == ErrorKind.ContextTooSmall)
            {
                // A model on this computer with too little context: the reason in plain words, not "my last turns failed".
                Entry("error", BrainText.StripControl(BrainText.Trunc(RLog.Redact(detail), 600)), key.Translate(when ?? "").Resolve());
                Bubble("Rimling.Brain.AutopilotBackoff.ErrorsBubble".Translate().Resolve(), 6f);
                React(CreatureMood.Sad, 2f);
                if (!brain.Busy) Rest();
                return;
            }
            Entry("error", key.Translate(when ?? "").Resolve(), string.IsNullOrEmpty(detail) ? null : BrainText.Trunc(RLog.Redact(detail), 400));
            Bubble((limit ? "Rimling.Brain.AutopilotBackoff.LimitBubble" : "Rimling.Brain.AutopilotBackoff.ErrorsBubble").Translate().Resolve(), 6f);
            React(CreatureMood.Sad, 2f);
            if (!brain.Busy) Rest();
        }

        public void AutopilotNoBackend()
        {
            Entry("error", "Rimling.Brain.AutopilotNoBackend".Translate().Resolve());
            Bubble("Rimling.Brain.NoBackend.Bubble".Translate().Resolve());
        }

        // ---------- temporary autopilot ----------

        public void TempAutopilotStarted(float minutes, string goal)
        {
            string m = BrainText.Inv(minutes, "0.#");
            string text = string.IsNullOrEmpty(goal)
                ? "Rimling.Brain.TempAutopilot.Started".Translate(m).Resolve()
                : "Rimling.Brain.TempAutopilot.StartedGoal".Translate(m, BrainText.OneLine(goal, 200)).Resolve();
            Entry("system", text);
            brain.Store.AddTurn("action", text);   // the model (and the chat after a reload) knows it took over
            Bubble("Rimling.Brain.TempAutopilot.StartedBubble".Translate().Resolve(), 5f);
            React(CreatureMood.Proud, 2f);
            if (!brain.Busy) SetActivity(CreatureActivity.Autopilot);
        }

        public void TempAutopilotEnded(TempStop why, string reason)
        {
            string text;
            switch (why)
            {
                case TempStop.TimeUp: text = "Rimling.Brain.TempAutopilot.TimeUp".Translate().Resolve(); break;
                case TempStop.GoalReached:
                    text = string.IsNullOrEmpty(reason)
                        ? "Rimling.Brain.TempAutopilot.GoalReached".Translate().Resolve()
                        : "Rimling.Brain.TempAutopilot.GoalReachedWhy".Translate(BrainText.OneLine(BrainText.StripControl(reason), 200)).Resolve();
                    break;
                default: text = "Rimling.Brain.TempAutopilot.Stopped".Translate().Resolve(); break;
            }
            Entry("system", text);
            Bubble("Rimling.Brain.TempAutopilot.EndedBubble".Translate().Resolve(), 5f);
            brain.Store.AddTurn("action", text);
        }

        public void AutopilotDefending(string label)
        {
            string what = string.IsNullOrEmpty(label) ? "Rimling.Brain.ThreatUnknown".Translate().Resolve() : label;
            Entry("system", "Rimling.Brain.AutopilotDefending".Translate(what).Resolve());
            Bubble("Rimling.Brain.AutopilotDefendingBubble".Translate().Resolve(), 6f);
            React(CreatureMood.Scared, 3f);
        }

        public void SystemEntryText(string text) => Entry("system", text);

        public void AutopilotThreat(string label)
        {
            string what = string.IsNullOrEmpty(label) ? "Rimling.Brain.ThreatUnknown".Translate().Resolve() : label;
            Entry("system", "Rimling.Brain.AutopilotThreat".Translate(what).Resolve());
            Bubble("Rimling.Brain.AutopilotThreatBubble".Translate().Resolve(), 6f);
            React(CreatureMood.Scared, 3f);
        }

        // whyNot: the backend's own translated reason (key missing, model list still loading, program not found, …),
        // or null. The general "no brain connected yet" text is only for a Rimling that has no way to think chosen.
        public void NoBackend(string whyNot)
        {
            var s = S;
            bool notChosen = s == null || s.billingPath == BillingPath.None || string.IsNullOrWhiteSpace(whyNot);
            if (notChosen)
            {
                Entry("error", "Rimling.Brain.NoBackend".Translate().Resolve());
                Bubble("Rimling.Brain.NoBackend.Bubble".Translate().Resolve(), 8f);
            }
            else
            {
                Entry("error", BrainText.Trunc(BrainText.StripControl(whyNot.Trim()), 400));
                Bubble("Rimling.Brain.NotReady.Bubble".Translate().Resolve(), 8f);
            }
            React(CreatureMood.Sad, 2f);
            Rest();
        }

        // ---------- plans ----------

        public ChatEntry PlanEntry(PendingPlan plan, string summary)
        {
            return Entry("plan", PlanText(plan, summary));
        }

        public static string PlanText(PendingPlan plan, string summary)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(summary)) sb.Append(summary);
            if (plan?.Calls != null)
            {
                int n = 0;
                foreach (var c in plan.Calls)
                {
                    if (c == null) continue;
                    if (++n > 12) { sb.Append("\n- …"); break; }
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append("- ").Append(BrainText.OneLine(BrainText.StripEmoji(c.Preview ?? c.Tool), 160));
                }
            }
            return sb.ToString();
        }

        public void PlanProposed()
        {
            Bubble("Rimling.Brain.PlanBubble".Translate().Resolve(), 8f);
            Emote("exclaim");
            Rest();
        }

        // ---------- misc ----------

        string ModelDetail(TurnJob job)
        {
            string m = job.ModelUsed;
            if (string.IsNullOrEmpty(m)) m = job.Backend?.DisplayName ?? job.Backend?.Id;
            if (job.UsedFallback && !string.IsNullOrEmpty(m)) m += " (" + "Rimling.Brain.FallbackTag".Translate().Resolve() + ")";
            return m;
        }

        // Whether the NEXT model call of this turn costs money (used for the spending-cap checks). CLI
        // calls run on the player's subscription. Decided by the backend the turn is actually using,
        // NOT by settings.billingPath: a CLI turn that failed over to a paid fallback (CLI -> OpenRouter)
        // must hit the caps like any other paid turn.
        public static bool CountsAsMoney(TurnJob job) => job == null || job.Backend == null || !job.IsCli || job.Backend.BillsPerUse;

        // job.CostUsd only holds money spent on paid backends, so CLI turns show no cost.
        static double EntryCost(TurnJob job) => job.CostUsd;

        internal static string ActionsNote(TurnJob job)
        {
            if (job.Actions.Count == 0) return "";
            var parts = new List<string>();
            foreach (var a in job.Actions)
            {
                if (a.Changes != null && a.Changes.Count > 0) foreach (var c in a.Changes) parts.Add(BrainText.OneLine(c, 100));
                else parts.Add(BrainText.OneLine(a.Summary ?? a.Tool, 100));
                if (parts.Count >= 8) break;
            }
            return BrainText.ActionsMarker + BrainText.Trunc(string.Join("; ", parts.ToArray()), 500) + "]";
        }
    }
}
