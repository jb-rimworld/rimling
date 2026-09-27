using HarmonyLib;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // Observe actual mouse/keyboard time-control changes, not automatic pause calls from letters or our scheduler.
    [HarmonyPatch(typeof(TimeControls), nameof(TimeControls.DoTimeControlsGUI))]
    static class Patch_AutopilotPlayerTime
    {
        static void Prefix(out TimeSpeed __state) => __state = Find.TickManager?.CurTimeSpeed ?? TimeSpeed.Paused;
        static void Postfix(TimeSpeed __state)
        {
            var tm = Find.TickManager;
            if (tm != null && tm.CurTimeSpeed != __state) AutopilotState.PlayerTimeChanged(tm.Paused);
        }
    }
}
