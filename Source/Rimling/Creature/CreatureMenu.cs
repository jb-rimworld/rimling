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
                    canListen = !listening && voice.CanListen(out _);
                }
                catch (Exception e) { CreatureLog.Error("voice menu", e); }
                if (listening) opts.Add(Opt("Rimling.Creature.MenuStopListening".Translate(), c.StopListening));
                else if (canListen) opts.Add(Opt("Rimling.Creature.MenuTalk".Translate(), c.StartListening));
            }

            opts.Add(Opt("Rimling.Creature.MenuMode".Translate(), () => OpenModeMenu(c)));
            if (s.mode == CompanionMode.Autopilot)
                opts.Add(Opt("Rimling.Creature.MenuStopAutopilot".Translate(), c.StopAutopilot));
            opts.Add(c.Mind.Sleeping
                ? Opt("Rimling.Creature.MenuWake".Translate(), c.WakeUp)
                : Opt("Rimling.Creature.MenuSleep".Translate(), c.ToggleSleep));
            if (DefDatabase<CompanionSkinDef>.DefCount > 1)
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

        static void OpenSkinMenu(CreatureController c)
        {
            var s = RimlingMod.Settings;
            if (s == null) return;
            var opts = new List<FloatMenuOption>();
            var all = DefDatabase<CompanionSkinDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                var def = all[i];
                bool current = def.defName == s.skin;
                var o = new FloatMenuOption(def.LabelCap, Safe(() => { if (!current) c.ChangeSkin(def.defName); }),
                    current ? Widgets.CheckboxOnTex : BaseContent.ClearTex, Color.white);
                if (!string.IsNullOrEmpty(def.description)) o.tooltip = def.description;
                opts.Add(o);
            }
            Find.WindowStack?.Add(new FloatMenu(opts));
        }

        static FloatMenuOption Opt(string label, Action action) => new FloatMenuOption(label, Safe(action));

        static Action Safe(Action action) => () =>
        {
            try { action(); }
            catch (Exception e) { CreatureLog.Error("menu action", e); }
        };
    }
}
