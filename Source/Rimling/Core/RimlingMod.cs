using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    public class RimlingMod : Mod
    {
        public static RimlingMod Instance;
        public static RimlingSettings Settings;
        public static Harmony Harmony;
        public static new ModContentPack Content;

        public RimlingMod(ModContentPack content) : base(content)
        {
            Instance = this;
            Content = content;
            Settings = GetSettings<RimlingSettings>();
            Harmony = new Harmony("juliusberger00.rimling");
            try { Harmony.PatchAll(Assembly.GetExecutingAssembly()); }
            catch (Exception e) { RLog.Error("Harmony patching failed: " + e); }
            RLog.Msg("A small creature stirs. (v" + typeof(RimlingMod).Assembly.GetName().Version + ")");
        }

        public override string SettingsCategory() => "Rimling";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            // Implemented by the UI module (Rimling.UI.SettingsUI.Draw(Rect, RimlingSettings)); resolved lazily.
            RimlingBootstrap.DrawSettings(inRect, Settings);
        }

        public static void SaveSettings() { try { Instance?.WriteSettings(); } catch (Exception e) { RLog.Exception("save settings", e); } }
    }
}
