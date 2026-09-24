using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // Colonist downed -> ColonistDowned (severity 2). Anesthesia (surgery) is not news.
    // Verified RW 1.6: private void Pawn_HealthTracker.MakeDowned(DamageInfo? dinfo, Hediff hediff); field "pawn".
    [HarmonyPatch(typeof(Pawn_HealthTracker), "MakeDowned")]
    internal static class Patch_ColonistDowned
    {
        static void Prefix(Pawn_HealthTracker __instance, out bool __state)
        {
            __state = false;
            try { __state = __instance != null && __instance.Downed; }
            catch { __state = true; }
        }

        static void Postfix(Pawn_HealthTracker __instance, Pawn ___pawn, Hediff hediff, bool __state)
        {
            try
            {
                if (__state || ___pawn == null || !SignalRaiser.Playing) return;
                if (!__instance.Downed || ___pawn.Dead || !___pawn.IsColonist) return;
                if (hediff != null && hediff.def == HediffDefOf.Anesthetic) return;
                string why = null;
                try { why = hediff?.def?.label; } catch { }
                string text = SignalRaiser.Name(___pawn) + " (colonist) is downed" + (string.IsNullOrEmpty(why) ? "" : " (" + why + ")");
                SignalRaiser.Raise(SignalKind.ColonistDowned, 2, text, SignalRaiser.Target(___pawn));
            }
            catch (Exception e) { BrainLog.Exception("downed signal", e); }
        }
    }
}
