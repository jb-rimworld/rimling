using System;
using System.Collections.Generic;
using System.Linq;

namespace Rimling.Core
{
    // What happened while Rimling started: which Harmony patch classes applied or were skipped, which modules
    // started, which of the core start-up steps failed. Written once at start-up, read by the settings page
    // ("Status" section on the Advanced tab), the failure page and the support report. Never holds secrets.
    public static class StartupReport
    {
        public const string AreaCore = "core";
        public const string AreaPatch = "patch";
        public const string AreaModule = "module";

        public sealed class Item
        {
            public string Area;
            public string Name;
            public bool Ok;
            public string Detail;      // exception message (one line, already shortened) when !Ok; for patches: patched method count
        }

        static readonly List<Item> items = new List<Item>();
        static readonly object gate = new object();

        public static int PatchMethodsApplied { get; private set; }

        public static void Add(string area, string name, bool ok, string detail = null)
        {
            lock (gate) items.Add(new Item { Area = area, Name = name ?? "?", Ok = ok, Detail = detail });
        }

        public static void Fail(string area, string name, Exception e)
        {
            var root = e is System.Reflection.TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            Add(area, name, false, OneLine(root));
        }

        public static void PatchApplied(string cls, int methods)
        {
            lock (gate) PatchMethodsApplied += methods;
            Add(AreaPatch, cls, true, methods.ToString());
        }

        static string OneLine(Exception e)
        {
            if (e == null) return "";
            string t = e.GetType().Name + ": " + (e.Message ?? "");
            t = t.Replace("\r", " ").Replace("\n", " ");
            return t.Length > 220 ? t.Substring(0, 220) + "..." : t;
        }

        public static List<Item> Snapshot(string area = null)
        {
            lock (gate) return items.Where(i => area == null || i.Area == area).ToList();
        }

        public static int Count(string area, bool ok)
        {
            lock (gate) return items.Count(i => i.Area == area && i.Ok == ok);
        }

        // A core start-up step (not a single module or patch) failed: Rimling is only partly alive.
        public static bool CoreFailed
        {
            get { lock (gate) return items.Any(i => i.Area == AreaCore && !i.Ok); }
        }

        public static bool AnyProblem
        {
            get { lock (gate) return items.Any(i => !i.Ok); }
        }
    }
}
