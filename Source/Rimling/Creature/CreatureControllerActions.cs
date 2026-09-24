using System;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Second half of CreatureController: callbacks from motion/mind, player actions (clicks, menu)
    // and cached UI strings.
    public sealed partial class CreatureController
    {
        // ================= callbacks from motion/mind =================
        public Vector2? Home
        {
            get
            {
                var s = RimlingMod.Settings;
                if (s == null || s.homeX < 0f || s.homeY < 0f || Verse.UI.screenWidth <= 0) return null;
                return new Vector2(Mathf.Clamp01(s.homeX) * Verse.UI.screenWidth, Mathf.Clamp01(s.homeY) * Verse.UI.screenHeight);
            }
        }

        public float SpeedFactor
        {
            get
            {
                var s = RimlingMod.Settings;
                float a = s != null ? Mathf.Clamp(s.walkSpeed, 0.1f, 5f) : 1f;
                float b = Skin?.Def != null ? Mathf.Clamp(Skin.Def.walkSpeed, 0.1f, 5f) : 1f;
                return a * b;
            }
        }

        public bool Sleeping => Mind.Sleeping;
        public bool CanWander => Mind.CanWander(Now);
        // never while a choice bubble is up: the player is moving the mouse to its buttons
        public bool CanFlee => !Mind.Sleeping && !Mind.ChatOpen && !Mind.Listening && !Motion.Docked && !Choice.Active;

        public void OnClicked()
        {
            try { Mind.OnClick(Now); } catch (Exception e) { CreatureLog.Error("click", e); }
        }

        public void OnDragStart()
        {
            float now = Now;
            Mind.LastInteraction = now;
            if (Mind.Sleeping) Mind.WakeUp(now, true);
            Sfx("squeak");
        }

        public void OnDropped(Vector2 feet)
        {
            var s = RimlingMod.Settings;
            if (s != null && Verse.UI.screenWidth > 0 && Verse.UI.screenHeight > 0)
            {
                s.homeX = Mathf.Clamp01(feet.x / Verse.UI.screenWidth);
                s.homeY = Mathf.Clamp01(feet.y / Verse.UI.screenHeight);
                RimlingMod.SaveSettings();
            }
            Mind.LastInteraction = Now;
            Anim.TriggerSquash(0.9f);
            Sfx("pop");
        }

        public void OnArrived() { Anim.TriggerSquash(0.3f); }

        public void OnLanded()
        {
            float now = Now;
            Anim.TriggerSquash(0.8f);
            if (pendingGiveUp)
            {
                pendingGiveUp = false;
                Mind.React(CreatureMood.Love, 2.5f, now, "heart");
                ShowBubbleInternal("Rimling.Creature.GiveUp".Translate(), 3f);
            }
        }

        public void OnFled() { Mind.LastInteraction = Now; Sfx("squeak"); }
        public void OnGaveUpFleeing() { Mind.LastInteraction = Now; Sfx("squeak"); pendingGiveUp = true; }
        public void OnPoofedIn() { Sfx("pop"); }

        public void OnAppeared()
        {
            float now = Now;
            Anim.TriggerPop(now);
            Mind.LastInteraction = now;
        }

        void OnBubbleClicked()
        {
            Mind.LastInteraction = Now;
            bool hint = Bubble.IsHint;
            if (!hint) Bubble.Dismiss();
            OpenChat();
        }

        public void ShowBubbleInternal(string text, float seconds) => Bubble.Show(text, seconds, Now);

        // A button of the choice bubble (plan card or offer) was clicked.
        void OnChoiceClicked(ChoiceButton b)
        {
            float now = Now;
            Mind.LastInteraction = now;
            if (Choice.Kind == ChoiceKind.Plan)
            {
                switch (b)
                {
                    case ChoiceButton.Text: OpenChat(); return;
                    case ChoiceButton.Yes: ResolvePlan(true, 0); break;
                    case ChoiceButton.No: ResolvePlan(false, 0); break;
                    case ChoiceButton.Trust:
                        var s = RimlingMod.Settings;
                        ResolvePlan(true, s != null ? s.TrustMinutesClamped : 5);
                        break;
                }
            }
            else if (Choice.Kind == ChoiceKind.Offer && (b == ChoiceButton.Yes || b == ChoiceButton.No))
            {
                var o = Choice.TakeOffer();
                offerOpen = Choice.HasOffer;
                if (o != null)
                {
                    if (b == ChoiceButton.Yes)
                    {
                        Mind.React(CreatureMood.Happy, 1.5f, now, "sparkle");
                        RunOfferCallback(o.OnYes, "offer yes");
                    }
                    else
                    {
                        Sfx("pop");
                        RunOfferCallback(o.OnNo, "offer no");
                    }
                    offerOpen = Choice.HasOffer;
                }
            }
            Choice.Refresh(now);   // gone (or the next card) right away
        }

        // trustMinutes > 0: "Allow all X min" (PlanBroker only grants the time trust for Rimling's own cards).
        void ResolvePlan(bool accept, int trustMinutes)
        {
            var p = PlanBroker.Current;
            try
            {
                if (trustMinutes > 0) PlanBroker.Resolve(accept, trustMinutes);
                else PlanBroker.Resolve(accept);
            }
            catch (Exception e) { CreatureLog.Error("plan resolve", e); }
            float now = Now;
            if (accept) Mind.React(CreatureMood.Happy, 1.5f, now, "sparkle");
            else Sfx("pop");
            if (accept && p != null && p.TrustMinutesGranted > 0)
                ShowBubbleInternal("Rimling.Creature.TrustGranted".Translate(p.TrustMinutesGranted), 5f);
        }

        // Ends "allow all for X minutes" (right-click menu).
        public void RevokeTrust()
        {
            try { PlanBroker.RevokeTrust(); } catch (Exception e) { CreatureLog.Error("revoke trust", e); }
            Sfx("pop");
            ShowBubbleInternal("Rimling.Creature.TrustRevoked".Translate(), 4f);
        }

        public string AnnoyedLine() => ("Rimling.Creature.Annoyed" + CreatureRng.Range(1, 4)).Translate();

        // ================= actions (menu, clicks) =================
        // Click on the creature: closes the chat only when the player can actually see and use it. A chat hidden
        // behind a page or modal dialog (an absorbInputAroundWindow window above it) is brought up instead.
        public void ToggleChat()
        {
            var chat = RimlingServices.Chat;
            if (chat == null) { ShowBubbleInternal("Rimling.Creature.ChatUnavailable".Translate(), 4f); return; }
            bool open = false;
            try { open = chat.IsOpen; } catch (Exception e) { CreatureLog.Error("chat state", e); }
            if (open && !ChatCovered())
            {
                try { chat.Close(); } catch (Exception e) { CreatureLog.Error("chat close", e); }
                return;
            }
            OpenChat();
        }

        // Opens the chat (or brings an open one forward) with the cursor in the input field.
        public void OpenChat()
        {
            var chat = RimlingServices.Chat;
            if (chat == null) { ShowBubbleInternal("Rimling.Creature.ChatUnavailable".Translate(), 4f); return; }
            try { chat.FocusInput(); } catch (Exception e) { CreatureLog.Error("chat open", e); }
        }

        // The chat window is open but a window that absorbs input (page, modal dialog) lies above it in the stack,
        // so it can neither be seen properly nor used (WindowStack.GetsInput). The chat window lives in the UI
        // module, so it is found by its type name.
        static bool ChatCovered()
        {
            try
            {
                var ws = Find.WindowStack;
                if (ws == null) return false;
                for (int i = ws.Count - 1; i >= 0; i--)
                {
                    var w = ws[i];
                    if (w != null && w.GetType().Name == "Window_RimlingChat") return !ws.GetsInput(w);
                }
            }
            catch (Exception e) { CreatureLog.Error("chat covered", e); }
            return false;
        }

        public void StartListening()
        {
            var voice = RimlingServices.Voice;
            if (voice == null) return;
            try
            {
                if (Mind.Sleeping) Mind.WakeUp(Now, true);
                voice.StartListening();
                // Only when the microphone really started; otherwise the voice module has just explained why not.
                if (voice.IsListening) ShowBubbleInternal("Rimling.Creature.ListeningHint".Translate(), 6f);
            }
            catch (Exception e) { CreatureLog.Error("start listening", e); }
        }

        public void StopListening()
        {
            try { RimlingServices.Voice?.StopListeningAndSubmit(); }
            catch (Exception e) { CreatureLog.Error("stop listening", e); }
        }

        public void StopAutopilot()
        {
            var s = RimlingMod.Settings;
            if (s != null && s.mode == CompanionMode.Autopilot)
            {
                s.mode = CompanionMode.OnDemand;
                RimlingMod.SaveSettings();
            }
            if (Mind.ExplicitActivity == CreatureActivity.Autopilot) Mind.ExplicitActivity = CreatureActivity.Idle;
            try { RimlingServices.Brain?.StopTemporaryAutopilot(); } catch (Exception e) { CreatureLog.Error("stop temporary autopilot", e); }
            try { RimlingServices.Brain?.Cancel(); } catch (Exception e) { CreatureLog.Error("brain cancel", e); }
            Sfx("pop");
            ShowBubbleInternal("Rimling.Creature.AutopilotOff".Translate(), 4f);
        }

        public void SetMode(CompanionMode mode)
        {
            var s = RimlingMod.Settings;
            if (s == null) return;
            var before = s.mode;
            s.mode = mode;
            RimlingMod.SaveSettings();
            if (before == CompanionMode.Autopilot && mode != CompanionMode.Autopilot)
            {
                try { RimlingServices.Brain?.Cancel(); } catch (Exception e) { CreatureLog.Error("brain cancel", e); }
            }
            Mind.React(CreatureMood.Happy, 1.5f, Now, "sparkle", false);
            ShowBubbleInternal(("Rimling.Creature.ModeSet" + mode).Translate(), 6f);
        }

        public void ToggleSleep()
        {
            float now = Now;
            if (Mind.Sleeping) WakeUp();
            else { Mind.ExplicitActivity = CreatureActivity.Idle; Mind.FallAsleep(now, true); }
        }

        public void ChangeSkin(string defName)
        {
            var s = RimlingMod.Settings;
            if (s == null || string.IsNullOrEmpty(defName)) return;
            s.skin = defName;
            RimlingMod.SaveSettings();
            ReloadSkin();
            SyncSkin(s);
            float now = Now;
            Anim.TriggerPop(now);
            Mind.React(CreatureMood.Happy, 2f, now, "sparkle");
            string label = Skin?.Def != null ? Skin.Def.LabelCap.ToString() : defName;
            ShowBubbleInternal("Rimling.Creature.SkinHello".Translate(label), 4f);
        }

        public void HideForSession()
        {
            sessionHidden = true;
            Bubble.Dismiss();
            try { Messages.Message("Rimling.Creature.HiddenMessage".Translate(), MessageTypeDefOf.NeutralEvent, false); }
            catch (Exception e) { CreatureLog.Error("hide message", e); }
        }

        public void OpenSettings()
        {
            if (RimlingMod.Instance == null) return;
            Find.WindowStack?.Add(new Dialog_ModSettings(RimlingMod.Instance));
        }

        public void OnSignal(GameSignal sig)
        {
            try { Mind.OnSignal(sig, Now); } catch (Exception e) { CreatureLog.Error("signal", e); }
        }

        public void OnGameChanged()
        {
            Emotes.Clear();
            if (Bubble.IsHint) Bubble.Dismiss();
            // an offer belongs to the game it was made in (trade, raid, quest): it lapses as a "no"
            var o = Choice.TakeOffer();
            offerOpen = Choice.HasOffer;
            if (o != null) RunOfferCallback(o.OnNo, "offer no (game changed)");
            Motion.CancelPress();
            UiOccupancy.Compute(true);
        }

        // Sound effects via the Voice module (null-safe, throttled per id).
        public void Sfx(string id)
        {
            var voice = RimlingServices.Voice;
            if (voice == null || string.IsNullOrEmpty(id) || !shown) return;   // a hidden creature stays silent
            float now = Now;
            if (sfxLast.TryGetValue(id, out var last) && now - last < 0.15f) return;
            sfxLast[id] = now;
            try { voice.PlaySfx(id); } catch (Exception e) { CreatureLog.Error("sfx " + id, e); }
        }

        // ================= cached UI strings =================
        struct Texts { public string tooltip, stop, stopTip; }

        Texts Tr()
        {
            var lang = LanguageDatabase.activeLanguage;
            if (txtTooltip == null || !ReferenceEquals(lang, textLang))
            {
                textLang = lang;
                txtTooltip = "Rimling.Creature.Tooltip".Translate();
                txtStop = "Rimling.Creature.Stop".Translate();
                txtStopTip = "Rimling.Creature.StopTip".Translate();
                stopTipTempMinutes = -1;
                chipMeasured = false;
            }
            return new Texts { tooltip = txtTooltip, stop = txtStop, stopTip = txtStopTip };
        }

        // STOP chip tooltip; for a temporary autopilot ("take over for a while") with the minutes left.
        string stopTipTemp;
        int stopTipTempMinutes = -1;

        string StopTip()
        {
            var t = Tr();
            var s = RimlingMod.Settings;
            bool temp = Mind.TempAutopilot && (s == null || s.mode != CompanionMode.Autopilot);
            if (!temp) return t.stopTip;
            int minutes = MinutesLeft(Mind.TempAutopilotSecondsLeft);
            if (stopTipTemp == null || minutes != stopTipTempMinutes)
            {
                stopTipTempMinutes = minutes;
                stopTipTemp = "Rimling.Creature.StopTipTemp".Translate(minutes);
            }
            return stopTipTemp;
        }

        // Whole minutes left, rounded up (at least 1 while anything is left).
        public static int MinutesLeft(double seconds) => seconds <= 0.0 ? 0 : Math.Max(1, (int)Math.Ceiling(seconds / 60.0));
    }
}
