using System;
using HarmonyLib;
using Rimling.Core;
using Verse;
using Verse.AI;

namespace Rimling.Brain
{
    // Colonist starts a mental state -> MentalBreak (severity 2).
    // Verified RW 1.6: public bool MentalStateHandler.TryStartMentalState(MentalStateDef stateDef, string reason = null,
    // bool forced = false, bool forceWake = false, bool causedByMood = false, Pawn otherPawn = null,
    // bool transitionSilently = false, bool causedByDamage = false, bool causedByPsycast = false); field "pawn".
    [HarmonyPatch(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState))]
    internal static class Patch_MentalBreak
    {
        static void Postfix(bool __result, Pawn ___pawn, MentalStateDef stateDef)
        {
            try
            {
                if (!__result || ___pawn == null || stateDef == null || !SignalRaiser.Playing) return;
                if (!___pawn.IsColonist || ___pawn.Dead) return;
                string state = null;
                try { state = stateDef.label; } catch { }
                string text = SignalRaiser.Name(___pawn) + " (colonist) is having a mental break" + (string.IsNullOrEmpty(state) ? "" : ": " + state);
                SignalRaiser.Raise(SignalKind.MentalBreak, 2, text, SignalRaiser.Target(___pawn));
            }
            catch (Exception e) { BrainLog.Exception("mental break signal", e); }
        }
    }
}
