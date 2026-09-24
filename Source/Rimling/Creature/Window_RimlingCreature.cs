using System;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // The creature's own window (layer Super, invisible chrome). Its rect is kept TIGHT around the body
    // (+ shadow, emotes and the STOP chip while shown) and follows the creature every frame.
    //
    // Why tight: verified in the 1.6 decompile, Window.InnerWindowOnGUI calls Event.current.Use() for
    // every MouseDown inside windowRect of a non-draggable window, and WindowStack.MouseObscuredNow /
    // GetWindowAt make everything under windowRect lose hover. A generous rect would therefore eat
    // clicks and hovers on the map/HUD around the creature. The speech bubble lives in a second,
    // equally tight window (Window_RimlingBubble) that exists only while a bubble is shown.
    // Placement (SpotFinder) reserves the worst-case extent of this rect (CreatureFootprint), so a
    // resting creature never covers interactive UI with any part of it - indicators included.
    public class Window_RimlingCreature : Window
    {
        readonly CreatureController owner;

        public Window_RimlingCreature(CreatureController owner)
        {
            this.owner = owner;
            layer = WindowLayer.Super;
            doWindowBackground = false;
            drawShadow = false;
            closeOnClickedOutside = false;
            closeOnAccept = false;
            closeOnCancel = false;
            focusWhenOpened = false;
            preventCameraMotion = false;
            absorbInputAroundWindow = false;
            doCloseX = false;
            doCloseButton = false;
            draggable = false;
            resizeable = false;
            forcePause = false;
            preventSave = false;
            drawInScreenshotMode = false;
            soundAppear = null;
            soundClose = null;
            soundAmbient = null;
        }

        protected override float Margin => 0f;

        public override Vector2 InitialSize => owner.BodyWindowRect.size;

        protected override void SetInitialSizeAndPosition() { windowRect = owner.BodyWindowRect; }

        public override void Notify_ResolutionChanged() { windowRect = owner.BodyWindowRect; }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            windowRect = owner.BodyWindowRect;
        }

        public override void DoWindowContents(Rect inRect)
        {
            try { owner.OnBodyWindowGUI(windowRect); }
            catch (Exception e) { CreatureLog.Error("body window", e); }
        }
    }
}
