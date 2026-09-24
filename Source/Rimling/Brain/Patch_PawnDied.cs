using System;
using HarmonyLib;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Colonist death -> PawnDied (severity 3).
    // Verified RW 1.6: public override void Pawn.Kill(DamageInfo? dinfo, Hediff exactCulprit = null).
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Kill))]
    internal static class Patch_PawnDied
    {
        static void Prefix(Pawn __instance, out bool __state)
        {
            __state = false;
            try { __state = __instance != null && !__instance.Dead && __instance.IsColonist && SignalRaiser.Playing; }
            catch { __state = false; }
        }

        static void Postfix(Pawn __instance, DamageInfo? dinfo, bool __state)
        {
            if (!__state) return;
            try
            {
                if (!__instance.Dead) return;
                string cause = null;
                try { cause = dinfo?.Def?.label; } catch { }
                string text = SignalRaiser.Name(__instance) + " (colonist) died" + (string.IsNullOrEmpty(cause) ? "" : " (" + cause + ")");
                Thing where = (Thing)__instance.Corpse ?? __instance;
                SignalRaiser.Raise(SignalKind.PawnDied, 3, text, SignalRaiser.Target(where));
            }
            catch (Exception e) { BrainLog.Exception("death signal", e); }
        }
    }
}
