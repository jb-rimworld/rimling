using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Right-click menu of the creature. Sub-menus ("Mode ...", "Change creature ...") open as a second
    // float menu, which is the usual RimWorld pattern. Every action is wrapped so a failing module
    // can never break the menu.
    internal static class CreatureMenu
    {
        static readonly CompanionMode[] Modes = { CompanionMode.OnDemand, CompanionMode.Curious, CompanionMode.Random, CompanionMode.Autopilot };

        public static void Open(CreatureController c)
        {
            var s = RimlingMod.Settings;
            var ws = Find.WindowStack;
            if (s == null || ws == null) return;
            var opts = new List<FloatMenuOption>();

            if (c.Mind.PlanPending) opts.Add(Opt("Rimling.Creature.MenuShowPlan".Translate(), c.OpenChat));
            opts.Add(Opt("Rimling.Creature.MenuChat".Translate(), c.ToggleChat));

            var voice = RimlingServices.Voice;
            if (voice != null)
            {
                bool listening = false, canListen = false;
                try
                {
                    listening = voice.IsListening;
                    // no microphone entry where the microphone is not offered at all (macOS)
                    canListen = !listening && voice.MicrophoneSupportedOnThisPlatform && voice.CanListen(out _);
                }
                catch (Exception e) { CreatureLog.Error("voice menu", e); }
                if (listening) opts.Add(Opt("Rimling.Creature.MenuStopListening".Translate(), c.StopListening));
                else if (canListen) opts.Add(Opt("Rimling.Creature.MenuTalk".Translate(), c.StartListening));
            }

            opts.Add(Opt("Rimling.Creature.MenuMode".Translate(), () => OpenModeMenu(c)));
            if (s.mode == CompanionMode.Autopilot || c.Mind.TempAutopilot)
                opts.Add(Opt("Rimling.Creature.MenuStopAutopilot".Translate(), c.StopAutopilot));
            bool trusted = false;
            double trustLeft = 0.0;
            try { trustLeft = PlanBroker.TrustSecondsLeft; trusted = trustLeft > 0.0; } catch (Exception e) { CreatureLog.Error("trust state", e); }
            if (trusted)
                opts.Add(Opt("Rimling.Creature.MenuRevokeTrust".Translate(CreatureController.MinutesLeft(trustLeft)), c.RevokeTrust));
            opts.Add(c.Mind.Sleeping
                ? Opt("Rimling.Creature.MenuWake".Translate(), c.WakeUp)
                : Opt("Rimling.Creature.MenuSleep".Translate(), c.ToggleSleep));
            if (SkinCount() > 1)
                opts.Add(Opt("Rimling.Creature.MenuSkin".Translate(), () => OpenSkinMenu(c)));
            opts.Add(Opt("Rimling.Creature.MenuHide".Translate(), c.HideForSession));
            if (RimlingMod.Instance != null)
                opts.Add(Opt("Rimling.Creature.MenuSettings".Translate(), c.OpenSettings));

            ws.Add(new FloatMenu(opts));
        }

        static void OpenModeMenu(CreatureController c)
        {
            var s = RimlingMod.Settings;
            if (s == null) return;
            var opts = new List<FloatMenuOption>();
            foreach (var mode in Modes)
            {
                var m = mode;
                bool current = s.mode == m;
                var o = new FloatMenuOption(("Rimling.Creature.Mode" + m).Translate(), Safe(() => ChooseMode(c, m)),
                    current ? Widgets.CheckboxOnTex : BaseContent.ClearTex, Color.white);
                o.tooltip = ("Rimling.Creature.Mode" + m + "Desc").Translate();
                opts.Add(o);
            }
            Find.WindowStack?.Add(new FloatMenu(opts, "Rimling.Creature.MenuModeTitle".Translate()));
        }

        static void ChooseMode(CreatureController c, CompanionMode mode)
        {
            var s = RimlingMod.Settings;
            if (s == null || s.mode == mode) return;
            if (mode == CompanionMode.Autopilot)
            {
                // Autopilot lets Rimling act on its own: ask once, in plain words.
                Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation(
                    "Rimling.Creature.AutopilotConfirm".Translate(), Safe(() => c.SetMode(CompanionMode.Autopilot))));
                return;
            }
            c.SetMode(mode);
        }

        // Every CompanionSkinDef that has a picture (any number: other mods can add more), with its portrait.
        // The current one is shown greyed out as "(that's me)".
        static void OpenSkinMenu(CreatureController c)
        {
            var s = RimlingMod.Settings;
            if (s == null) return;
            var opts = new List<FloatMenuOption>();
            var all = DefDatabase<CompanionSkinDef>.AllDefsListForReading;
            string currentName = c.Skin?.Def != null ? c.Skin.Def.defName : s.skin;
            for (int i = 0; i < all.Count; i++)
            {
                var def = all[i];
                var icon = Portrait(def);
                if (icon == null) continue;
                bool current = def.defName == currentName;
                string label = current ? "Rimling.Creature.SkinCurrent".Translate(def.LabelCap).ToString() : def.LabelCap.ToString();
                Action pick = current ? null : Safe(() => c.ChangeSkin(def.defName));
                var o = new FloatMenuOption(label, pick, icon, Color.white);
                if (!string.IsNullOrEmpty(def.description)) o.tooltip = def.description;
                opts.Add(o);
            }
            if (opts.Count == 0) return;
            Find.WindowStack?.Add(new FloatMenu(opts));
        }

        static int SkinCount()
        {
            int n = 0;
            var all = DefDatabase<CompanionSkinDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++) if (Portrait(all[i]) != null) n++;
            return n;
        }

        // Front picture of a skin (ContentFinder caches it); null when the skin has no pictures.
        static Texture2D Portrait(CompanionSkinDef def)
        {
            string p = def?.texPath?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(p)) return null;
            try { return ContentFinder<Texture2D>.Get(p + "/front", false); } catch { return null; }
        }

        static FloatMenuOption Opt(string label, Action action) => new FloatMenuOption(label, Safe(action));

        static Action Safe(Action action) => () =>
        {
            try { action(); }
            catch (Exception e) { CreatureLog.Error("menu action", e); }
        };
    }
}
