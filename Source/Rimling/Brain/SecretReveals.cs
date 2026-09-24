using System;
using System.Collections.Generic;
using System.Text;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Reveals the sneaky personality's secret actions (ActionLog entries recorded as Hidden by secret_prank) once
    // their reveal time has come (1-3 in-game days later): the entry becomes visible (with undo), and Rimling
    // confesses with a smug bubble and a chat line. When secret actions are no longer allowed (personality, opt-in,
    // permission or "always ask" changed), everything still hidden is confessed right away. MAIN THREAD.
    internal sealed class SecretReveals
    {
        readonly BrainService brain;

        public SecretReveals(BrainService brain) { this.brain = brain; }

        public void Poll()
        {
            if (!ActionLog.AnyHidden) return;
            if (!brain.Store.InGame || brain.Busy) return;   // not over an answer the player is waiting for
            int now;
            try
            {
                if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting) return;
                now = Find.TickManager.TicksGame;
            }
            catch { return; }
            bool allowed = Personality.SecretPranksAllowed(RimlingMod.Settings);
            foreach (var e in ActionLog.HiddenEntries())
            {
                if (allowed && e.RevealAtTick > now) continue;
                Reveal(e);
                return;   // one confession at a time
            }
        }

        void Reveal(ActionEntry e)
        {
            if (!ActionLog.Reveal(e.Id)) return;
            var p = brain.Presenter;
            string what = e.Changes != null && e.Changes.Count > 0 ? string.Join("; ", e.Changes.ToArray()) : (e.Summary ?? e.Tool);
            what = BrainText.OneLine(BrainText.StripEmoji(what ?? ""), 200);
            string line = BrainText.CleanForDisplay(e.RevealLine ?? "");
            if (string.IsNullOrEmpty(line)) line = "Rimling.Brain.PrankReveal".Translate(what).Resolve();
            line = BrainText.OneLine(line, 300);
            p.Entry("assistant", line);
            string detail = e.Changes != null && e.Changes.Count > 0 ? string.Join("\n", e.Changes.ToArray()) : what;
            p.Entry("action", "Rimling.Brain.PrankRevealAction".Translate(BrainText.StripEmoji(detail)).Resolve(), e.Tool, 0, e.Id);
            brain.Store.AddTurn("assistant", line + BrainText.ActionsMarker + "Rimling.Brain.PrankRevealAction".Translate(what).Resolve() + "]");
            p.Say(line, true);
            p.React(CreatureMood.Proud, 3f);
            p.Emote("sparkle");
        }

        // For the model's [CONTEXT]: what it did in secret and has not confessed yet (it must never lie when asked).
        public static string ContextLine()
        {
            if (!ActionLog.AnyHidden) return null;
            var sb = new StringBuilder();
            int now = 0;
            try { now = Find.TickManager.TicksGame; } catch { }
            foreach (var e in ActionLog.HiddenEntries())
            {
                if (sb.Length > 0) sb.Append("; ");
                string what = e.Changes != null && e.Changes.Count > 0 ? string.Join(", ", e.Changes.ToArray()) : (e.Summary ?? e.Tool);
                sb.Append(BrainText.OneLine(what ?? "", 120));
                if (e.RevealAtTick > now) sb.Append(" (you confess it in about ").Append(BrainText.Inv((e.RevealAtTick - now) / 60000f, "0.#")).Append(" days)");
            }
            return "Your secret pranks the player does not know about yet: " + sb +
                   ". Keep them secret unless the player asks you directly - never lie to a direct question.";
        }
    }
}
