using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace Rimling.Tools.Vision
{
    // take_screenshot with hide_rimling: Rimling's own windows (creature, speech bubble, chat, dialogs; every Window
    // type in a Rimling.* namespace) are not drawn for the one or two frames of a capture. Costs one int compare per
    // window draw otherwise. Rimling windows do not override WindowOnGUI (checked), so the base method covers them.
    [HarmonyPatch(typeof(Window), nameof(Window.WindowOnGUI))]
    public static class VisionHideWindowPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Window __instance) => !ScreenCapturer.ShouldHide(__instance);
    }

    // WindowStackOnGUI draws window shadows itself (before WindowOnGUI): switch them off for hidden windows.
    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.WindowStackOnGUI))]
    public static class VisionHideShadowPatch
    {
        [HarmonyPrefix]
        public static void Prefix(WindowStack __instance, out List<Window> __state)
        {
            __state = null;
            if (!ScreenCapturer.HidingNow) return;
            foreach (var w in __instance.Windows)
            {
                if (w == null || !w.drawShadow || !ScreenCapturer.IsRimlingWindow(w)) continue;
                if (__state == null) __state = new List<Window>();
                __state.Add(w);
                w.drawShadow = false;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(List<Window> __state)
        {
            if (__state == null) return;
            foreach (var w in __state) if (w != null) w.drawShadow = true;
        }
    }
}
