using System;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // The creature's inner state: moods, activities, sleep/boredom, idle quirks, reactions to game
    // signals and to the player's clicks. MAIN THREAD.
    public sealed class CreatureMind
    {
        const float BoredAfter = 240f;           // real seconds without interaction -> nap
        const float RapidWindow = 2f;
        const int RapidClicks = 4;

        readonly CreatureController owner;

        public bool Sleeping { get; private set; }
        float nextSnore;
        public float LastInteraction;

        public CreatureMood Mood { get; private set; } = CreatureMood.Neutral;
        float moodStart, moodUntil;
        float curiousSide = 1f;

        public CreatureActivity ExplicitActivity = CreatureActivity.Idle;

        // derived every tick from the other services
        public bool Thinking { get; private set; }
        public bool Working { get; private set; }
        public bool Listening { get; private set; }
        public bool Speaking { get; private set; }
        public float SpeakingLevel { get; private set; }
        public bool PlanPending { get; private set; }
        public bool ChatOpen { get; private set; }
        public bool TempAutopilot { get; private set; }             // "take over for a while" (IBrainService)
        public float TempAutopilotSecondsLeft { get; private set; }

        float nextQuirk;
        readonly float[] clickTimes = new float[RapidClicks];
        int clickIdx;

        public CreatureMind(CreatureController owner)
        {
            this.owner = owner;
            for (int i = 0; i < clickTimes.Length; i++) clickTimes[i] = -99f;
        }

        public bool MoodActive(float now) => Mood != CreatureMood.Neutral && now < moodUntil;
        public bool Scared(float now) => Mood == CreatureMood.Scared && now < moodUntil;
        public bool AutopilotChip => (RimlingMod.Settings?.mode == CompanionMode.Autopilot) || ExplicitActivity == CreatureActivity.Autopilot || TempAutopilot;

        // ---------------- per frame ----------------
        public void Tick(float now)
        {
            ReadServices();
            if (Mood != CreatureMood.Neutral && now >= moodUntil) Mood = CreatureMood.Neutral;

            bool active = Thinking || Working || Speaking || Listening || PlanPending || owner.Choice.HasOffer;
            if (active || ChatOpen || (owner.Bubble.Active && !owner.Bubble.IsHint)) LastInteraction = now;
            if (Sleeping && active) WakeUp(now, true);     // it gets up when there is something to do

            var s = RimlingMod.Settings;
            if (!Sleeping && s != null && s.sleepWhenBored && now - LastInteraction > BoredAfter
                && owner.Motion.State == MotionState.Idle && !owner.Bubble.Active && !owner.Choice.Active)
                FallAsleep(now, false);

            if (Sleeping)
            {
                if (now >= nextSnore)
                {
                    nextSnore = now + CreatureRng.Range(5.5f, 7f);
                    owner.Sfx("snore");
                }
                return;
            }

            if (now >= nextQuirk)
            {
                nextQuirk = now + CreatureRng.Range(20f, 60f);
                if (owner.Motion.State == MotionState.Idle && !Talking(now) && !Thinking && !Listening && !MoodActive(now)) DoQuirk(now);
            }
        }

        void ReadServices()
        {
            Thinking = ExplicitActivity == CreatureActivity.Thinking;
            Working = ExplicitActivity == CreatureActivity.Working;
            Listening = ExplicitActivity == CreatureActivity.Listening;
            Speaking = ExplicitActivity == CreatureActivity.Talking;
            SpeakingLevel = -1f;
            TempAutopilot = false;
            TempAutopilotSecondsLeft = 0f;
            try
            {
                var brain = RimlingServices.Brain;
                if (brain != null)
                {
                    if (brain.Busy) Thinking = true;
                    if (brain.TemporaryAutopilotActive)
                    {
                        TempAutopilot = true;
                        TempAutopilotSecondsLeft = brain.TemporaryAutopilotSecondsLeft;
                    }
                }
            }
            catch (Exception e) { CreatureLog.Error("brain state", e); }
            try
            {
                var voice = RimlingServices.Voice;
                if (voice != null)
                {
                    if (voice.IsListening) Listening = true;
                    if (voice.IsSpeaking) { Speaking = true; SpeakingLevel = voice.SpeakingLevel; }
                }
            }
            catch (Exception e) { CreatureLog.Error("voice state", e); }
            try { ChatOpen = RimlingServices.Chat != null && RimlingServices.Chat.IsOpen; }
            catch (Exception e) { ChatOpen = false; CreatureLog.Error("chat state", e); }
            var plan = PlanBroker.Current;
            PlanPending = plan != null && plan.Decision == null;
        }

        public bool Talking(float now) => Speaking || owner.Bubble.Revealing(now);

        public bool CanWander(float now)
            => !Sleeping && !ChatOpen && !Talking(now) && !Thinking && !Listening && !PlanPending && !owner.Choice.Active
               && !Scared(now) && !owner.Motion.PressActive;

        public float TiltTarget(float now, bool hovered, Vector2 mouse, Rect body)
        {
            if (owner.Motion.Docked) return -owner.Motion.DockSide * 10f;
            if (Sleeping) return 0f;
            if (Thinking || Working) return 6f + Mathf.Sin(now * 1.3f) * 1.5f;
            if (Mood == CreatureMood.Curious && now < moodUntil) return 6f * curiousSide;
            if (Mood == CreatureMood.Sad && now < moodUntil) return -2f;
            if (hovered)
            {
                float dx = Mathf.Clamp((mouse.x - body.center.x) / Mathf.Max(20f, body.width), -1f, 1f);
                return dx * 5f;
            }
            return 0f;
        }

        // ---------------- sleep ----------------
        public void FallAsleep(float now, bool manual)
        {
            if (Sleeping) return;
            Sleeping = true;
            nextSnore = now + 2.5f;
            owner.Motion.StopWalking();
            owner.Bubble.Dismiss();
            Mood = CreatureMood.Neutral;
        }

        public void WakeUp(float now, bool yawn)
        {
            LastInteraction = now;
            if (!Sleeping) return;
            Sleeping = false;
            nextQuirk = now + CreatureRng.Range(20f, 45f);
            owner.Motion.NextWanderTime = now + CreatureRng.Range(4f, 10f);
            if (yawn) owner.Sfx("yawn");
            owner.Anim.TriggerJump(now, 0.25f, 0.35f);
        }

        // ---------------- moods ----------------
        public void React(CreatureMood mood, float seconds, float now, string emoteOverride = null, bool sound = true)
        {
            LastInteraction = now;
            if (mood == CreatureMood.Neutral) { Mood = mood; return; }
            if (Sleeping) WakeUp(now, false);
            Mood = mood;
            moodStart = now;
            moodUntil = now + Mathf.Clamp(seconds, 0.5f, 60f);
            string emote = emoteOverride ?? DefaultEmote(mood);
            if (emote != null) owner.Emotes.Add(emote, Mathf.Max(2f, seconds), now);
            switch (mood)
            {
                case CreatureMood.Happy:
                case CreatureMood.Love:
                case CreatureMood.Proud:
                    owner.Anim.TriggerJump(now, 1f);
                    if (sound) owner.Sfx("happy");
                    break;
                case CreatureMood.Surprised:
                    owner.Anim.TriggerJump(now, 0.45f, 0.3f);
                    if (sound) owner.Sfx("pop");
                    break;
                case CreatureMood.Scared:
                    owner.Motion.StopWalking();
                    if (sound) owner.Sfx("scared");
                    break;
                case CreatureMood.Sad:
                    if (sound) owner.Sfx("sad");
                    break;
                case CreatureMood.Curious:
                    curiousSide = CreatureRng.Chance(0.5f) ? 1f : -1f;
                    if (sound) owner.Sfx("pop");
                    break;
                case CreatureMood.Annoyed:
                    owner.Anim.TriggerSquash(0.8f);
                    if (sound) owner.Sfx("squeak");
                    break;
            }
        }

        static string DefaultEmote(CreatureMood mood)
        {
            switch (mood)
            {
                case CreatureMood.Happy: return "sparkle";
                case CreatureMood.Love: return "heart";
                case CreatureMood.Surprised: return "exclaim";
                case CreatureMood.Scared: return "sweat";
                case CreatureMood.Sad: return "tear";
                case CreatureMood.Curious: return "question";
                case CreatureMood.Annoyed: return "sweat";
                case CreatureMood.Proud: return "sparkle";
                default: return null;
            }
        }

        public bool ShakeNow(float now, out float amp)
        {
            amp = 0f;
            if (now >= moodUntil) return false;
            if (Mood == CreatureMood.Scared) { amp = 2.6f; return true; }
            if (Mood == CreatureMood.Annoyed && now < moodStart + 0.8f) { amp = 1.6f; return true; }
            return false;
        }

        public bool Droop(float now) => Mood == CreatureMood.Sad && now < moodUntil;

        void DoQuirk(float now)
        {
            float r = CreatureRng.Value;
            var quirks = owner.Skin?.Def?.quirks;
            bool hasSkinQuirk = quirks != null && quirks.Count > 0;
            if (r < 0.35f) owner.Anim.TriggerLookAround(now);
            else if (r < 0.6f) owner.Anim.TriggerJump(now, 0.35f, 0.32f);
            else if (r < 0.8f || !hasSkinQuirk) owner.Emotes.Add("note", 2.4f, now);
            else owner.Anim.TriggerQuirk(now, quirks[CreatureRng.Range(0, quirks.Count)]);
        }

        // ---------------- signals ----------------
        public void OnSignal(GameSignal sig, float now)
        {
            var s = RimlingMod.Settings;
            if (sig == null || s == null || !s.reactToEvents) return;
            bool urgent = sig.Kind == SignalKind.ThreatArrived || sig.Kind == SignalKind.PawnDied || sig.Kind == SignalKind.MentalBreak
                          || (sig.Kind == SignalKind.LetterReceived && sig.Severity >= 2);
            if (Sleeping && !urgent) return;   // it's asleep and nothing dramatic happened
            switch (sig.Kind)
            {
                case SignalKind.ThreatArrived: React(CreatureMood.Scared, 3f, now, "sweat"); break;
                case SignalKind.PawnDied: React(CreatureMood.Sad, 4f, now, "tear"); break;
                case SignalKind.ResearchDone: React(CreatureMood.Happy, 2.5f, now, "sparkle"); break;
                case SignalKind.ColonistJoined: React(CreatureMood.Happy, 2.5f, now, "heart"); break;
                case SignalKind.MentalBreak: React(CreatureMood.Surprised, 2.5f, now, "exclaim"); break;
                case SignalKind.TraderArrived: React(CreatureMood.Curious, 3f, now, "question"); break;
                case SignalKind.LetterReceived:
                    if (sig.Severity >= 2) React(CreatureMood.Surprised, 2f, now, "exclaim");
                    break;
            }
        }

        // ---------------- clicks ----------------
        public void OnClick(float now)
        {
            LastInteraction = now;
            clickTimes[clickIdx] = now;
            clickIdx = (clickIdx + 1) % clickTimes.Length;
            int recent = 0;
            for (int i = 0; i < clickTimes.Length; i++) if (now - clickTimes[i] <= RapidWindow) recent++;
            if (recent >= RapidClicks)
            {
                for (int i = 0; i < clickTimes.Length; i++) clickTimes[i] = -99f;
                if (Sleeping) WakeUp(now, true);
                React(CreatureMood.Annoyed, 2.5f, now);
                owner.ShowBubbleInternal(owner.AnnoyedLine(), 3f);
                return;
            }

            owner.Sfx("squeak");
            owner.Anim.TriggerSquash(0.6f);

            if (Sleeping)
            {
                WakeUp(now, true);
                owner.OpenChat();
                return;
            }
            var voice = RimlingServices.Voice;
            bool listening = false;
            try { listening = voice != null && voice.IsListening; } catch { }
            if (listening)
            {
                try { voice.StopListeningAndSubmit(); } catch (Exception e) { CreatureLog.Error("stop listening", e); }
                return;
            }
            if (PlanPending) { owner.OpenChat(); return; }
            owner.ToggleChat();
        }
    }
}
