using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Where the creature is and how it gets somewhere: wandering, fast relocation when a window opens
    // over it, poof-teleports for long distances, flee hops, docking (peeking from a screen edge) and
    // drag & drop. Ticked once per frame from RimlingRuntime.OnUpdate (real time). MAIN THREAD.
    public sealed class CreatureMotion
    {
        const float BaseSpeed = 90f;          // UI px/s
        const float RelocateSpeedMul = 4.5f;
        const float PoofOut = 0.18f, PoofIn = 0.25f;
        const float DragThreshold = 6f;
        const float FleeSpeed = 1400f;        // UI px/s
        const float FleeRadius = 100f;
        const float DropNudge = 48f;          // max. settle distance after a drop next to UI

        readonly CreatureController owner;

        public Vector2 Feet;                 // ground position (UI space)
        public bool Placed;
        public MotionState State = MotionState.Idle;
        public int Facing = 1;
        public float WalkDistance;
        public float Air;                    // lift from hops / being carried
        public float Alpha = 1f, ScaleMul = 1f;
        public int DockSide;
        public float NextWanderTime;

        Vector2 target;
        bool relocating;
        MotionState afterMove = MotionState.Idle;

        Vector2 hopFrom, hopTo;
        float hopStart, hopDur, hopHeight;

        Vector2 poofTo;
        float poofStart;
        int poofPhase;                       // 1 fading out, 2 fading in
        MotionState afterPoof = MotionState.Idle;

        bool pressActive, dragging;
        Vector2 pressMouse, dragOffset;

        Vector2 lastMouse;
        bool mouseInit;
        float lastTick = -1f;
        public float MouseSpeed { get; private set; }
        public Vector2 Mouse { get; private set; }
        public Vector2 MouseVelocity { get; private set; }

        readonly float[] fleeTimes = { -99f, -99f, -99f };
        int fleeIdx;
        float fleeCooldownUntil;

        public CreatureMotion(CreatureController owner) { this.owner = owner; }

        public bool Moving => State == MotionState.Walking || State == MotionState.Hopping;
        public bool Dragging => dragging;
        public bool PressActive => pressActive;
        public bool Docked => State == MotionState.Docked;
        public bool Busy => State == MotionState.Hopping || State == MotionState.Poofing || State == MotionState.Dragged;

        // ---------------- input ----------------
        public void BeginPress(Vector2 mouseUi)
        {
            pressActive = true;
            dragging = false;
            pressMouse = mouseUi;
            dragOffset = Feet - mouseUi;
        }

        public void CancelPress()
        {
            if (dragging) { dragging = false; State = MotionState.Idle; Air = 0f; }
            pressActive = false;
        }

        // ---------------- per frame ----------------
        public void Tick(float now, float dt, SpotFinder spots, bool occupancyChanged, float sw, float sh)
        {
            if (now - lastTick > 0.2f) { mouseInit = false; MouseVelocity = Vector2.zero; MouseSpeed = 0f; }   // was hidden: no stale speed
            lastTick = now;
            SampleMouse(dt);
            if (TickPress(now, spots)) return;

            if (!Placed)
            {
                PlaceInitially(spots, sw, sh);
                return;
            }

            switch (State)
            {
                case MotionState.Hopping: TickHop(now); break;
                case MotionState.Poofing: TickPoof(now); break;
                case MotionState.Walking: TickWalk(now, dt); break;
            }

            if (occupancyChanged && !Busy) CheckOccupancy(now, spots);
            if (State == MotionState.Idle) TickWander(now, spots);
            TickFlee(now, spots);
        }

        void SampleMouse(float dt)
        {
            Vector2 mouse = Verse.UI.MousePositionOnUIInverted;
            Mouse = mouse;
            if (!mouseInit) { lastMouse = mouse; mouseInit = true; }
            if (dt > 0.0005f)
            {
                Vector2 v = (mouse - lastMouse) / dt;
                MouseVelocity = Vector2.Lerp(MouseVelocity, v, 0.6f);
                MouseSpeed = MouseVelocity.magnitude;
            }
            lastMouse = mouse;
        }

        // Returns true while the creature is being dragged (nothing else moves it then).
        bool TickPress(float now, SpotFinder spots)
        {
            if (!pressActive) return false;
            if (!Input.GetMouseButton(0))
            {
                pressActive = false;
                if (dragging)
                {
                    dragging = false;
                    Air = 0f;
                    Feet = spots.ClampOnScreen(Feet);
                    State = MotionState.Idle;
                    // dropped with its window (emotes, shadow, ...) touching UI: settle a few px away
                    // instead of running off to a far spot on the next occupancy check
                    Vector2 home = Feet;
                    if (spots.TryNudgeFree(Feet, DropNudge, out var free) && (free - Feet).sqrMagnitude > 1f)
                    {
                        HopTo(free, now, 0.22f, 8f);
                        home = free;
                    }
                    NextWanderTime = now + CreatureRng.Range(25f, 45f);
                    owner.OnDropped(home);
                }
                else owner.OnClicked();
                return false;
            }
            if (!dragging && (Mouse - pressMouse).magnitude > DragThreshold)
            {
                dragging = true;
                State = MotionState.Dragged;
                poofPhase = 0; Alpha = 1f; ScaleMul = 1f;
                owner.OnDragStart();
            }
            if (dragging)
            {
                Air = 10f;
                Feet = spots.ClampOnScreen(Mouse + dragOffset);
                return true;
            }
            return false;
        }

        void PlaceInitially(SpotFinder spots, float sw, float sh)
        {
            if (sw <= 0f || sh <= 0f) return;
            Vector2? home = owner.Home;
            if (home.HasValue && spots.IsFree(home.Value)) Feet = home.Value;
            else if (!spots.TryPickNearest(new Vector2(sw * 0.72f, spots.GroundY), out Feet))
            {
                Feet = spots.PickDock(new Vector2(sw, spots.GroundY), out DockSide);
                State = MotionState.Docked;
            }
            Placed = true;
            NextWanderTime = Time.realtimeSinceStartup + CreatureRng.Range(6f, 14f);
            owner.OnAppeared();
        }

        void TickWalk(float now, float dt)
        {
            Vector2 d = target - Feet;
            float dist = d.magnitude;
            float speed = BaseSpeed * owner.SpeedFactor * (relocating ? RelocateSpeedMul : 1f);
            float step = speed * dt;
            if (Mathf.Abs(d.x) > 0.5f) Facing = d.x > 0f ? 1 : -1;
            if (dist <= step || dist < 0.5f)
            {
                Feet = target;
                WalkDistance += dist;
                relocating = false;
                State = afterMove;
                NextWanderTime = now + CreatureRng.Range(8f, 25f);
                owner.OnArrived();
                return;
            }
            Feet += d / dist * step;
            WalkDistance += step;
        }

        void TickHop(float now)
        {
            float u = hopDur > 0f ? Mathf.Clamp01((now - hopStart) / hopDur) : 1f;
            float e = u * u * (3f - 2f * u);
            Feet = Vector2.Lerp(hopFrom, hopTo, e);
            Air = 4f * u * (1f - u) * hopHeight;
            if (u >= 1f)
            {
                Feet = hopTo;
                Air = 0f;
                State = MotionState.Idle;
                NextWanderTime = now + CreatureRng.Range(8f, 20f);
                owner.OnLanded();
            }
        }

        void TickPoof(float now)
        {
            float a = now - poofStart;
            if (poofPhase == 1)
            {
                float u = Mathf.Clamp01(a / PoofOut);
                Alpha = 1f - u; ScaleMul = 1f - 0.4f * u;
                if (u >= 1f) { Feet = poofTo; poofPhase = 2; poofStart = now; owner.OnPoofedIn(); }
            }
            else
            {
                float u = Mathf.Clamp01(a / PoofIn);
                Alpha = u; ScaleMul = 0.6f + 0.4f * u;
                if (u >= 1f) { Alpha = 1f; ScaleMul = 1f; poofPhase = 0; State = afterPoof; NextWanderTime = now + CreatureRng.Range(8f, 20f); }
            }
        }

        void TickWander(float now, SpotFinder spots)
        {
            if (now < NextWanderTime || !owner.CanWander) return;
            NextWanderTime = now + CreatureRng.Range(8f, 25f);
            if (CreatureRng.Chance(0.25f)) return;   // sometimes it just stays put
            if (spots.TryPickWander(Feet, owner.Home, out var dest)) WalkTo(dest, false, MotionState.Idle);
        }

        // A window opened over the creature, a dock spot became free, or the target got covered.
        void CheckOccupancy(float now, SpotFinder spots)
        {
            if (State == MotionState.Docked)
            {
                if (spots.TryPickNearest(Feet, out var free)) MoveFast(free, MotionState.Idle, now);
                return;
            }
            if (State == MotionState.Walking)
            {
                if (spots.IsFree(target)) return;
                if (spots.TryPickNearest(Feet, out var alt)) { MoveFast(alt, MotionState.Idle, now); return; }
                Dock(now, spots);
                return;
            }
            if (spots.IsFree(Feet)) return;
            if (spots.TryPickNearest(Feet, out var dest)) MoveFast(dest, MotionState.Idle, now);
            else Dock(now, spots);
        }

        // Nothing is free: slide to the screen edge and peek (poof instead while asleep).
        void Dock(float now, SpotFinder spots)
        {
            var p = spots.PickDock(Feet, out DockSide);
            if (Vector2.Distance(p, Feet) < 4f) { Feet = p; State = MotionState.Docked; return; }
            if (owner.Sleeping) PoofTo(p, MotionState.Docked, now);
            else WalkTo(p, true, MotionState.Docked);
        }

        public void WalkTo(Vector2 dest, bool fast, MotionState then)
        {
            target = dest;
            relocating = fast;
            afterMove = then;
            State = MotionState.Walking;
        }

        // Scurry when close, poof when far (never drag the creature across a big window).
        public void MoveFast(Vector2 dest, MotionState then, float now)
        {
            if (owner.Sleeping || Vector2.Distance(dest, Feet) > 350f) PoofTo(dest, then, now);
            else WalkTo(dest, true, then);
        }

        public void PoofTo(Vector2 dest, MotionState then, float now)
        {
            poofTo = dest;
            poofStart = now;
            poofPhase = 1;
            afterPoof = then;
            State = MotionState.Poofing;
            Air = 0f;
        }

        public void HopTo(Vector2 dest, float now, float duration, float height)
        {
            hopFrom = Feet; hopTo = dest; hopStart = now; hopDur = duration; hopHeight = height;
            if (Mathf.Abs(dest.x - Feet.x) > 0.5f) Facing = dest.x > Feet.x ? 1 : -1;
            State = MotionState.Hopping;
        }

        public void StopWalking()
        {
            if (State == MotionState.Walking) { State = MotionState.Idle; relocating = false; }
        }

        // Screen size changed: keep the creature on screen.
        public void OnScreenResized(SpotFinder spots)
        {
            if (!Placed) return;
            if (State != MotionState.Docked) Feet = spots.ClampOnScreen(Feet);
            if (State == MotionState.Walking) target = spots.ClampOnScreen(target);
        }

        // ---------------- fleeing from a fast mouse ----------------
        void TickFlee(float now, SpotFinder spots)
        {
            var s = RimlingMod.Settings;
            if (s == null || !s.fleeFromMouse || now < fleeCooldownUntil) return;
            if (pressActive || !(State == MotionState.Idle || State == MotionState.Walking)) return;
            if (!owner.CanFlee || MouseSpeed < FleeSpeed) return;
            Rect body = owner.BodyRectNow;
            if (RectUtil.DistanceToRect(Mouse, body) > FleeRadius) return;
            Vector2 toBody = body.center - Mouse;
            if (Vector2.Dot(MouseVelocity, toBody) <= 0f) return;           // moving away: ignore
            if (!spots.TryPickFlee(Feet, toBody, out var dest)) return;

            fleeTimes[fleeIdx] = now;
            fleeIdx = (fleeIdx + 1) % fleeTimes.Length;
            HopTo(dest, now, 0.34f, Mathf.Max(18f, 0.28f * owner.Metrics.S));
            int recent = 0;
            for (int i = 0; i < fleeTimes.Length; i++) if (now - fleeTimes[i] <= 10f) recent++;
            if (recent >= 3)
            {
                fleeCooldownUntil = now + 12f;
                for (int i = 0; i < fleeTimes.Length; i++) fleeTimes[i] = -99f;
                owner.OnGaveUpFleeing();
            }
            else owner.OnFled();
        }
    }
}
