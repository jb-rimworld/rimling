using System;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Voice
{
    // Tells the player something short: via the creature's speech bubble when it is visible, otherwise as a
    // RimWorld message (works in the main menu too – UIRoot draws messages in both scenes). MAIN THREAD.
    public static class VoiceFeedback
    {
        public static void Notify(string text, string emote = null, bool problem = true)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                var c = RimlingServices.Creature;
                if (c != null && c.Visible)
                {
                    c.ShowBubble(text);
                    if (!string.IsNullOrEmpty(emote)) c.Emote(emote);
                    return;
                }
                var type = problem ? MessageTypeDefOf.RejectInput : MessageTypeDefOf.SilentInput;
                if (type != null) Messages.Message(text, type, false);
            }
            catch (Exception e) { VoiceLog.Exception("notify", "showing voice hint", e); }
        }

        public static void SetActivity(CreatureActivity activity)
        {
            try { RimlingServices.Creature?.SetActivity(activity); }
            catch (Exception e) { VoiceLog.Exception("creature-activity", "SetActivity", e); }
        }
    }
}
