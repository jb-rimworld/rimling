using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld.Planet;
using Verse;

namespace Rimling.Brain
{
    // Research project finished -> ResearchDone (severity 1). Scenario start research happens before
    // ProgramState.Playing and is skipped.
    // Verified RW 1.6: public void ResearchManager.FinishProject(ResearchProjectDef proj, bool doCompletionDialog = false,
    // Pawn researcher = null, bool doCompletionLetter = true).
    [HarmonyPatch(typeof(RimWorld.ResearchManager), nameof(RimWorld.ResearchManager.FinishProject))]
    internal static class Patch_ResearchDone
    {
        static void Postfix(ResearchProjectDef proj)
        {
            try
            {
                if (proj == null || !SignalRaiser.Playing) return;
                string label = SignalRaiser.Clean(proj.LabelCap, 100);
                if (string.IsNullOrEmpty(label)) label = proj.defName;
                SignalRaiser.Raise(SignalKind.ResearchDone, 1, "Research finished: " + label, GlobalTargetInfo.Invalid);
            }
            catch (Exception e) { BrainLog.Exception("research signal", e); }
        }
    }
}
