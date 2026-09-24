using UnityEngine;

namespace Rimling.Creature
{
    // Worst-case resting extent of the creature window around the feet (UI px, all values >= 0),
    // plus the STOP chip size (zero while the chip is hidden).
    public struct FootprintExtent
    {
        public float Left, Right, Up, Down;
        public Vector2 Chip;

        public bool SameAs(FootprintExtent o)
            => Mathf.Abs(Left - o.Left) < 0.01f && Mathf.Abs(Right - o.Right) < 0.01f && Mathf.Abs(Up - o.Up) < 0.01f
               && Mathf.Abs(Down - o.Down) < 0.01f && Mathf.Abs(Chip.x - o.Chip.x) < 0.01f && Mathf.Abs(Chip.y - o.Chip.y) < 0.01f;
    }

    // Geometry of everything the creature window draws around the body: pose margin (breathing,
    // squash & stretch, pop-in, tilt, glow), ground shadow, listening ring, emote/indicator area above
    // the head and the autopilot STOP chip.
    //
    // Why it matters: a non-draggable Verse.Window consumes EVERY MouseDown inside its whole windowRect
    // (Window.InnerWindowOnGUI: `else if (Event.current.type == EventType.MouseDown) Event.current.Use();`),
    // no matter what is drawn there. The live window rect (CreatureController.ComputeRects) is built from
    // these helpers, and SpotFinder tests the worst-case resting extent (Extent/At) - so a spot only counts
    // as free when the whole click-absorbing window clears hard UI, not just the body.
    // MAIN THREAD, allocation-free.
    public static class CreatureFootprint
    {
        public const float ScaleAllowance = 1.15f;  // max. pose scale at rest (breathing x pop-in x squash)
        public const float RingPulse = 0.12f;       // listening ring breathes +-12 %
        public const float EmoteHeadroom = 22f;     // above the icon row: drift-up (10), pop overshoot, zzz rise (18), exclaim bounce (6)
        public const float ChipGap = 4f;
        public const float RestScaleY = 1.04f;      // deepest breath while resting (sleep breathing is 3.5 %)

        // Margin around the body for breathing, squash & stretch, tilt and glow.
        public static float PoseMargin(float S, float scaleMax) => 0.07f * S * scaleMax + 4f;

        // Only a small margin below the feet, so the window never reaches over the bar the creature stands on.
        public static float BelowMargin(float S, float scaleMax) => Mathf.Min(PoseMargin(S, scaleMax), 6f);

        // Ground shadow; scale < 1 while in the air.
        public static Rect ShadowRect(BodyMetrics m, Vector2 groundFeet, float scale)
        {
            float w = m.BodyWidth * 0.8f * scale, h = Mathf.Max(8f, 0.14f * m.S) * scale;
            return new Rect(groundFeet.x - w * 0.5f, groundFeet.y - h * 0.55f, w, h);
        }

        // Flat listening ring on the ground around the feet; wave -1..1 drives the pulse.
        public static Rect RingRect(BodyMetrics m, Vector2 groundFeet, float wave)
        {
            float k = 1f + RingPulse * Mathf.Clamp(wave, -1f, 1f);
            float w = m.BodyWidth * 1.08f * k, h = Mathf.Max(10f, 0.15f * m.S) * k;
            return new Rect(groundFeet.x - w * 0.5f, groundFeet.y - h * 0.5f, w, h);
        }

        // Bottom-centre point above the head where emotes/indicators sit; the canvas is scaled around
        // the feet (same formula as CreatureRenderer.EmoteAnchor).
        public static Vector2 EmoteAnchorAt(BodyMetrics m, Vector2 anchorN, Vector2 feet, float scaleX, float scaleY)
            => new Vector2(feet.x + (anchorN.x - 0.5f) * m.S * scaleX, feet.y - (m.FootN - anchorN.y) * m.S * scaleY - 2f);

