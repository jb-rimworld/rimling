using UnityEngine;

namespace Rimling.Creature
{
    public enum MotionState { Idle, Walking, Hopping, Poofing, Dragged, Docked }

    // Size/shape of the current skin at the current settings, in UI pixels.
    // "Feet" is the anchor of the creature: horizontal centre of the canvas, on the ground line.
    public struct BodyMetrics
    {
        public float S;          // drawn canvas size (square)
        public Rect BodyN;       // opaque body bounds, normalized in the canvas (top-left origin)
        public float FootN;      // normalized y of the feet line in the canvas

        public float BodyWidth => BodyN.width * S;
        public float BodyHeight => BodyN.height * S;

        public Rect CanvasAt(Vector2 feet) => new Rect(feet.x - S * 0.5f, feet.y - FootN * S, S, S);

        public Rect BodyAt(Vector2 feet)
            => new Rect(feet.x - S * 0.5f + BodyN.x * S, feet.y - FootN * S + BodyN.y * S, BodyN.width * S, BodyN.height * S);

        public float FeetXForBodyLeft(float left) => left + S * 0.5f - BodyN.x * S;
        public float FeetXForBodyRight(float right) => right + S * 0.5f - BodyN.xMax * S;
        public float FeetYForBodyTop(float top) => top + (FootN - BodyN.y) * S;

        public bool SameAs(BodyMetrics o)
            => Mathf.Abs(S - o.S) < 0.01f && BodyN == o.BodyN && Mathf.Abs(FootN - o.FootN) < 0.0001f;
    }

    // Everything the animator needs for one repaint.
    public struct AnimInput
    {
        public Vector2 Feet;        // ground feet position incl. motion air (UI space)
        public float Air;           // lift caused by movement (hops, dragging)
        public float S;
        public bool Moving;         // walking (step cycle + side view)
        public bool Hopping;        // mid-hop (side view, no step cycle)
        public float WalkDistance;
        public int WalkFrames;      // frames of the skin's side walk cycle (0 = none: single side sprite + bob)
        public int Facing;          // +1 right, -1 left
        public bool Floats;
        public float HopHeight;
        public bool GlowTalk;       // talkStyle == glow
        public bool Sleeping, Dragged, Docked;
        public bool Shake;
        public float ShakeAmp;
        public bool Droop;
        public float TiltTarget;
        public bool Talking;
        public float TalkLevel;     // voice level 0..1, or < 0 when unknown
        public float Alpha;
        public float ScaleMul;
    }

    // Result of one animation step.
    public struct CreaturePose
    {
        public Vector2 Feet;        // posed feet (UI space)
        public Vector2 Offset;      // Feet minus the input feet
        public float Lift;          // animation lift above the input feet
        public float ScaleX, ScaleY;
        public float Tilt;          // degrees, clockwise
        public float Alpha;
        public bool Side, Flip, EyesClosed;
        public int WalkFrame;       // >= 0: draw this side walk frame instead of the side sprite (no blink overlay)
        public float TalkAlpha;     // talk overlay opacity (mouth open or eye glow)
        public float ShadowScale;
        public float GlowPulse;
    }

    internal static class RectUtil
    {
        public static Rect Union(Rect a, Rect b)
        {
            if (a.width <= 0f || a.height <= 0f) return b;
            if (b.width <= 0f || b.height <= 0f) return a;
            return Rect.MinMaxRect(Mathf.Min(a.xMin, b.xMin), Mathf.Min(a.yMin, b.yMin), Mathf.Max(a.xMax, b.xMax), Mathf.Max(a.yMax, b.yMax));
        }

        public static float IntersectionArea(Rect a, Rect b)
        {
            float w = Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.xMin, b.xMin);
            if (w <= 0f) return 0f;
            float h = Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.yMin, b.yMin);
            return h <= 0f ? 0f : w * h;
        }

        public static Rect ClipToScreen(Rect r, float sw, float sh)
            => Rect.MinMaxRect(Mathf.Max(0f, r.xMin), Mathf.Max(0f, r.yMin), Mathf.Min(sw, r.xMax), Mathf.Min(sh, r.yMax));

        public static bool Inside(Rect r, float sw, float sh) => r.xMin >= 0f && r.yMin >= 0f && r.xMax <= sw && r.yMax <= sh;

        // Shifts r so it lies within the screen (with margin); keeps its size.
        public static Rect ClampIntoScreen(Rect r, float sw, float sh, float margin)
        {
            if (r.xMax > sw - margin) r.x = sw - margin - r.width;
            if (r.xMin < margin) r.x = margin;
            if (r.yMax > sh - margin) r.y = sh - margin - r.height;
            if (r.yMin < margin) r.y = margin;
            return r;
        }

        public static float DistanceToRect(Vector2 p, Rect r)
        {
            float dx = Mathf.Max(r.xMin - p.x, 0f, p.x - r.xMax);
            float dy = Mathf.Max(r.yMin - p.y, 0f, p.y - r.yMax);
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        public static Rect Expanded(Rect r, float m) => new Rect(r.x - m, r.y - m, r.width + 2f * m, r.height + 2f * m);
    }
}
