using System;
using System.Linq;
using System.Reflection;
using Rimling.Core;

namespace Rimling.Tools
{
    [RimlingStartup(10)]
    public static class ToolsModule
    {
        public static void Init()
        {
            Type[] types;
            try { types = typeof(ToolsModule).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            foreach (var t in types.Where(t => t.GetCustomAttribute<RimlingToolProviderAttribute>() != null).OrderBy(t => t.FullName))
            {
                try { t.GetMethod("Register", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null); }
                catch (Exception e) { RLog.Error("tool provider " + t.Name + " failed: " + (e.InnerException ?? e)); }
            }
        }
    }
}
