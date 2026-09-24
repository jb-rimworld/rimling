using System;
using HarmonyLib;
using Rimling.Core;
using Verse;

namespace Rimling.Tools.Editors
{
    // After a programmatic edit, a focused IMGUI text field (pawn name, ideoligion name, scenario title)
    // could keep showing and re-applying its old text. Verse.UI.UnfocusCurrentControl must run inside OnGUI, so
    // editor tools set Pending and this prefix on the main-menu/setup UI root performs it once.
    [HarmonyPatch(typeof(UIRoot_Entry), nameof(UIRoot_Entry.UIRootOnGUI))]
    internal static class EditorUnfocusPatch
    {
        internal static volatile bool Pending;

        static void Prefix()
        {
            if (!Pending) return;
            Pending = false;
            try { Verse.UI.UnfocusCurrentControl(); }   // fully qualified: the Rimling.UI namespace shadows Verse.UI
            catch (Exception e) { RLog.Debug("Editors unfocus: " + e.Message); }
        }
    }
}
