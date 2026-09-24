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
            RimlingMainThread.CaptureMainThread();
            RimlingRuntime.Ensure();
            ToolRegistry.RegisterMetaTools();
            Type[] types;
            try { types = typeof(RimlingBootstrap).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            startupTypes = types
                .Select(t => new { t, a = t.GetCustomAttribute<RimlingStartupAttribute>() })
                .Where(x => x.a != null).OrderBy(x => x.a.Order).ThenBy(x => x.t.FullName).Select(x => x.t).ToList();
            foreach (var t in startupTypes)
            {
                try { t.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null); RLog.Debug("started " + t.Name); }
                catch (Exception e) { RLog.Error("module " + t.Name + " failed to start: " + (e.InnerException ?? e)); }
            }
            RimlingRuntime.OnQuit += ShutdownAll;
            RLog.Msg("ready (" + startupTypes.Count + " modules, " + ToolRegistry.All.Count() + " tools).");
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
            if (drawSettings == null) { Widgets.Label(inRect, "Rimling settings UI missing."); return; }
            try { drawSettings.Invoke(null, new object[] { inRect, s }); }
            catch (Exception e) { RLog.Exception("settings ui", e); }
        }
    }
}
