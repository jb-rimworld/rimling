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
#if RW16
            try { Harmony.PatchAll(Assembly.GetExecutingAssembly()); }
            catch (Exception e) { RLog.Error("Harmony patching failed: " + e); }
#else
            // Older game versions: patch class by class, so one target that differs in this version cannot stop the others.
            foreach (var t in AccessTools.GetTypesFromAssembly(Assembly.GetExecutingAssembly()))
            {
                if (t.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
                try { Harmony.CreateClassProcessor(t).Patch(); }
                catch (Exception e) { RLog.Warn("Harmony patch " + t.Name + " skipped on RimWorld " + Compat.GameCompat.GameVersion + ": " + e.Message); }
            }
#endif
            RLog.Msg("A small creature stirs. (v" + typeof(RimlingMod).Assembly.GetName().Version + ")");
        }

        public override string SettingsCategory() => "Rimling";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            // Implemented by the UI module (Rimling.UI.SettingsUI.Draw(Rect, RimlingSettings)); resolved lazily.
            RimlingBootstrap.DrawSettings(inRect, Settings);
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
