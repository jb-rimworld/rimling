using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    // Starts all modules once defs are loaded: every static class marked [RimlingStartup(order)]
    // gets its `public static void Init()` called (ascending order); `Shutdown()` on quit (descending).
    [StaticConstructorOnStartup]
    public static class RimlingBootstrap
    {
        static List<Type> startupTypes = new List<Type>();
        static MethodInfo drawSettings;

        static RimlingBootstrap()
        {
            // A type initializer that throws stays broken for the whole session (every later access throws again,
            // including the settings window). So nothing in here may escape: each step reports and carries on.
            Step("main thread", () => RimlingMainThread.CaptureMainThread());
            Step("runtime", () => RimlingRuntime.Ensure());
            Step("tool registry", () => ToolRegistry.RegisterMetaTools());
            Type[] types = new Type[0];
            try
            {
                try { types = typeof(RimlingBootstrap).Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                startupTypes = types
                    .Select(t => new { t, a = t.GetCustomAttribute<RimlingStartupAttribute>() })
                    .Where(x => x.a != null).OrderBy(x => x.a.Order).ThenBy(x => x.t.FullName).Select(x => x.t).ToList();
            }
            catch (Exception e) { StartupReport.Fail(StartupReport.AreaCore, "module list", e); RLog.Error("module list failed: " + e); }
            foreach (var t in startupTypes)
            {
                try
                {
                    t.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                    StartupReport.Add(StartupReport.AreaModule, t.Name, true);
                    RLog.Debug("started " + t.Name);
                }
                catch (Exception e)
                {
                    StartupReport.Fail(StartupReport.AreaModule, t.Name, e);
                    RLog.Error("module " + t.Name + " failed to start: " + (e.InnerException ?? e));
                }
            }
            Step("shutdown hook", () => RimlingRuntime.OnQuit += ShutdownAll);
            try { RLog.Msg("ready (" + startupTypes.Count + " modules, " + ToolRegistry.All.Count() + " tools)."); }
            catch (Exception e) { RLog.Warn("ready message failed: " + e.Message); }
        }

        static void Step(string name, Action a)
        {
            try { a(); StartupReport.Add(StartupReport.AreaCore, name, true); }
            catch (Exception e) { StartupReport.Fail(StartupReport.AreaCore, name, e); RLog.Error("start-up step '" + name + "' failed: " + e); }
        }

        static void ShutdownAll()
        {
            for (int i = startupTypes.Count - 1; i >= 0; i--)
            {
                try { startupTypes[i].GetMethod("Shutdown", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null); }
                catch (Exception e) { RLog.Exception("shutdown " + startupTypes[i].Name, e); }
            }
            try { LlmBackends.ShutdownAll(); } catch { }
        }

        public static void DrawSettings(Rect inRect, RimlingSettings s)
        {
            if (drawSettings == null)
                drawSettings = typeof(RimlingBootstrap).Assembly.GetType("Rimling.UI.SettingsUI")?.GetMethod("Draw", BindingFlags.Public | BindingFlags.Static);
            if (drawSettings == null) { StartupFailurePage.Note("settings ui missing", new MissingMemberException("Rimling.UI.SettingsUI.Draw")); StartupFailurePage.Draw(inRect, s); return; }
            try { drawSettings.Invoke(null, new object[] { inRect, s }); }
            catch (Exception e)
            {
                // Logged once, not every frame; the page tells the player what is wrong and offers the report.
                StartupFailurePage.Note("settings ui", e.InnerException ?? e);
                StartupFailurePage.Draw(inRect, s);
            }
        }
    }
}
