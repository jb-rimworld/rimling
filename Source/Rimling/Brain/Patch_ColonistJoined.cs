using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // A humanlike pawn switches to the player's faction -> ColonistJoined (severity 1).
    // Verified RW 1.6: public override void Pawn.SetFaction(Faction newFaction, Pawn recruiter = null).
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.SetFaction))]
    internal static class Patch_ColonistJoined
    {
        static void Prefix(Pawn __instance, out Faction __state)
        {
            __state = null;
            try { __state = __instance?.Faction; } catch { }
        }

        static void Postfix(Pawn __instance, Faction newFaction, Faction __state)
        {
            try
            {
                if (__instance == null || newFaction == null || !SignalRaiser.Playing) return;
                if (!newFaction.IsPlayer || (__state != null && __state.IsPlayer)) return;
                if (__instance.Dead || __instance.RaceProps == null || !__instance.RaceProps.Humanlike) return;
                if (__instance.Faction != newFaction) return;   // SetFaction refused the change
                string text = SignalRaiser.Name(__instance) + " joined the colony";
                SignalRaiser.Raise(SignalKind.ColonistJoined, 1, text, SignalRaiser.Target(__instance));
            }
            catch (Exception e) { BrainLog.Exception("joined signal", e); }
        }
    }
}
