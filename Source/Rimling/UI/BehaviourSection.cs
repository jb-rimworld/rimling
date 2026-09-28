using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // When Rimling speaks up, whether it asks before changing things, what it may do, its personality and its help
    // offers. Shared by the setup assistant (steps "How Rimling behaves" / "Personality and look") and the settings
    // tab "Behaviour".
    public static class BehaviourSection
    {
        public enum PermissionLevel { WatchOnly, Help, Cheat, CheatDestructive }

        static string personaBuffer;

        public static PermissionLevel Level(RimlingSettings s)
        {
            if (s.allowDestructive && (int)s.maxTier >= (int)ToolTier.Cheat) return PermissionLevel.CheatDestructive;
            switch (s.maxTier)
            {
                case ToolTier.Observe: return PermissionLevel.WatchOnly;
                case ToolTier.Help: return PermissionLevel.Help;
                default: return PermissionLevel.Cheat;
            }
        }

        public static void SetLevel(RimlingSettings s, PermissionLevel p)
        {
            switch (p)
            {
                case PermissionLevel.WatchOnly: s.maxTier = ToolTier.Observe; s.allowDestructive = false; break;
                case PermissionLevel.Help: s.maxTier = ToolTier.Help; s.allowDestructive = false; break;
                case PermissionLevel.Cheat: s.maxTier = ToolTier.Cheat; s.allowDestructive = false; break;
                case PermissionLevel.CheatDestructive: s.maxTier = ToolTier.Destructive; s.allowDestructive = true; break;
            }
            SettingsApplier.MarkSave();
        }

        // ---------------- when does Rimling speak up (behaviour mode) ----------------
        public static void DrawMode(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.ModeTitle"));
            Note(l, T("Rimling.UI.S2.Mode.Intro"));
            foreach (CompanionMode m in Enum.GetValues(typeof(CompanionMode)))
            {
                // Same path as the creature's menu: Autopilot asks first, leaving it stops a running autopilot turn.
                if (l.RadioButton(ModeLabel(m), s.mode == m, 8f) && s.mode != m) RequestMode(s, m);
                Note(l, "      " + ModeDesc(m));
                Note(l, "      " + T("Rimling.UI.S2.Mode." + m + ".Example"), DimGrey);
            }
        }

        // ---------------- should Rimling ask first (approval mode) ----------------
        static readonly ApprovalMode[] ApprovalOrder = { ApprovalMode.AlwaysAsk, ApprovalMode.Auto, ApprovalMode.AlwaysAllow };

        public static void DrawApproval(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            SubHeader(l, T("Rimling.UI.S2.Approval.Title"));
            Note(l, T("Rimling.UI.S2.Approval.Intro"));
            foreach (var a in ApprovalOrder)
            {
                if (l.RadioButton(T("Rimling.UI.S2.Approval." + a), s.approvalMode == a, 8f) && s.approvalMode != a)
                {
                    s.approvalMode = a;
                    SettingsApplier.MarkSave();
                }
                Note(l, "      " + T("Rimling.UI.S2.Approval." + a + ".Desc"));
            }
            if (s.mode == CompanionMode.Autopilot) Note(l, T("Rimling.UI.S2.Approval.AutopilotNote"), Accent);

            // "Allow all for X minutes" on a plan card.
            int cur = s.trustMinutesDefault;
            int nv = IntSlider(l, T("Rimling.UI.S2.Approval.Trust", Mathf.Clamp(cur, 1, 120)), cur, 1, 60);
            if (nv != cur) s.trustMinutesDefault = nv;
            Note(l, T("Rimling.UI.S2.Approval.TrustNote"));
            if (!wizard) DrawTrustState(l);
        }

        static void DrawTrustState(Listing_Standard l)
        {
            double left = 0;
            try { left = PlanBroker.TrustSecondsLeft; } catch (Exception e) { UiLog.Warn("trust state", e); }
            if (left <= 0) return;
            var r = l.GetRect(28f);
            Text.Anchor = TextAnchor.MiddleLeft;
            LabelColored(new Rect(r.x, r.y, r.width - 170f, r.height), T("Rimling.UI.S2.Approval.TrustActive", MinutesLeft(left)), Warn);
            Text.Anchor = TextAnchor.UpperLeft;
            if (Widgets.ButtonText(new Rect(r.xMax - 160f, r.y, 160f, 26f), T("Rimling.UI.S2.Approval.TrustEnd")))
            {
                try { PlanBroker.RevokeTrust(); } catch (Exception e) { UiLog.Warn("revoke trust", e); }
            }
        }

        // ---------------- what is Rimling allowed to do ----------------
        public static void DrawPermissions(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.PermTitle"));
            var cur = Level(s);
            foreach (PermissionLevel p in Enum.GetValues(typeof(PermissionLevel)))
            {
                Color c = p == PermissionLevel.Cheat ? CheatYellow : p == PermissionLevel.CheatDestructive ? DestructiveRed : Color.white;
                GUI.color = c;
                bool clicked = l.RadioButton(T("Rimling.UI.Perm." + p), cur == p, 8f);
                GUI.color = Color.white;
                if (clicked && cur != p)
                {
                    if (p == PermissionLevel.CheatDestructive)
                    {
                        var pp = p;
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(T("Rimling.UI.Perm.DestructiveConfirm"), () => SetLevel(s, pp), true, T("Rimling.UI.Perm.CheatDestructive")));
                    }
                    else SetLevel(s, p);
                }
                Note(l, "      " + T("Rimling.UI.Perm." + p + ".Desc"));
            }
            Note(l, T("Rimling.UI.Perm.Note"));

            // Looking at the screen (screenshot tool).
            l.Gap(4f);
            Toggle(l, T("Rimling.UI.S2.Vision"), ref s.visionEnabled, T("Rimling.UI.S2.Vision.Note"));
            Note(l, "      " + T("Rimling.UI.S2.Vision.Note"));
        }

        // ---------------- personality presets ----------------
        public static void DrawPersonality(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.PersonaTitle"));
            Note(l, T("Rimling.UI.S2.Personality.Intro"));
            var ids = RimlingSettings.PersonalityIds;
            string current = s.EffectivePersonality();
            const float gap = 8f;
            float w = (l.ColumnWidth - gap) / 2f;
            for (int i = 0; i < ids.Length; i += 2)
            {
                string a = ids[i];
                string b = i + 1 < ids.Length ? ids[i + 1] : null;
                float h = CardHeight(PersonalityLabel(a), PersonalityDesc(a), w);
                if (b != null) h = Mathf.Max(h, CardHeight(PersonalityLabel(b), PersonalityDesc(b), w));
                var row = l.GetRect(h);
                PersonalityCard(new Rect(row.x, row.y, w, h), s, a, current);
                if (b != null) PersonalityCard(new Rect(row.x + w + gap, row.y, w, h), s, b, current);
                l.Gap(gap);
            }

            if (current == "sneaky")
            {
                Toggle(l, T("Rimling.UI.S2.Personality.Sneaky"), ref s.allowSneakyActions, T("Rimling.UI.S2.Personality.SneakyNote"));
                Note(l, "      " + T("Rimling.UI.S2.Personality.SneakyNote"));
                if (s.allowSneakyActions && (int)s.maxTier < (int)ToolTier.Cheat)
                    Note(l, "      " + T("Rimling.UI.S2.Personality.SneakyNeedsCheat", T("Rimling.UI.Perm.Cheat")), Warn);
            }
        }

        static void PersonalityCard(Rect r, RimlingSettings s, string id, string current)
        {
            bool sel = id == current;
            if (Card(r, PersonalityLabel(id), PersonalityDesc(id), sel) && !sel)
            {
                s.personality = id;
                SettingsApplier.MarkSave();
                try { RimlingServices.Creature?.React(CreatureMood.Happy, 1.5f); } catch (Exception e) { UiLog.Warn("personality react", e); }
            }
        }

        // ---------------- help offers + temporary autopilot ----------------
        public static void DrawOffers(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            SubHeader(l, T("Rimling.UI.S2.Offers.Title"));
            Note(l, T("Rimling.UI.S2.Offers.Intro"));
            Toggle(l, T("Rimling.UI.S2.Offers.Trade"), ref s.offerHelpInTrade, null);
            Toggle(l, T("Rimling.UI.S2.Offers.Combat"), ref s.offerHelpInCombat, null);
            Toggle(l, T("Rimling.UI.S2.Offers.Quests"), ref s.offerHelpInQuests, null);
            if (wizard) return;

            SubHeader(l, T("Rimling.UI.S2.TempAuto.Title"));
            float curMin = s.tempAutopilotDefaultMinutes;
            float nm = FloatSlider(l, T("Rimling.UI.S2.TempAuto.Minutes", Mathf.RoundToInt(Mathf.Clamp(curMin, 1f, 240f))), curMin, 1f, 240f, 1f);
            if (Math.Abs(nm - curMin) > 0.001f) s.tempAutopilotDefaultMinutes = nm;
            Note(l, T("Rimling.UI.S2.TempAuto.Note"));

            var brain = RimlingServices.Brain;
            bool active = false; float left = 0f;
            try { if (brain != null) { active = brain.TemporaryAutopilotActive; left = brain.TemporaryAutopilotSecondsLeft; } }
            catch (Exception e) { UiLog.Warn("temp autopilot state", e); }
            if (active)
            {
                var r = l.GetRect(28f);
                Text.Anchor = TextAnchor.MiddleLeft;
                LabelColored(new Rect(r.x, r.y, r.width - 190f, r.height), T("Rimling.UI.S2.TempAuto.Active", MinutesLeft(left)), Warn);
                Text.Anchor = TextAnchor.UpperLeft;
                if (Widgets.ButtonText(new Rect(r.xMax - 180f, r.y, 180f, 26f), T("Rimling.UI.S2.TempAuto.Stop")))
                {
                    try { brain.StopTemporaryAutopilot(); } catch (Exception e) { UiLog.Warn("stop temp autopilot", e); }
                }
            }
        }

        // Settings only: tuning for the modes, persona text and conversation length.
        public static void DrawAdvanced(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.CuriousTitle"));
            s.curiousMaxWakesPerDay = IntSlider(l, T("Rimling.UI.Behaviour.CuriousWakes", s.curiousMaxWakesPerDay), s.curiousMaxWakesPerDay, 1, 30);
            s.curiousMinGapSeconds = FloatSlider(l, T("Rimling.UI.Behaviour.CuriousGap", Mathf.RoundToInt(s.curiousMinGapSeconds)), s.curiousMinGapSeconds, 20f, 900f, 10f);
            s.curiousMinSeverity = IntSlider(l, T("Rimling.UI.Behaviour.CuriousSeverity", T("Rimling.UI.Severity." + Mathf.Clamp(s.curiousMinSeverity, 1, 3))), s.curiousMinSeverity, 1, 3);

            SubHeader(l, T("Rimling.UI.Behaviour.RandomTitle"));
            s.randomMinutes = FloatSlider(l, T("Rimling.UI.Behaviour.RandomMinutes", Mathf.RoundToInt(s.randomMinutes)), s.randomMinutes, 2f, 90f, 1f);

            SubHeader(l, T("Rimling.UI.Behaviour.AutopilotTitle"));
            Note(l, T("Rimling.UI.Behaviour.AgentEffortNote"));
            foreach (string level in new[] { "low", "medium", "high", "max" })
                if (l.RadioButton(T("Rimling.UI.Behaviour.AgentEffort." + level), s.agentEffort == level) && s.agentEffort != level)
                { s.agentEffort = level; SettingsApplier.MarkSave(); }
            Toggle(l, T("Rimling.UI.Behaviour.EffortCadence"), ref s.autopilotEffortCadence, null);
            var profile = EffortProfile.ForSettings(s);
            Note(l, T("Rimling.UI.Behaviour.EffectiveEffort", profile.Level, profile.WakeIntervalSeconds));
            if (!s.autopilotEffortCadence)
                s.autopilotSeconds = FloatSlider(l, T("Rimling.UI.Behaviour.AutopilotSeconds", Mathf.RoundToInt(s.autopilotSeconds)), s.autopilotSeconds, EffortProfile.MinWakeIntervalSeconds, 900f, 5f);
            bool pause = s.autopilotPauseOnThreat;
            l.CheckboxLabeled(T("Rimling.UI.Behaviour.AutopilotPause"), ref pause);
            if (pause != s.autopilotPauseOnThreat) { s.autopilotPauseOnThreat = pause; SettingsApplier.MarkSave(); }
            bool whilePaused = s.autopilotWhilePaused;
            l.CheckboxLabeled(T("Rimling.UI.Behaviour.AutopilotWhilePaused"), ref whilePaused);
            if (whilePaused != s.autopilotWhilePaused) { s.autopilotWhilePaused = whilePaused; SettingsApplier.MarkSave(); }
            bool asp = s.autopilotAutoSpeed; l.CheckboxLabeled(T("Rimling.UI.Behaviour.AutopilotAutoSpeed"), ref asp);
            if (asp != s.autopilotAutoSpeed) { s.autopilotAutoSpeed = asp; SettingsApplier.MarkSave(); }
            bool cheats = s.autopilotAllowCheats;
            l.CheckboxLabeled(T("Rimling.UI.Behaviour.AutopilotCheats"), ref cheats, T("Rimling.UI.Behaviour.AutopilotCheatsTip"));
            if (cheats != s.autopilotAllowCheats) { s.autopilotAllowCheats = cheats; SettingsApplier.MarkSave(); }
            SubHeader(l, T("Rimling.UI.Behaviour.ResearchTitle"));
            bool rp = s.researchPopupToLetter; l.CheckboxLabeled(T("Rimling.UI.Behaviour.ResearchPopup"), ref rp);
            if (rp != s.researchPopupToLetter) { s.researchPopupToLetter = rp; SettingsApplier.MarkSave(); }
            bool ra = s.researchAutoPick; l.CheckboxLabeled(T("Rimling.UI.Behaviour.ResearchAutoPick"), ref ra);
            if (ra != s.researchAutoPick) { s.researchAutoPick = ra; SettingsApplier.MarkSave(); }
            bool rq = s.researchQueueUi; l.CheckboxLabeled(T("Rimling.UI.Behaviour.ResearchQueueUi"), ref rq);
            if (rq != s.researchQueueUi) { s.researchQueueUi = rq; SettingsApplier.MarkSave(); }
            s.autopilotSaveMinutes = FloatSlider(l, s.autopilotSaveMinutes <= 0f ? T("Rimling.UI.Behaviour.AutopilotSaveOff") : T("Rimling.UI.Behaviour.AutopilotSave", Mathf.RoundToInt(s.autopilotSaveMinutes)), s.autopilotSaveMinutes, 0f, 120f, 5f);
            s.autopilotCapUsdPerHour = FloatSlider(l, T("Rimling.UI.Behaviour.AutopilotCap", FormatDollars(s.autopilotCapUsdPerHour)), s.autopilotCapUsdPerHour, 0.05f, 5f, 0.05f);
            Note(l, T("Rimling.UI.Behaviour.AutopilotNote"));

            SubHeader(l, T("Rimling.UI.S2.Personality.ExtraTitle"));
            Note(l, T("Rimling.UI.Behaviour.PersonaNote"));
            if (personaBuffer == null) personaBuffer = s.personaOverride ?? "";
            var pr = l.GetRect(72f);
            string np = Widgets.TextArea(pr, personaBuffer);
            if (np != personaBuffer)
            {
                personaBuffer = np.Length > 1500 ? np.Substring(0, 1500) : np;
                s.personaOverride = personaBuffer;
                SettingsApplier.MarkSave();
            }
            l.Gap(4f);

            SubHeader(l, T("Rimling.UI.Behaviour.TalkTitle"));
            Note(l, T("Rimling.UI.Behaviour.AgentLoopNote"));
        }

        public static void ResetBuffers() { personaBuffer = null; }

        static void Toggle(Listing_Standard l, string label, ref bool value, string tip)
        {
            bool v = value;
            l.CheckboxLabeled(label, ref v, tip);
            if (v != value) { value = v; SettingsApplier.MarkSave(); }
        }

        // The slider hands back the value unchanged unless the player drags it; only a real change is stored
        // (opening the tab must never rewrite a setting).
        static int IntSlider(Listing_Standard l, string label, int value, int min, int max)
        {
            float f = l.SliderLabeled(label, value, min, max, 0.55f);
            if (f == value) return value;
            int nv = Mathf.Clamp(Mathf.RoundToInt(f), min, max);
            if (nv != value) SettingsApplier.MarkSave();
            return nv;
        }

        static float FloatSlider(Listing_Standard l, string label, float value, float min, float max, float step)
        {
            float f = l.SliderLabeled(label, value, min, max, 0.55f);
            if (f == value) return value;
            f = Mathf.Clamp(Mathf.Round(f / step) * step, min, max);
            if (Math.Abs(f - value) > step * 0.01f) SettingsApplier.MarkSave();
            return f;
        }
    }
}
