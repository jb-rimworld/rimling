using System;
using System.Collections.Generic;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Mirrors what happens through MCP into the chat (MAIN THREAD ONLY): plan cards held for CLI
    // backends or external agents, and the changes they make (with undo links). CLI turns call our
    // tools through MCP (caller Mcp, with the agent token), so the changes recorded for that turn
    // (ActionEntry.TurnId) are also collected as the turn's actions; external clients' changes never are.
    internal sealed class ExternalActivity
    {
        readonly BrainService brain;
        int lastSeenActionId;
        string lastPlanId;
        PendingPlan shownPlan;
        ChatEntry shownPlanEntry;

        public ExternalActivity(BrainService brain)
        {
            this.brain = brain;
            try { foreach (var e in ActionLog.Entries) lastSeenActionId = Math.Max(lastSeenActionId, e.Id); } catch { }
        }

        public void Reset()
        {
            shownPlan = null;
            shownPlanEntry = null;
        }

        public void OnPlanChanged(PendingPlan cur, TurnJob active)
        {
            var presenter = brain.Presenter;
            // A plan we showed earlier got decided (by the player, a timeout or a newer plan).
            if (shownPlan != null && shownPlan.Decision != null)
            {
                presenter.SystemEntry(shownPlan.Decision == true ? "Rimling.Brain.PlanAccepted" : "Rimling.Brain.PlanDeclined");
                shownPlan = null;
                shownPlanEntry = null;
            }
            if (cur == null || cur.Decision != null || cur.Caller == ToolCaller.Brain) return;

            if (cur.Id != lastPlanId)
            {
                lastPlanId = cur.Id;
                if (AutoResolveForCliWake(cur, active)) return;
                // Only cards held for calls bound to the running CLI turn are Rimling's own plan; everything else
                // comes from an external client and is labelled as such.
                bool ours = active != null && active.IsCli && cur.Turn != null && ReferenceEquals(cur.Turn, active.AgentTurn);
                string summary = (ours ? "Rimling.Brain.PlanSummary" : "Rimling.Brain.ForeignPlan").Translate(cur.Calls?.Count ?? 0).Resolve();
                shownPlan = cur;
                shownPlanEntry = presenter.PlanEntry(cur, summary);
                presenter.Bubble((ours ? "Rimling.Brain.PlanBubble" : "Rimling.Brain.ForeignPlanBubble").Translate().Resolve(), 8f);
                presenter.Emote("exclaim");
            }
            else if (shownPlanEntry != null && ReferenceEquals(shownPlan, cur))
            {
                // MCP holds arriving within 1.5 s join the same card: refresh its lines.
                string first = shownPlanEntry.Text ?? "";
                int nl = first.IndexOf('\n');
                shownPlanEntry.Text = BrainPresenter.PlanText(cur, nl > 0 ? first.Substring(0, nl) : first);
            }
        }

        // Safety net for held MCP calls that belong to a running CLI wake (McpToolCalls normally decides this
        // up front from the same AgentTurn): during an autopilot cycle the player has already opted in to
        // changes, so its holds are accepted; during observation/random wakes changes are not allowed, so they
        // are declined. Only cards held for MCP calls bound to THIS turn count (never timing), so a card from
        // before the turn or a pact card is always left to the player. Chat turns are left to the player too.
        // (Only calls authenticated with the agent token of Rimling's own CLI are bound to the turn; external clients
        // use the normal token and are never bound, so their cards are always left to the player.)
        static bool AutoResolveForCliWake(PendingPlan plan, TurnJob job)
        {
            if (job == null || !job.IsCli || job.Kind == TurnKind.Chat) return false;
            var turn = job.AgentTurn;
            if (turn == null || plan.Turn == null || !ReferenceEquals(plan.Turn, turn)) return false;
            bool accept = job.Kind == TurnKind.Autopilot && !turn.Ended;
            string id = plan.Id;
            RimlingMainThread.Enqueue(() =>
            {
                var c = PlanBroker.Current;
                if (c != null && c.Id == id && c.Decision == null) PlanBroker.Resolve(accept && !turn.Ended);
            });
            return true;
        }

        // Changes made through MCP appear in the chat with an undo link. Changes made by the Brain's own
        // loop (callers Brain/Autopilot) are posted by the loop itself.
        public void OnActionLogChanged(TurnJob active)
        {
            var list = ActionLog.Entries;
            int maxId = lastSeenActionId;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e == null || e.Id <= lastSeenActionId) continue;
                if (e.Id > maxId) maxId = e.Id;
                if (e.Caller != ToolCaller.Mcp || !e.Ok) continue;
                var turn = active != null && active.IsCli ? active.AgentTurn : null;
                if (turn != null && e.TurnId != 0 && e.TurnId == turn.TurnId)
                {
                    var done = new ExecutedAction { Tool = e.Tool, Summary = e.Summary, Changes = new List<string>(e.Changes ?? new List<string>()), ActionLogId = e.Id };
                    lock (active.Actions) active.Actions.Add(done);
                    if (active.Kind == TurnKind.Autopilot) continue;   // summarised in one line at the end
                }
                string text = e.Changes != null && e.Changes.Count > 0 ? string.Join("\n", e.Changes.ToArray()) : (e.Summary ?? e.Tool);
                brain.Presenter.Entry("action", BrainText.StripEmoji(text), e.Tool, 0, e.Id);
            }
            lastSeenActionId = maxId;
        }
    }
}
