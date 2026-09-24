using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Common base of the creature's windows (body, speech bubble, choice bubble): layer Super, no chrome,
    // never focused, never pausing, rect copied from the controller every frame.
    //
    // Input with pages/dialogs open (verified in the 1.6 decompile):
    //  - WindowStack.InsertAtCorrectPositionInList puts a Super window after every Dialog/Page window, so
    //    GetsInput(ours) finds our window before any window with absorbInputAroundWindow (Page sets it) and
    //    Notify_ClickedInsideWindow does not swallow our clicks; Mouse.IsOver is not blocked either.
    //  - UpdateInternalWindowsOrder brings the windows to the front in list order, so ours are on top (the
    //    same way Super-layer tooltips stay above a focused dialog). focusWhenOpened = false keeps the
    //    keyboard focus in the dialog (typing a colony name keeps working).
    //  - WindowStack.HandleEventsHighPriority uses up MouseDown while an absorbing window is open, but it runs
    //    in the root OnGUI after Unity has delivered the event to the windows (that is how the page's own
    //    buttons still work).
    // Other modules and UiOccupancy/ModalOverlaps recognise all our windows through this type.
    public abstract class Window_RimlingOverlay : Window
    {
        protected readonly CreatureController owner;

        protected Window_RimlingOverlay(CreatureController owner)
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

        // The rect this window should have right now (UI space).
        protected abstract Rect TargetRect { get; }

        protected override float Margin => 0f;

        public override Vector2 InitialSize => TargetRect.size;

        protected override void SetInitialSizeAndPosition() { windowRect = TargetRect; }

        public override void Notify_ResolutionChanged() { windowRect = TargetRect; }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            windowRect = TargetRect;
        }
    }
}