        // Screen area used by emote icons and looping indicators (same geometry as CreatureRenderer /
        // EmoteSet drawing). slotTaken: a looping indicator occupies the anchor, emotes shift right.
        public static Rect EmoteArea(BodyMetrics m, Vector2 anchorN, Vector2 feet, float scaleX, float scaleY,
                                     int emoteCount, bool slotTaken, bool sleeping)
        {
            float E = CreatureRenderer.EmoteSize(m);
            Vector2 anchor = EmoteAnchorAt(m, anchorN, feet, scaleX, scaleY);
            float xMin = anchor.x - E * 0.65f, xMax = anchor.x + E * 0.65f;
            if (emoteCount > 0)
            {
                float off = slotTaken ? E : 0f;
                float half = (emoteCount - 1) * 0.5f * E * 0.95f + E * 0.6f;
                xMin = Mathf.Min(xMin, anchor.x + off - half);
                xMax = Mathf.Max(xMax, anchor.x + off + half);
            }
            if (sleeping) xMax = Mathf.Max(xMax, anchor.x + m.S * 0.22f + E * 0.55f);
            return Rect.MinMaxRect(xMin, anchor.y - E * 1.2f - EmoteHeadroom, xMax, anchor.y + 4f);
        }

        // STOP chip beside the body: right of it, or left when it would leave the screen.
        public static Rect ChipRect(Rect body, Vector2 chip, float sw)
        {
            float cx = body.xMax + ChipGap;
            if (cx + chip.x > sw - ChipGap) cx = body.xMin - ChipGap - chip.x;
            return new Rect(cx, body.center.y - chip.y * 0.5f, chip.x, chip.y);
        }

        // Worst-case resting extent: every indicator that can appear without the creature moving
        // (zzz, gear, plan exclaim, a full row of emotes, listening ring, float hover, scared shake)
        // is reserved up front, so it never has to move just because an icon popped up.
        public static FootprintExtent Extent(BodyMetrics m, Vector2 anchorN, bool floats, Vector2 chip)
        {
            float S = m.S, k = S / 110f;
            Vector2 feet = Vector2.zero;
            Rect body = m.BodyAt(feet);
            float margin = PoseMargin(S, ScaleAllowance);
            float wobble = 3f * k;                         // scared shake / fluff shake
            float lift = floats ? 10f * k : 0f;            // resting hover of floating skins
            Rect r = Rect.MinMaxRect(body.xMin - margin - wobble, body.yMin - margin - lift,
                                     body.xMax + margin + wobble, body.yMax + BelowMargin(S, ScaleAllowance));
            r = RectUtil.Union(r, ShadowRect(m, feet, 1f));
            r = RectUtil.Union(r, RingRect(m, feet, 1f));
            Rect a = RectUtil.Union(EmoteArea(m, anchorN, feet, 1f, RestScaleY, EmoteSet.MaxActive, true, true),
                                    EmoteArea(m, anchorN, feet, 1f, RestScaleY, EmoteSet.MaxActive, false, true));
            a = Rect.MinMaxRect(a.xMin - wobble, a.yMin - lift, a.xMax + wobble, a.yMax);
            r = RectUtil.Union(r, a);
            return new FootprintExtent
            {
                Left = Mathf.Max(0f, -r.xMin),
                Right = Mathf.Max(0f, r.xMax),
                Up = Mathf.Max(0f, -r.yMin),
                Down = Mathf.Max(0f, r.yMax),
                Chip = chip
            };
        }

        // The resting window footprint at these feet (screen UI px), chip included when shown.
        public static Rect At(in FootprintExtent e, BodyMetrics m, Vector2 feet, float sw)
        {
            Rect r = Rect.MinMaxRect(feet.x - e.Left, feet.y - e.Up, feet.x + e.Right, feet.y + e.Down);
            if (e.Chip.x > 0f && e.Chip.y > 0f) r = RectUtil.Union(r, ChipRect(m.BodyAt(feet), e.Chip, sw));
            return r;
        }
    }
}
