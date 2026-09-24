using System.Collections.Generic;
using UnityEngine;

namespace Rimling.Creature
{
    // Free places for the creature. Candidates lie on a band just above the bottom HUD bar and on
    // columns along the left/right screen edges (corners included). The screen centre is strongly
    // penalized. Rebuilt whenever UiOccupancy recomputes (<= 4x/s); queries are allocation-free.
    // "Free" is tested with the creature window's whole worst-case footprint (body + pose margin,
    // shadow, listening ring, emote/indicator area, STOP chip - see CreatureFootprint), because the
    // window swallows every click inside its rect, not only clicks on the body.
    public sealed class SpotFinder
    {
        enum Zone : byte { Bottom, Left, Right }

        struct Spot
        {
            public Vector2 Feet;
            public float Score;     // lower is better
            public Zone Zone;
        }

        const float Pad = 4f;       // clearance around the window footprint
        const float FloorGap = 2f;  // footprint (incl. pad) stays this far above the bottom HUD bar / screen edge
        const float EdgeGap = 10f;  // the body keeps at least this distance to the left/right/top screen edges
        // In a game with edge scrolling on, the camera pans while the mouse is within 20 px of the left, right or
        // top screen edge - but only when no window is under the mouse (CameraDriver/WorldCameraDriver
        // ScreenDollyEdgeWidth, mouseCoveredByUI). A resting creature's window keeps out of that band.
        const float EdgeScrollBand = 21f;
        const float CenterPenalty = 1000f;

        readonly List<Spot> spots = new List<Spot>(128);
        BodyMetrics m;
        FootprintExtent fp;
        float sw, sh;
        float stepY;
        float edgeMin;              // the clearance rect keeps at least this distance to the left/right/top screen edges

        public float GroundY { get; private set; }
        public int Count => spots.Count;

        // The area the creature window may cover when resting at these feet, plus a small pad.
        public Rect Clearance(Vector2 feet) => RectUtil.Expanded(CreatureFootprint.At(fp, m, feet, sw), Pad);

        public void Rebuild(BodyMetrics metrics, in FootprintExtent footprint, int screenW, int screenH, bool inGame)
        {
            m = metrics; fp = footprint; sw = screenW; sh = screenH;
            spots.Clear();
            bool edgeScroll = false;
            if (inGame) { try { edgeScroll = Verse.Prefs.EdgeScreenScroll; } catch { edgeScroll = true; } }
            edgeMin = edgeScroll ? Mathf.Max(0f, EdgeScrollBand - Pad) : 0f;
            GroundY = (inGame ? sh - 35f : sh) - FloorGap - Pad - fp.Down;
            float stepX = Mathf.Max(32f, m.BodyWidth * 0.5f);
            stepY = Mathf.Max(32f, m.BodyHeight * 0.5f);
            float xMin = Mathf.Max(m.FeetXForBodyLeft(EdgeGap), fp.Left + Pad + edgeMin + 1f);
            float xMax = Mathf.Min(m.FeetXForBodyRight(sw - EdgeGap), sw - fp.Right - Pad - edgeMin - 1f);
            if (xMax < xMin) return;
            for (float x = xMin; x <= xMax + 0.5f; x += stepX) TryAdd(new Vector2(x, GroundY), Zone.Bottom);
            TryAdd(new Vector2(xMax, GroundY), Zone.Bottom);
            float yMin = Mathf.Max(m.FeetYForBodyTop(EdgeGap), fp.Up + Pad + edgeMin + 1f);
            for (float y = GroundY - stepY; y >= yMin; y -= stepY)
            {
                TryAdd(new Vector2(xMin, y), Zone.Left);
                TryAdd(new Vector2(xMax, y), Zone.Right);
            }
        }

        void TryAdd(Vector2 feet, Zone zone)
        {
            Rect c = Clearance(feet);
            if (!OnScreen(c) || UiOccupancy.OverlapsHard(c)) return;
            spots.Add(new Spot { Feet = feet, Zone = zone, Score = BaseScore(feet, zone, c) });
        }

