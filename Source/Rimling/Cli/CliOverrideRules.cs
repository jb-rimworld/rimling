using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Rimling.Cli
{
    // State of the manual "Program path" field for one program.
    // None = empty or meant for another program, Ok = points at a file, Missing = nothing there any more,
    // Stale = Windows Store install folder of an older version although a newer one sits next to it.
    public enum CliOverrideState { None, Ok, Missing, Stale }

    // Pure rules for the path override (no game types, so the local checks can run them).
    public static class CliOverrideRules
    {
        public const string StoreFolder = "WindowsApps";

        public static string Clean(string raw)
        {
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().Trim('"');
        }

        // The file the override stands for: a file, or a folder holding the program. Null when there is none.
        public static string Resolve(string o, string home, bool windows, IEnumerable<string> names,
            Func<string, bool> isFile, Func<string, bool> dirExists)
        {
            try
            {
                if (o.StartsWith("~", StringComparison.Ordinal)) o = home + o.Substring(1);
                if (isFile(o)) return o;
                if (dirExists(o))
                {
                    foreach (var name in names)
                    {
                        string p = Path.Combine(o, name);
                        if (isFile(p)) return p;
                    }
                }
                if (windows && Path.GetExtension(o) == "")
                    foreach (var ext in new[] { ".exe", ".cmd" }) if (isFile(o + ext)) return o + ext;
            }
            catch (Exception) { }
            return null;
        }

        // "C:\Program Files\WindowsApps\OpenAI.Codex_26.1.2.0_x64__abc\app\codex.exe" → root up to and
        // including WindowsApps, and the package folder name. Both separators are accepted.
        public static bool TryStorePackage(string path, out string root, out string package)
        {
            root = package = null;
            if (string.IsNullOrEmpty(path)) return false;
            string[] parts = path.Split('\\', '/');
            for (int i = 0; i + 1 < parts.Length; i++)
            {
                if (!string.Equals(parts[i], StoreFolder, StringComparison.OrdinalIgnoreCase)) continue;
                package = parts[i + 1];
                if (package.Length == 0) return false;
                root = string.Join(path.Contains("\\") ? "\\" : "/", parts.Take(i + 1).ToArray());
                return true;
            }
            return false;
        }

        // "OpenAI.Codex_26.1.2.0_x64__abc" → family "OpenAI.Codex", version 26.1.2.0.
        public static bool TryParsePackage(string folder, out string family, out Version version)
        {
            family = null; version = null;
            if (string.IsNullOrEmpty(folder)) return false;
            string[] p = folder.Split('_');
            if (p.Length < 2 || p[0].Length == 0) return false;
            if (!Version.TryParse(p[1], out version)) return false;
            family = p[0];
            return true;
        }

        // Package folders of one family, newest version first.
        public static List<string> NewestFirst(IEnumerable<string> folders, string family)
        {
            var list = new List<KeyValuePair<string, Version>>();
            foreach (var f in folders ?? Enumerable.Empty<string>())
            {
                if (TryParsePackage(f, out var fam, out var v) && string.Equals(fam, family, StringComparison.OrdinalIgnoreCase))
                    list.Add(new KeyValuePair<string, Version>(f, v));
            }
            return list.OrderByDescending(x => x.Value).Select(x => x.Key).ToList();
        }

        // True when the path lies in a versioned Store folder and a newer one of the same family exists.
        public static bool IsStale(string resolved, IEnumerable<string> siblingFolders)
        {
            if (!TryStorePackage(resolved, out _, out string pkg)) return false;
            if (!TryParsePackage(pkg, out var fam, out var ver)) return false;
            foreach (var s in siblingFolders ?? Enumerable.Empty<string>())
                if (TryParsePackage(s, out var f2, out var v2) && string.Equals(f2, fam, StringComparison.OrdinalIgnoreCase) && v2 > ver) return true;
            return false;
        }

        public static CliOverrideState Classify(string cleaned, string resolved, bool stale)
        {
            if (cleaned == null) return CliOverrideState.None;
            if (resolved == null) return CliOverrideState.Missing;
            return stale ? CliOverrideState.Stale : CliOverrideState.Ok;
        }

        // Words for the support report; never the path.
        public static string Word(CliOverrideState s)
        {
            switch (s)
            {
                case CliOverrideState.Ok: return "ok";
                case CliOverrideState.Missing: return "missing";
                case CliOverrideState.Stale: return "stale";
                default: return "none";
            }
        }
    }
}
