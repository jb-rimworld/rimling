using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Cli
{
    // Finds the CLI binaries from a GUI-launched game (PATH is only /usr/bin:/bin:/usr/sbin:/sbin there).
    // Order (research/cli-motors.md §D): settings override → known install locations → app bundles
    // → login shell (zsh/bash -l, then -il) on macOS/Linux, `where` on Windows. Results are cached.
    public static class CliLocator
    {
        static readonly object gate = new object();
        static readonly Dictionary<CliKind, string> cache = new Dictionary<CliKind, string>();
        static readonly HashSet<CliKind> shellSearched = new HashSet<CliKind>();
        static readonly HashSet<CliKind> searching = new HashSet<CliKind>();
        static volatile string shellPath;
        static volatile bool pathProbed;

        // PATH as seen by the player's login shell (null until a shell probe ran).
        public static string ShellPath => shellPath;

        public static string OverrideFor(CliKind k)
        {
            var s = RimlingMod.Settings;
            if (s == null || s.cliKind != k || string.IsNullOrWhiteSpace(s.cliPathOverride)) return null;
            return s.cliPathOverride.Trim().Trim('"');
        }

        // True when the player entered a path for this CLI that does not exist.
        public static bool OverrideInvalid(CliKind k)
        {
            return OverrideState(k, out _) == CliOverrideState.Missing;
        }

        // State of the "Program path" field; `resolved` is the file it points at (Ok/Stale). Cached for 2 s
        // because the settings window asks every frame. A Missing or Stale path is logged once per distinct path.
        static readonly Dictionary<string, KeyValuePair<DateTime, KeyValuePair<CliOverrideState, string>>> stateCache =
            new Dictionary<string, KeyValuePair<DateTime, KeyValuePair<CliOverrideState, string>>>();
        static readonly HashSet<string> warnedPaths = new HashSet<string>();

        public static CliOverrideState OverrideState(CliKind k, out string resolved)
        {
            resolved = null;
            string o = OverrideFor(k);
            if (o == null) return CliOverrideState.None;
            string key = k + "|" + o;
            lock (gate)
            {
                if (stateCache.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.Key).TotalSeconds < 2)
                {
                    resolved = hit.Value.Value;
                    return hit.Value.Key;
                }
            }
            string r = ResolveOverride(o, k);
            bool stale = r != null && CliPaths.IsWindows && IsStaleStore(r);
            var st = CliOverrideRules.Classify(o, r, stale);
            bool first;
            lock (gate)
            {
                stateCache[key] = new KeyValuePair<DateTime, KeyValuePair<CliOverrideState, string>>(DateTime.UtcNow, new KeyValuePair<CliOverrideState, string>(st, r));
                first = (st == CliOverrideState.Missing || st == CliOverrideState.Stale) && warnedPaths.Add(st + "|" + key);
            }
            if (first)
                RLog.Warn("cli: the program path entered for " + CliKinds.Binary(k) + " is " + CliOverrideRules.Word(st) + " (" + o + ")"
                    + (st == CliOverrideState.Missing ? "; ignoring it and searching for the program instead" : "; a newer install exists next to it"));
            resolved = r;
            return st;
        }

        static bool IsStaleStore(string resolved)
        {
            try
            {
                if (!CliOverrideRules.TryStorePackage(resolved, out string root, out _) || !Directory.Exists(root)) return false;
                var names = Directory.GetDirectories(root).Select(Path.GetFileName).ToList();
                return CliOverrideRules.IsStale(resolved, names);
            }
            catch (Exception) { return false; }
        }

        public static bool ShellSearchDone(CliKind k) { lock (gate) return shellSearched.Contains(k); }

        public static void Forget(CliKind k)
        {
            lock (gate) { cache.Remove(k); shellSearched.Remove(k); stateCache.Clear(); }
        }

        // Cheap: override + cache + known file locations. Safe on the main thread.
        public static string FindQuick(CliKind k)
        {
            string o = OverrideFor(k);
            if (o != null)
            {
                string r = ResolveOverride(o, k);
                if (r != null) return r;
            }
            lock (gate)
            {
                if (cache.TryGetValue(k, out var c) && c != null && File.Exists(c)) return c;
            }
            foreach (var cand in Candidates(k))
            {
                if (IsFile(cand))
                {
                    lock (gate) cache[k] = cand;
                    return cand;
                }
            }
            return null;
        }

        // Full search including the login shell. WORKER THREAD (may spawn shells, up to ~12 s).
        public static string Find(CliKind k, bool refresh = false)
        {
            if (refresh) Forget(k);
            string quick = FindQuick(k);
            if (quick != null)
            {
                // Once per game: learn the login shell's PATH (node-based installs need `node` on PATH).
                if (!CliPaths.IsWindows && !pathProbed && !RimlingMainThread.IsMainThread)
                {
                    pathProbed = true;
                    ProbeShell(CliKinds.Binary(k), out _);
                }
                return quick;
            }
            if (RimlingMainThread.IsMainThread) return null;
            lock (gate) { if (shellSearched.Contains(k)) return null; }
            string found = CliPaths.IsWindows ? WhereWindows(CliKinds.Binary(k)) : SearchShell(CliKinds.Binary(k));
            lock (gate)
            {
                shellSearched.Add(k);
                if (found != null) cache[k] = found;
            }
            if (found != null) RLog.Debug("cli: found " + CliKinds.Binary(k) + " via shell: " + found);
            return found;
        }

        public static void FindInBackground(CliKind k)
        {
            lock (gate)
            {
                if (searching.Contains(k)) return;
                searching.Add(k);
            }
            Task.Run(() =>
            {
                try { Find(k); }
                catch (Exception e) { RLog.Exception("cli: locate", e); }
                finally { lock (gate) searching.Remove(k); }
            });
        }

        static string ResolveOverride(string o, CliKind k)
        {
            return CliOverrideRules.Resolve(o, CliPaths.UserHome, CliPaths.IsWindows, Names(CliKinds.Binary(k)),
                IsFile, p => { try { return Directory.Exists(p); } catch (Exception) { return false; } });
        }

        static bool IsFile(string p)
        {
            try { return !string.IsNullOrEmpty(p) && File.Exists(p); } catch (Exception) { return false; }
        }

        static IEnumerable<string> Names(string bin)
        {
            if (CliPaths.IsWindows) { yield return bin + ".exe"; yield return bin + ".cmd"; yield return bin + ".bat"; }
            else yield return bin;
        }

        static IEnumerable<string> Candidates(CliKind k)
        {
            string bin = CliKinds.Binary(k);
            string home = CliPaths.UserHome;
            var dirs = new List<string>();
            if (CliPaths.IsWindows)
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                dirs.Add(Path.Combine(home, ".local", "bin"));
                if (!string.IsNullOrEmpty(appData)) dirs.Add(Path.Combine(appData, "npm"));
                if (!string.IsNullOrEmpty(local))
                {
                    dirs.Add(Path.Combine(local, "Programs", bin));
                    dirs.Add(Path.Combine(local, "Microsoft", "WinGet", "Links"));
                }
                dirs.Add(Path.Combine(home, ".bun", "bin"));
                foreach (var d in dirs) foreach (var n in Names(bin)) yield return Path.Combine(d, n);
                if (!string.IsNullOrEmpty(local))
                {
                    string programs = Path.Combine(local, "Programs");
                    string[] sub = new string[0];
                    try { if (Directory.Exists(programs)) sub = Directory.GetDirectories(programs); } catch (Exception) { }
                    foreach (var d in sub) yield return Path.Combine(d, bin + ".exe");
                }
                if (k == CliKind.Codex)
                {
                    // Microsoft Store install of Codex. UNVERIFIED on a real Windows machine: the folder name
                    // (OpenAI.Codex_<version>_x64__<publisher>) and the layout below it are best guesses, so
                    // several likely sub-paths are tried. Listing WindowsApps may be denied: then `where` finds it.
                    foreach (var f in StoreCandidates(bin)) yield return f;
                    // Per-user app execution alias (always points at the installed version).
                    if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Microsoft", "WindowsApps", bin + ".exe");
                }
                yield break;
            }

            yield return Path.Combine(home, ".local/bin", bin);
            yield return "/opt/homebrew/bin/" + bin;
            yield return "/usr/local/bin/" + bin;
            yield return Path.Combine(home, ".npm-global/bin", bin);
            yield return Path.Combine(home, ".bun/bin", bin);
            yield return Path.Combine(home, ".volta/bin", bin);
            if (CliKinds.UsesClaudeBinary(k)) yield return Path.Combine(home, ".claude/local", bin);
            yield return "/usr/bin/" + bin;
            if (CliPaths.IsLinux) yield return "/snap/bin/" + bin;
            if (CliPaths.IsMac)
            {
                if (CliKinds.UsesClaudeBinary(k))
                {
                    // Claude Desktop bundles its own Claude Code (research §D), newest version first.
                    string d = Path.Combine(home, "Library/Application Support/Claude/claude-code");
                    List<string> vers = new List<string>();
                    try { if (Directory.Exists(d)) vers = Directory.GetDirectories(d).ToList(); } catch (Exception) { }
                    foreach (var v in vers.OrderByDescending(v => ParseVersion(Path.GetFileName(v))))
                        yield return Path.Combine(v, "claude.app/Contents/MacOS/claude");
                }
                if (k == CliKind.Codex) yield return "/Applications/ChatGPT.app/Contents/Resources/codex";
            }
        }

        static IEnumerable<string> StoreCandidates(string bin)
        {
            var result = new List<string>();
            try
            {
                string pf = Environment.GetEnvironmentVariable("ProgramFiles");
                if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (string.IsNullOrEmpty(pf)) return result;
                string root = Path.Combine(pf, CliOverrideRules.StoreFolder);
                if (!Directory.Exists(root)) return result;
                var names = Directory.GetDirectories(root).Select(Path.GetFileName).ToList();
                foreach (var pkg in CliOverrideRules.NewestFirst(names, "OpenAI.Codex"))
                {
                    string d = Path.Combine(root, pkg);
                    result.Add(Path.Combine(d, "app", "resources", bin + ".exe"));
                    result.Add(Path.Combine(d, "app", bin + ".exe"));
                    result.Add(Path.Combine(d, "resources", bin + ".exe"));
                    result.Add(Path.Combine(d, bin + ".exe"));
                }
            }
            catch (Exception) { }
            return result;
        }

        static Version ParseVersion(string s)
        {
            if (s != null)
            {
                int cut = s.IndexOfAny(new[] { '-', '+' });
                if (cut > 0) s = s.Substring(0, cut);
                if (Version.TryParse(s, out var v)) return v;
            }
            return new Version(0, 0);
        }

        // ---------------- login shell (macOS / Linux) ----------------

        const string BinMarker = "__RIMLING_BIN__";
        const string PathMarker = "__RIMLING_PATH__";

        static string SearchShell(string bin)
        {
            pathProbed = true;
            // -l reads .zprofile/.bash_profile (verified for ~/.local/bin); -il also reads .zshrc/.bashrc (nvm & co.).
            foreach (var mode in new[] { "-l", "-il" })
                foreach (var sh in Shells())
                {
                    string r = RunProbe(sh, mode, bin, out _);
                    if (r != null) return r;
                }
            return null;
        }

        static void ProbeShell(string bin, out string found)
        {
            found = null;
            foreach (var sh in Shells())
            {
                found = RunProbe(sh, "-l", bin, out bool ran);
                if (ran) return;
            }
        }

        static List<string> Shells()
        {
            var list = new List<string>();
            string env = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrEmpty(env) && (env.EndsWith("/zsh", StringComparison.Ordinal) || env.EndsWith("/bash", StringComparison.Ordinal)) && File.Exists(env)) list.Add(env);
            foreach (var s in new[] { "/bin/zsh", "/usr/bin/zsh", "/bin/bash", "/usr/bin/bash" })
                if (File.Exists(s) && !list.Contains(s)) list.Add(s);
            return list;
        }

        // Runs `<shell> -l locate.sh <bin>` in cli-work (script file + relative name: no spaces in argv).
        static readonly object probeGate = new object();

        static string RunProbe(string shell, string mode, string bin, out bool ran)
        {
            lock (probeGate) return RunProbeLocked(shell, mode, bin, out ran);
        }

        static string RunProbeLocked(string shell, string mode, string bin, out bool ran)
        {
            ran = false;
            try
            {
                string dir = CliPaths.CliWorkRoot;
                string script = Path.Combine(dir, "locate.sh");
                CliPaths.WriteText(script,
                    "p=\"$(command -v \"$1\" 2>/dev/null)\"\n" +
                    "printf '" + BinMarker + "%s\\n' \"$p\"\n" +
                    "printf '" + PathMarker + "%s\\n' \"$PATH\"\n");
                var r = CliProcess.Run(shell, new List<string> { mode, "locate.sh", bin }, dir, CliEnv.Basic(), 6000);
                string foundBin = null;
                foreach (var raw in (r.Stdout ?? "").Split('\n'))
                {
                    string line = raw.Trim('\r');
                    int i = line.IndexOf(PathMarker, StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        ran = true;
                        string p = line.Substring(i + PathMarker.Length).Trim();
                        if (p.Length > 0 && (shellPath == null || p.Length > shellPath.Length)) shellPath = p;
                        continue;
                    }
                    i = line.IndexOf(BinMarker, StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        string b = line.Substring(i + BinMarker.Length).Trim();
                        if (b.StartsWith("/", StringComparison.Ordinal) && File.Exists(b)) foundBin = b;
                    }
                }
                return foundBin;
            }
            catch (Exception e)
            {
                RLog.Debug("cli: shell probe " + shell + " failed: " + e.Message);
                return null;
            }
        }

        // ---------------- Windows ----------------

        static string WhereWindows(string bin)
        {
            try
            {
                string where = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "where.exe");
                var r = CliProcess.Run(where, new List<string> { bin }, CliPaths.UserHome, CliEnv.ForBinary(null), 6000);
                var lines = (r.Stdout ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && File.Exists(l)).ToList();
                return lines.FirstOrDefault(l => l.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    ?? lines.FirstOrDefault(l => l.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                    ?? lines.FirstOrDefault();
            }
            catch (Exception) { return null; }
        }
    }
}
