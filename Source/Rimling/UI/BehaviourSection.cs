using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Mode, permissions and confirmation. Shared by wizard step 5 and the settings tab "Behaviour".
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

        public static void DrawMode(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.ModeTitle"));
            foreach (CompanionMode m in Enum.GetValues(typeof(CompanionMode)))
            {
                // Same path as the creature's menu: Autopilot asks first, leaving it stops a running autopilot turn.
                if (l.RadioButton(ModeLabel(m), s.mode == m, 8f) && s.mode != m) RequestMode(s, m);
                Note(l, "      " + ModeDesc(m));
            }
        }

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
        }

        public static void DrawConfirm(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Behaviour.ConfirmTitle"));
            foreach (ConfirmMode c in Enum.GetValues(typeof(ConfirmMode)))
            {
                if (l.RadioButton(T("Rimling.UI.Confirm." + c), s.confirmMode == c, 8f) && s.confirmMode != c) { s.confirmMode = c; SettingsApplier.MarkSave(); }
                Note(l, "      " + T("Rimling.UI.Confirm." + c + ".Desc"));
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
            s.autopilotSeconds = FloatSlider(l, T("Rimling.UI.Behaviour.AutopilotSeconds", Mathf.RoundToInt(s.autopilotSeconds)), s.autopilotSeconds, 20f, 900f, 10f);
            bool pause = s.autopilotPauseOnThreat;
            l.CheckboxLabeled(T("Rimling.UI.Behaviour.AutopilotPause"), ref pause);
            if (pause != s.autopilotPauseOnThreat) { s.autopilotPauseOnThreat = pause; SettingsApplier.MarkSave(); }
            s.autopilotCapUsdPerHour = FloatSlider(l, T("Rimling.UI.Behaviour.AutopilotCap", FormatDollars(s.autopilotCapUsdPerHour)), s.autopilotCapUsdPerHour, 0.05f, 5f, 0.05f);
            Note(l, T("Rimling.UI.Behaviour.AutopilotNote"));

            SubHeader(l, T("Rimling.UI.Behaviour.PersonaTitle"));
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
            // Same range the Brain accepts (2..20, default 14); a value outside is kept until the player drags.
            s.maxRounds = IntSlider(l, T("Rimling.UI.Behaviour.MaxRounds", s.maxRounds), s.maxRounds, 2, 20);
            Note(l, T("Rimling.UI.Behaviour.MaxRoundsNote"));
            s.historyTurns = IntSlider(l, T("Rimling.UI.Behaviour.History", s.historyTurns), s.historyTurns, 2, 40);
            Note(l, T("Rimling.UI.Behaviour.HistoryNote"));
        }

        public static void ResetBuffers() { personaBuffer = null; }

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
