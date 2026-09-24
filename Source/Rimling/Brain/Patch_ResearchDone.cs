using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld.Planet;
using Verse;

namespace Rimling.Brain
{
    // Research project finished -> ResearchDone (severity 1). Research finished while a new game is still being set
    // up (scenario start research, faction/meme starting research: Game.InitNewGame runs them after FinalizeInit has
    // already set ProgramState.Playing, before StartedNewGame) is skipped via SignalRaiser.GameReady.
    // Verified RW 1.6: public void ResearchManager.FinishProject(ResearchProjectDef proj, bool doCompletionDialog = false,
    // Pawn researcher = null, bool doCompletionLetter = true).
    [HarmonyPatch(typeof(RimWorld.ResearchManager), nameof(RimWorld.ResearchManager.FinishProject))]
    internal static class Patch_ResearchDone
    {
        static void Postfix(ResearchProjectDef proj)
        {
            try
            {
                if (proj == null || !SignalRaiser.Playing || !SignalRaiser.GameReady) return;
                string label = SignalRaiser.Clean(proj.LabelCap, 100);
                if (string.IsNullOrEmpty(label)) label = proj.defName;
                SignalRaiser.Raise(SignalKind.ResearchDone, 1, "Research finished: " + label, GlobalTargetInfo.Invalid);
            }
            catch (Exception e) { BrainLog.Exception("research signal", e); }
        }
    }
}
