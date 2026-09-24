using UnityEngine;

namespace Rimling.Creature
{
    // Procedural animation plus an optional side walk cycle (skin frames side_walk_0..N). Advanced ONLY on
    // EventType.Repaint with real time, so it keeps running while the game is paused and never double-counts
    // Layout/input events.
    public sealed class CreatureAnimator
    {
        const float TwoPi = Mathf.PI * 2f;
        const float BaseWalkFps = 8f;          // frames per second at the normal walking speed
        const float BaseWalkSpeed = 90f;       // UI px/s (CreatureMotion.BaseSpeed)
        const float MaxWalkFps = 16f;

        float lastT = -1f;
        float nextBlink = -1f, blinkUntil;
        float tilt;
        float squash;
        int lastStepIndex = int.MinValue;
        float walkPhase;                       // position in the walk cycle, in frames
        float lastWalkDistance = -1f;
        float jumpStart = -99f, jumpDur = 0.45f, jumpHeight;
        bool jumpLanded = true;
        float popStart = -99f;
        float lookStart = -99f;
        float quirkStart = -99f;
        string quirkKind;

        public CreaturePose Pose = new CreaturePose { ScaleX = 1f, ScaleY = 1f, Alpha = 1f, ShadowScale = 1f, WalkFrame = -1 };
        public bool HasPose { get; private set; }

        public const float LookAroundDuration = 1.5f;

        public void TriggerJump(float now, float heightFactor, float duration = 0.45f)
        {
            jumpStart = now; jumpHeight = heightFactor; jumpDur = Mathf.Max(0.2f, duration); jumpLanded = false;
        }

        public void TriggerSquash(float amount) { squash = Mathf.Max(squash, Mathf.Clamp01(amount)); }
        public void TriggerPop(float now) { popStart = now; }
        public void TriggerLookAround(float now) { lookStart = now; }
        public void TriggerQuirk(float now, string kind) { quirkStart = now; quirkKind = kind; }
        public bool LookingAround(float now) => now - lookStart >= 0f && now - lookStart < LookAroundDuration;

