using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld.Planet;
using Verse;

namespace Rimling.Brain
{
    // New colony founded -> NewGameStarted (severity 0). Runs on the long-event thread during
    // Game.InitNewGame (after FinalizeInit set ProgramState.Playing); SignalRaiser marshals to the
    // main thread. Also marks the game so the pre-game chat moves into the new colony.
    // Verified RW 1.6: public static void GameComponentUtility.StartedNewGame().
    [HarmonyPatch(typeof(GameComponentUtility), nameof(GameComponentUtility.StartedNewGame))]
    internal static class Patch_NewGameSignal
    {
        static void Postfix()
        {
            try
            {
                ConversationStore.NewGameMarker = Current.Game;
                SignalRaiser.MarkGameReady();
                SignalRaiser.Raise(SignalKind.NewGameStarted, 0, "A new colony was founded", GlobalTargetInfo.Invalid);
            }
            catch (Exception e) { BrainLog.Exception("new game signal", e); }
        }
    }

    // Save loaded -> GameLoaded (severity 0). Verified RW 1.6: public static void GameComponentUtility.LoadedGame().
    [HarmonyPatch(typeof(GameComponentUtility), nameof(GameComponentUtility.LoadedGame))]
    internal static class Patch_LoadedGameSignal
    {
        static void Postfix()
        {
            try
            {
                SignalRaiser.MarkGameReady();
                SignalRaiser.Raise(SignalKind.GameLoaded, 0, "A saved game was loaded", GlobalTargetInfo.Invalid);
            }
            catch (Exception e) { BrainLog.Exception("loaded game signal", e); }
        }
    }
}