        float BaseScore(Vector2 feet, Zone zone, Rect clearance)
        {
            Vector2 c = m.BodyAt(feet).center;
            float nx = Mathf.Abs(c.x - sw * 0.5f) / (sw * 0.5f);
            float ny = Mathf.Abs(c.y - sh * 0.5f) / (sh * 0.5f);
            float s = 0f;
            if (nx < 0.42f && ny < 0.42f) s += CenterPenalty;
            s += (1f - Mathf.Max(nx, ny)) * 40f;
            if (zone != Zone.Bottom) s += 12f;
            if (nx > 0.7f && ny > 0.55f) s -= 8f;          // lower corners are cosy
            float area = clearance.width * clearance.height;
            if (area > 1f) s += 150f * UiOccupancy.SoftOverlapArea(clearance) / area;
            return s;
        }

        // The whole window footprint is on screen and covers no hard-occupied UI.
        public bool IsFree(Vector2 feet)
        {
            if (sw <= 0f) return false;
            Rect c = Clearance(feet);
            return OnScreen(c) && !UiOccupancy.OverlapsHard(c);
        }

        // On screen and out of the camera's edge-scroll band (the bottom band lies under the HUD bar anyway).
        bool OnScreen(Rect c) => RectUtil.Inside(c, sw, sh) && c.xMin >= edgeMin && c.xMax <= sw - edgeMin && c.yMin >= edgeMin;

        public Vector2 ClampOnScreen(Vector2 feet)
        {
            Rect b = m.BodyAt(feet);
            if (b.xMin < 0f) feet.x += -b.xMin;
            if (b.xMax > sw) feet.x -= b.xMax - sw;
            if (b.yMin < 0f) feet.y += -b.yMin;
            if (b.yMax > sh) feet.y -= b.yMax - sh;
            return feet;
        }

        // Nearest free spot. The screen centre is only used when allowCenter (otherwise the caller docks).
        public bool TryPickNearest(Vector2 from, out Vector2 feet, bool allowCenter = false)
        {
            feet = from;
            float best = float.MaxValue;
            for (int i = 0; i < spots.Count; i++)
            {
                var s = spots[i];
                if (!allowCenter && s.Score >= CenterPenalty) continue;
                float cost = Vector2.Distance(from, s.Feet) + s.Score;
                if (cost < best) { best = cost; feet = s.Feet; }
            }
            return best < float.MaxValue;
        }

        // A new idle destination; null home = no preferred spot.
        public bool TryPickWander(Vector2 from, Vector2? home, out Vector2 feet)
        {
            feet = from;
            if (home.HasValue && Vector2.Distance(from, home.Value) > 24f && IsFree(home.Value) && CreatureRng.Chance(0.55f))
            {
                feet = home.Value;
                return true;
            }
            float best = float.MaxValue;
            for (int i = 0; i < spots.Count; i++)
            {
                var s = spots[i];
                if (s.Score >= CenterPenalty) continue;         // never wander into the middle
                float d = Vector2.Distance(from, s.Feet);
                float cost = s.Score + CreatureRng.Value * 90f;
                if (d < 90f) cost += 400f;
                else if (d > 650f) cost += (d - 650f) * 0.3f;
                if (home.HasValue) cost += Vector2.Distance(s.Feet, home.Value) * 0.12f;
                if (cost < best) { best = cost; feet = s.Feet; }
            }
            return best < float.MaxValue;
        }

