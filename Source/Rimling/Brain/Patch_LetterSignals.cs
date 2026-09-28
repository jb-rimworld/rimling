using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Rimling.Brain
{
    // Every letter that actually reaches the letter stack becomes a game signal.
    // Verified RW 1.6: LetterStack.ReceiveLetter(Letter let, string debugInfo = null, int delayTicks = 0, bool playSound = true).
    // The label/text overloads end up here too; delayed letters come back through this overload with delayTicks 0.
#if RW15_OR_NEWER
    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), new Type[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) })]
#else
    // 1.4: ReceiveLetter(Letter let, string debugInfo = null), no delayed letters.
    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), new Type[] { typeof(Letter), typeof(string) })]
#endif
    internal static class Patch_LetterSignals
    {
        static void Prefix(out TimeSpeed __state) => __state = Find.TickManager?.CurTimeSpeed ?? TimeSpeed.Paused;
#if RW15_OR_NEWER
        static void Postfix(LetterStack __instance, Letter let, int delayTicks, TimeSpeed __state)
#else
        static void Postfix(LetterStack __instance, Letter let, TimeSpeed __state)
#endif
        {
#if !RW15_OR_NEWER
            const int delayTicks = 0;
#endif
            try
            {
                if (let == null || let.def == null || delayTicks > 0 || !SignalRaiser.Playing) return;
                if (!let.CanShowInLetterStack) return;
                // Letter filter mods suppress letters with a prefix (postfixes still run) or remove them right away:
                // only letters that really reached the stack count.
                var shown = __instance?.LettersListForReading;
                if (shown == null || !shown.Contains(let)) return;
                var def = let.def;
                SignalKind kind = SignalKind.LetterReceived;
                int severity = 1;
                if (def == LetterDefOf.ThreatBig) { kind = SignalKind.ThreatArrived; severity = 3; }
                else if (def == LetterDefOf.ThreatSmall) { kind = SignalKind.ThreatArrived; severity = 2; }
                else if (def == LetterDefOf.NegativeEvent) severity = 2;
                else if (def == LetterDefOf.Death)
                {
                    if (SignalRaiser.DeathJustSignalled) return;   // the PawnDied signal already covered it
                    severity = 3;
                }
                else if (def == LetterDefOf.PositiveEvent || def == LetterDefOf.NeutralEvent) severity = 1;

                var tm = Find.TickManager;
                if (kind == SignalKind.ThreatArrived && tm != null && __state != TimeSpeed.Paused && tm.CurTimeSpeed == TimeSpeed.Paused)
                {
                    AutopilotState.NoteEventPause();
                    AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Paused, "game_event");
                }

                string label = SignalRaiser.Clean(let.Label, 160);
                if (string.IsNullOrEmpty(label)) label = def.label ?? "letter";
                string text = (kind == SignalKind.ThreatArrived ? "Threat letter: " : "Letter: ") + label;
                GlobalTargetInfo target = GlobalTargetInfo.Invalid;
                try { if (let.lookTargets != null && let.lookTargets.IsValid) target = let.lookTargets.PrimaryTarget; } catch { }
                SignalRaiser.Raise(kind, severity, text, target);
            }
            catch (Exception e) { BrainLog.Exception("letter signal", e); }
        }
    }
}
