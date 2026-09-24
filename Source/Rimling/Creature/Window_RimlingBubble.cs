using System;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Lightweight Super-layer window holding only the speech bubble (rect = bubble + tail). It is added
    // while a bubble is visible and removed afterwards, so it never blocks clicks when idle.
    public class Window_RimlingBubble : Window
    {
        readonly CreatureController owner;

        public Window_RimlingBubble(CreatureController owner)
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

        public override Vector2 InitialSize => owner.BubbleWindowRect.size;

        protected override void SetInitialSizeAndPosition() { windowRect = owner.BubbleWindowRect; }

        public override void Notify_ResolutionChanged() { windowRect = owner.BubbleWindowRect; }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            windowRect = owner.BubbleWindowRect;
        }

        public override void DoWindowContents(Rect inRect)
        {
            try { owner.OnBubbleWindowGUI(windowRect); }
            catch (Exception e) { CreatureLog.Error("bubble window", e); }
        }
    }
}