        // A spot 120-200 px away, away from the mouse.
        public bool TryPickFlee(Vector2 from, Vector2 away, out Vector2 feet)
        {
            feet = from;
            if (away.sqrMagnitude < 0.0001f) away = Vector2.right;
            away.Normalize();
            // 1) direct hops in the flee direction (works for free-standing home spots too), then along
            //    the screen axes (on the ground band a mouse from above means "hop sideways")
            float[] angles = FleeAngles;
            float[] dists = FleeDists;
            float sx = Mathf.Abs(away.x) > 0.05f ? Mathf.Sign(away.x) : (CreatureRng.Chance(0.5f) ? 1f : -1f);
            for (int a = 0; a < angles.Length + 3; a++)
            {
                Vector2 dir = a < angles.Length ? Rotate(away, angles[a])
                            : a == angles.Length ? new Vector2(sx, 0f)
                            : a == angles.Length + 1 ? new Vector2(-sx, 0f)
                            : new Vector2(0f, away.y >= 0f ? 1f : -1f);
                for (int d = 0; d < dists.Length; d++)
                {
                    Vector2 p = from + dir * dists[d];
                    if (IsFree(p) && !InCenter(p)) { feet = p; return true; }
                }
            }
            // 2) any candidate at a similar distance in the away half-plane
            float best = float.MaxValue;
            for (int pass = 0; pass < 2 && best == float.MaxValue; pass++)
            {
                float dMin = pass == 0 ? 110f : 80f, dMax = pass == 0 ? 230f : 420f;
                for (int i = 0; i < spots.Count; i++)
                {
                    var s = spots[i];
                    Vector2 v = s.Feet - from;
                    float d = v.magnitude;
                    if (d < dMin || d > dMax) continue;
                    float dot = Vector2.Dot(v / d, away);
                    if (dot < (pass == 0 ? 0.2f : 0f)) continue;
                    float cost = Mathf.Abs(d - 160f) * 0.5f + s.Score + (1f - dot) * 60f;
                    if (cost < best) { best = cost; feet = s.Feet; }
                }
            }
            return best < float.MaxValue;
        }

        static readonly float[] FleeAngles = { 0f, 30f, -30f, 60f, -60f };
        static readonly float[] FleeDists = { 160f, 130f, 190f, 120f, 200f };

        bool InCenter(Vector2 feet)
        {
            Vector2 c = m.BodyAt(feet).center;
            return Mathf.Abs(c.x - sw * 0.5f) / (sw * 0.5f) < 0.42f && Mathf.Abs(c.y - sh * 0.5f) / (sh * 0.5f) < 0.42f;
        }

        static Vector2 Rotate(Vector2 v, float degrees)
        {
            float r = degrees * Mathf.Deg2Rad, c = Mathf.Cos(r), s = Mathf.Sin(r);
            return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
        }

        // Small correction after a drop next to UI: the closest free position within maxDist (probing
        // upwards first, then sideways, then downwards). False when there is none nearby.
        public bool TryNudgeFree(Vector2 feet, float maxDist, out Vector2 result)
        {
            result = feet;
            if (sw <= 0f) return false;
            if (IsFree(feet)) return true;
            for (float r = 6f; r <= maxDist + 0.1f; r += 6f)
                for (int i = 0; i < NudgeDirs.Length; i++)
                {
                    Vector2 p = feet + NudgeDirs[i] * r;
                    if (IsFree(p)) { result = p; return true; }
                }
            return false;
        }

        static readonly Vector2[] NudgeDirs =
        {
            new Vector2(0f, -1f), new Vector2(-1f, 0f), new Vector2(1f, 0f),
            new Vector2(-0.7071f, -0.7071f), new Vector2(0.7071f, -0.7071f),
            new Vector2(0f, 1f), new Vector2(-0.7071f, 0.7071f), new Vector2(0.7071f, 0.7071f)
        };

        // Nothing is free: peek in from the left or right screen edge (~45 % visible), choosing the
        // height where the visible part of the window footprint covers the least UI.
        public Vector2 PickDock(Vector2 from, out int side)
        {
            side = from.x < sw * 0.5f ? -1 : 1;
            if (stepY < 1f) stepY = 32f;
            Vector2 best = from;
            float bestCost = float.MaxValue;
            float w = m.BodyWidth;
            float yMin = m.FeetYForBodyTop(10f);
            for (int sIdx = 0; sIdx < 2; sIdx++)
            {
                int sd = sIdx == 0 ? -1 : 1;
                float fx = sd < 0 ? m.FeetXForBodyLeft(-0.55f * w) : m.FeetXForBodyRight(sw + 0.55f * w);
                for (float y = GroundY; y >= yMin; y -= stepY)
                {
                    var p = new Vector2(fx, y);
                    Rect vis = RectUtil.ClipToScreen(CreatureFootprint.At(fp, m, p, sw), sw, sh);
                    float cost = UiOccupancy.HardOverlapArea(vis) + Vector2.Distance(from, p) * 0.05f;
                    if (cost < bestCost) { bestCost = cost; best = p; side = sd; }
                }
            }
            return best;
        }
    }
}