        public void Advance(float now, ref AnimInput inp)
        {
            float dt = lastT < 0f ? 0f : Mathf.Clamp(now - lastT, 0f, 0.1f);
            lastT = now;
            float S = Mathf.Max(8f, inp.S);
            float k = S / 110f;
            var p = new CreaturePose { ScaleX = 1f, ScaleY = 1f, Alpha = Mathf.Clamp01(inp.Alpha), ShadowScale = 1f, WalkFrame = -1 };
            float offX = 0f, lift = 0f;
            float tiltTarget = inp.TiltTarget;

            // ---- blink: every 2.5-6 s for ~0.12 s, always closed while sleeping
            if (nextBlink < 0f) nextBlink = now + CreatureRng.Range(1.5f, 4f);
            if (now >= nextBlink)
            {
                blinkUntil = now + 0.12f;
                nextBlink = now + CreatureRng.Range(2.5f, 6f);
            }
            p.EyesClosed = inp.Sleeping || now < blinkUntil;

            // ---- breathing (3 s; slower and deeper while asleep)
            float period = inp.Sleeping ? 5f : 3f, amp = inp.Sleeping ? 0.035f : 0.02f;
            float br = Mathf.Sin(now * TwoPi / period);
            p.ScaleY *= 1f + amp * br;
            p.ScaleX *= 1f - amp * 0.4f * br;
            if (inp.Droop) { p.ScaleY *= 0.965f; p.ScaleX *= 1.015f; }

            // ---- floating skins hover and bob
            if (inp.Floats && !inp.Dragged)
                lift += (inp.Sleeping ? 3f : 6f + 3f * Mathf.Sin(now * TwoPi / 2.4f)) * k;

            // ---- walking with a frame cycle: ~8 fps scaled by the real speed and a small bob per step: lowest in the
            //      middle of the even (contact) frames, highest in the odd (passing) ones.
            //      Without frames: |sin| hops + squash on every landing.
            bool walkCycle = inp.Moving && inp.WalkFrames >= 2;
            float moved = lastWalkDistance < 0f ? 0f : Mathf.Max(0f, inp.WalkDistance - lastWalkDistance);
            lastWalkDistance = inp.WalkDistance;
            int walkFrame = -1;
            if (walkCycle)
            {
                float speed = dt > 0.0001f ? moved / dt : 0f;
                float fps = Mathf.Min(MaxWalkFps, BaseWalkFps * Mathf.Max(0.5f, speed / BaseWalkSpeed));
                if (moved > 0f) walkPhase = Mathf.Repeat(walkPhase + fps * dt, inp.WalkFrames);
                walkFrame = Mathf.Clamp(Mathf.FloorToInt(walkPhase), 0, inp.WalkFrames - 1);
                if (!inp.Floats)
                {
                    float h = 0.5f - 0.5f * Mathf.Cos((walkPhase - 0.5f) * Mathf.PI);
                    lift += h * inp.HopHeight * 0.35f * k;
                }
                tiltTarget += 1.5f * inp.Facing;
                lastStepIndex = int.MinValue;
            }
            else if (inp.Moving && !inp.Floats)
            {
                float stepLen = Mathf.Max(10f, 0.24f * S);
                float phase = inp.WalkDistance / stepLen;
                int stepIndex = Mathf.FloorToInt(phase);
                float h = Mathf.Abs(Mathf.Sin(phase * Mathf.PI));
                lift += h * inp.HopHeight * k;
                p.ScaleY *= 1f + 0.03f * h;
                if (lastStepIndex != int.MinValue && stepIndex != lastStepIndex && inp.HopHeight > 0.5f)
                    squash = Mathf.Max(squash, 0.45f);
                lastStepIndex = stepIndex;
                tiltTarget += 2f * inp.Facing;
            }
            else lastStepIndex = int.MinValue;
            if (!inp.Moving) walkPhase = 0f;                                   // every walk starts on the first frame
            if (inp.Moving && inp.Floats) tiltTarget += 5f * inp.Facing;     // lean into the glide

            // ---- jumps (happy, surprised, quirk hops)
            float ja = now - jumpStart;
            if (ja >= 0f && ja < jumpDur)
            {
                float u = ja / jumpDur;
                lift += 4f * u * (1f - u) * jumpHeight * 0.2f * S;
                float st = Mathf.Sin(u * Mathf.PI);
                p.ScaleY *= 1f + 0.07f * st;
                p.ScaleX *= 1f - 0.04f * st;
            }
            else if (!jumpLanded && ja >= jumpDur)
            {
                jumpLanded = true;
                squash = Mathf.Max(squash, 0.8f);
            }

            // ---- squash & stretch impulse
            if (squash > 0f)
            {
                p.ScaleY *= 1f - 0.1f * squash;
                p.ScaleX *= 1f + 0.08f * squash;
                squash = Mathf.Max(0f, squash - dt * 5f);
            }

            // ---- shaking (scared / annoyed)
            if (inp.Shake) offX += Mathf.Sin(now * 47f) * inp.ShakeAmp * k;

            // ---- skin quirks
            float qa = now - quirkStart;
            if (qa >= 0f && qa < 0.8f)
            {
                float fade = 1f - qa / 0.8f;
                switch (quirkKind)
                {
                    case "fluff_shake":
                        offX += Mathf.Sin(qa * 55f) * 2.4f * k * fade;
                        p.ScaleX *= 1f + 0.03f * Mathf.Abs(Mathf.Sin(qa * 55f)) * fade;
                        break;
                    case "claw_snap":
                        if (qa < 0.06f || (qa > 0.3f && qa < 0.36f)) squash = Mathf.Max(squash, 0.55f);
                        tiltTarget += 4f * fade;
                        break;
                    case "hover_bob":
                        lift += Mathf.Sin(qa / 0.8f * Mathf.PI) * 10f * k;
                        tiltTarget += Mathf.Sin(qa * 14f) * 6f * fade;
                        break;
                    default:
                        tiltTarget += Mathf.Sin(qa * 22f) * 8f * fade;
                        break;
                }
            }

            // ---- tilt (thinking/curious/hover look/dock peek), smoothed; dangling while dragged
            if (inp.Dragged) tilt = Mathf.Lerp(tilt, Mathf.Sin(now * 3.2f) * 8f, 1f - Mathf.Exp(-dt * 10f));
            else tilt = Mathf.Lerp(tilt, tiltTarget, 1f - Mathf.Exp(-dt * 8f));
            p.Tilt = tilt;

            // ---- appear pop
            float pa = now - popStart;
            if (pa >= 0f && pa < 0.32f)
            {
                float u = pa / 0.32f;
                float s = u < 0.6f ? Mathf.Lerp(0.3f, 1.12f, u / 0.6f) : Mathf.Lerp(1.12f, 1f, (u - 0.6f) / 0.4f);
                p.ScaleX *= s; p.ScaleY *= s;
            }
            p.ScaleX *= inp.ScaleMul; p.ScaleY *= inp.ScaleMul;

            // ---- view: side while walking (mirrored for leftward), look-around quirk
            bool side = inp.Moving || inp.Hopping;
            bool flip = inp.Facing < 0;
            float la = now - lookStart;
            if (la >= 0f && la < LookAroundDuration && !inp.Moving && !inp.Hopping)
            {
                float u = la / LookAroundDuration;
                if (u < 0.33f) { side = true; flip = true; }
                else if (u < 0.66f) { side = true; flip = false; }
            }
            if (inp.Sleeping || inp.Docked || inp.Dragged) side = false;
            p.Side = side;
            p.Flip = side && flip;
            p.WalkFrame = side && walkCycle ? walkFrame : -1;

            // ---- talk overlay: level-driven when the voice reports one, else ~9 Hz flaps / glow pulse
            if (inp.Talking && !side)
            {
                if (inp.TalkLevel > 0.05f)
                    p.TalkAlpha = inp.GlowTalk ? 0.3f + 0.7f * Mathf.Clamp01(inp.TalkLevel) : (inp.TalkLevel > 0.18f ? 1f : 0f);
                else
                    p.TalkAlpha = inp.GlowTalk ? 0.55f + 0.45f * Mathf.Sin(now * TwoPi * 3f) : (((int)(now * 18f)) % 2 == 0 ? 1f : 0f);
            }

            p.GlowPulse = 1f + 0.08f * Mathf.Sin(now * 2f);
            p.Lift = lift;
            p.Offset = new Vector2(offX, -lift);
            p.Feet = inp.Feet + p.Offset;
            float air = lift + Mathf.Max(0f, inp.Air);
            p.ShadowScale = 1f / (1f + air / (0.6f * S));
            Pose = p;
            HasPose = true;
        }
    }
}
