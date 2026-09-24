using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // A humanlike pawn switches to the player's faction -> ColonistJoined (severity 1). Enslaving a prisoner also
    // moves the pawn into the player's faction (Pawn_GuestTracker.SetGuestStatus(host, Slave) calls SetFaction before
    // it sets the slave status), which is not "joining the colony": those calls are skipped.
    // Verified RW 1.6: public override void Pawn.SetFaction(Faction newFaction, Pawn recruiter = null);
    // public void Pawn_GuestTracker.SetGuestStatus(Faction newHost, GuestStatus guestStatus = GuestStatus.Guest).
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
                if (Patch_EnslaveGuard.Enslaving > 0 || __instance.IsSlave) return;   // enslaved, not recruited
                if (!newFaction.IsPlayer || (__state != null && __state.IsPlayer)) return;
                if (__instance.Dead || __instance.RaceProps == null || !__instance.RaceProps.Humanlike) return;
                if (__instance.Faction != newFaction) return;   // SetFaction refused the change
                string text = SignalRaiser.Name(__instance) + " joined the colony";
                SignalRaiser.Raise(SignalKind.ColonistJoined, 1, text, SignalRaiser.Target(__instance));
            }
            catch (Exception e) { BrainLog.Exception("joined signal", e); }
        }
    }

    // Marks the time a pawn is being made a slave (on this thread), so the SetFaction inside it is not reported as
    // a colonist joining.
    [HarmonyPatch(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetGuestStatus))]
    internal static class Patch_EnslaveGuard
    {
        [ThreadStatic] static int enslaving;
        public static int Enslaving => enslaving;

        static void Prefix(GuestStatus guestStatus, out bool __state)
        {
            __state = guestStatus == GuestStatus.Slave;
            if (__state) enslaving++;
        }

        static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state && enslaving > 0) enslaving--;
            return __exception;
        }
    }
}
