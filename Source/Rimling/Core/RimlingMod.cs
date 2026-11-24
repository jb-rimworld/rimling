using System;
using System.Linq;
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
            // Class by class on every game version: one target that changed in this game version cannot stop the others.
            PatchClassByClass();
            RLog.Msg("A small creature stirs. (v" + typeof(RimlingMod).Assembly.GetName().Version + ")");
        }

        static void PatchClassByClass()
        {
            Type[] types;
            try { types = AccessTools.GetTypesFromAssembly(Assembly.GetExecutingAssembly()).ToArray(); }
            catch (Exception e)
            {
                StartupReport.Fail(StartupReport.AreaPatch, "(type scan)", e);
                RLog.Warn("Harmony patching could not scan the mod: " + e.Message);
                return;
            }
            foreach (var t in types)
            {
                try { if (t.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue; }
                catch { continue; }
                try
                {
                    var patched = Harmony.CreateClassProcessor(t).Patch();
                    StartupReport.PatchApplied(t.Name, patched?.Count ?? 0);
                }
                catch (Exception e)
                {
                    StartupReport.Fail(StartupReport.AreaPatch, t.Name, e);
                    RLog.Warn("Harmony patch " + t.Name + " skipped on RimWorld " + Compat.GameCompat.GameVersion + ": " + e.Message);
                }
            }
            int ok = StartupReport.Count(StartupReport.AreaPatch, true), bad = StartupReport.Count(StartupReport.AreaPatch, false);
            RLog.Msg("patches: " + ok + " of " + (ok + bad) + " patch classes applied (" + StartupReport.PatchMethodsApplied + " methods)" +
                     (bad > 0 ? "; " + bad + " skipped, see the Advanced tab of the settings" : "") + ".");
        }

        public override string SettingsCategory() => "Rimling";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            // Implemented by the UI module (Rimling.UI.SettingsUI.Draw(Rect, RimlingSettings)); resolved lazily.
            // Whatever goes wrong while starting or drawing, the player gets a page that says so (and can copy a report).
            try
            {
                RimlingBootstrap.DrawSettings(inRect, Settings);
            }
            catch (Exception e)
            {
                StartupFailurePage.Note("settings window", e);
                try { StartupFailurePage.Draw(inRect, Settings); } catch { }
            }
        }

        // Settings go through RimWorld's global Scribe. While a save loads (on the long-event thread), is written, or
        // a map is generated, Scribe belongs to the game: writing our settings then would force-stop the game's
        // load/save and mix both files. Such writes are remembered and done once the game is idle again
        // (RimlingRuntime's slow update); calls from worker threads are always deferred to the main thread.
        static volatile bool pendingSave;

        public static bool SavePending => pendingSave;

        public static void SaveSettings()
        {
            if (!RimlingMainThread.IsMainThread || !CanWriteSettingsNow()) { pendingSave = true; return; }
            pendingSave = false;
            try { Instance?.WriteSettings(); } catch (Exception e) { RLog.Exception("save settings", e); }
        }

        // MAIN THREAD. Writes a deferred save as soon as nothing else uses Scribe.
        internal static void FlushPendingSave()
        {
            if (!pendingSave || !RimlingMainThread.IsMainThread || !CanWriteSettingsNow()) return;
            SaveSettings();
        }

        static bool CanWriteSettingsNow()
        {
            try { return Scribe.mode == LoadSaveMode.Inactive && !LongEventHandler.AnyEventNowOrWaiting; }
            catch { return false; }
        }
    }
}
