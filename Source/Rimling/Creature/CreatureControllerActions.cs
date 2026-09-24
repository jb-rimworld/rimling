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
        public bool CanFlee => !Mind.Sleeping && !Mind.ChatOpen && !Mind.Listening && !Motion.Docked;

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

        public string AnnoyedLine() => ("Rimling.Creature.Annoyed" + CreatureRng.Range(1, 4)).Translate();

        // ================= actions (menu, clicks) =================
        public void ToggleChat()
        {
            var chat = RimlingServices.Chat;
            if (chat == null) { ShowBubbleInternal("Rimling.Creature.ChatUnavailable".Translate(), 4f); return; }
            try { chat.Toggle(); } catch (Exception e) { CreatureLog.Error("chat toggle", e); }
        }

        public void OpenChat()
        {
            var chat = RimlingServices.Chat;
            if (chat == null) { ShowBubbleInternal("Rimling.Creature.ChatUnavailable".Translate(), 4f); return; }
            try { chat.Open(); } catch (Exception e) { CreatureLog.Error("chat open", e); }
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
        struct Texts { public string tooltip, stop, stopTip, planHint; }

        Texts Tr()
        {
            var lang = LanguageDatabase.activeLanguage;
            if (txtTooltip == null || !ReferenceEquals(lang, textLang))
            {
                textLang = lang;
                txtTooltip = "Rimling.Creature.Tooltip".Translate();
                txtStop = "Rimling.Creature.Stop".Translate();
                txtStopTip = "Rimling.Creature.StopTip".Translate();
                txtPlanHint = "Rimling.Creature.PlanHint".Translate();
                chipMeasured = false;
            }
            return new Texts { tooltip = txtTooltip, stop = txtStop, stopTip = txtStopTip, planHint = txtPlanHint };
        }
    }
}
