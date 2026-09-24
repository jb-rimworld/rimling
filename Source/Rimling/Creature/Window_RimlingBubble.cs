using System;
using UnityEngine;

namespace Rimling.Creature
{
    // Lightweight Super-layer window holding only the speech bubble (rect = bubble + tail). It is added
    // while a bubble is visible and removed afterwards, so it never blocks clicks when idle.
    public class Window_RimlingBubble : Window_RimlingOverlay
    {
        public Window_RimlingBubble(CreatureController owner) : base(owner) { }

        protected override Rect TargetRect => owner.BubbleWindowRect;

        public override void DoWindowContents(Rect inRect)
        {
            try { owner.OnBubbleWindowGUI(windowRect); }
            catch (Exception e) { CreatureLog.Error("bubble window", e); }
        }
    }

    // Super-layer window holding the choice bubble (pending plan or offer, with buttons). It stays on top of
    // pages and dialogs, so the player can always answer at the creature, even when the chat is covered.
    public class Window_RimlingChoice : Window_RimlingOverlay
    {
        public Window_RimlingChoice(CreatureController owner) : base(owner) { }

        protected override Rect TargetRect => owner.ChoiceWindowRect;

        public override void DoWindowContents(Rect inRect)
        {
            try { owner.OnChoiceWindowGUI(windowRect); }
            catch (Exception e) { CreatureLog.Error("choice window", e); }
        }
    }
}
