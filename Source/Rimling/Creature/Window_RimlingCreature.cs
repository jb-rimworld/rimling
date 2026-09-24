using System;
using UnityEngine;

namespace Rimling.Creature
{
    // The creature's own window (layer Super, invisible chrome). Its rect is kept TIGHT around the body
    // (+ shadow, emotes and the STOP chip while shown) and follows the creature every frame.
    //
    // Why tight: verified in the 1.6 decompile, Window.InnerWindowOnGUI calls Event.current.Use() for
    // every MouseDown inside windowRect of a non-draggable window, and WindowStack.MouseObscuredNow /
    // GetWindowAt make everything under windowRect lose hover. A generous rect would therefore eat
    // clicks and hovers on the map/HUD around the creature. The speech bubble and the choice bubble live
    // in their own, equally tight windows (Window_RimlingBubble, Window_RimlingChoice) that exist only
    // while they are shown. Placement (SpotFinder) reserves the worst-case extent of this rect
    // (CreatureFootprint), so a resting creature never covers interactive UI with any part of it.
    public class Window_RimlingCreature : Window_RimlingOverlay
    {
        public Window_RimlingCreature(CreatureController owner) : base(owner) { }

        protected override Rect TargetRect => owner.BodyWindowRect;

        public override void DoWindowContents(Rect inRect)
        {
            try { owner.OnBodyWindowGUI(windowRect); }
            catch (Exception e) { CreatureLog.Error("body window", e); }
        }
    }
}
