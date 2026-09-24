using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace Rimling.Cli
{
    // Child-process environments.
    // macOS/Linux: a minimal environment like the live-verified `env -i HOME USER LOGNAME PATH TMPDIR LANG`
    // (research/cli-motors.md §E). This also keeps Steam's DYLD_*/LD_PRELOAD overlay injection away from
    // the CLIs. PATH = binary dir + login-shell PATH + common install dirs (node-based installs need `node`).
    // Windows: inherit everything (SystemRoot, APPDATA, ... are required) and extend PATH.
    public static class CliEnv
    {
        static readonly string[] Passthrough =
        {
            "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "no_proxy", "NO_PROXY", "all_proxy", "ALL_PROXY",
            "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR", "CLAUDE_CONFIG_DIR", "CODEX_HOME",
            "DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR", "SHELL",
        };
        static readonly string[] XdgDirs = { "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME" };

        // privateHome: agy runs with its own HOME; then XDG dirs must not redirect it back to the real home.
        public static Dictionary<string, string> ForBinary(string exe, string privateHome = null)
        {
            var e = new Dictionary<string, string>(StringComparer.Ordinal);
            if (CliPaths.IsWindows)
            {
                foreach (DictionaryEntry kv in Environment.GetEnvironmentVariables())
                {
                    string k = kv.Key as string;
                    if (string.IsNullOrEmpty(k) || string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) continue;
                    e[k] = kv.Value as string ?? "";
                }
                e["PATH"] = BuildPath(exe, ';');
                if (privateHome != null) { e["USERPROFILE"] = privateHome; e["HOME"] = privateHome; }
            }
            else
            {
                string user = Environment.UserName ?? "";
                e["HOME"] = privateHome ?? CliPaths.UserHome;
                e["USER"] = user;
                e["LOGNAME"] = user;
                e["PATH"] = BuildPath(exe, ':');
                string tmp = Environment.GetEnvironmentVariable("TMPDIR");
                if (string.IsNullOrEmpty(tmp)) tmp = Path.GetTempPath();
                e["TMPDIR"] = tmp;
                string lang = Environment.GetEnvironmentVariable("LANG");
                e["LANG"] = !string.IsNullOrEmpty(lang) && lang.IndexOf("UTF-8", StringComparison.OrdinalIgnoreCase) >= 0 ? lang : "en_US.UTF-8";
                foreach (var k in Passthrough) Copy(e, k);
                if (privateHome == null) foreach (var k in XdgDirs) Copy(e, k);
            }
            e["NO_COLOR"] = "1";
            return e;
        }

        // Minimal environment for helper tools (shell probes, ps, kill, chmod).
        public static Dictionary<string, string> Basic()
        {
            if (CliPaths.IsWindows) return ForBinary(null);
            var e = new Dictionary<string, string>(StringComparer.Ordinal);
            string user = Environment.UserName ?? "";
            e["HOME"] = CliPaths.UserHome;
            e["USER"] = user;
            e["LOGNAME"] = user;
            e["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";
            string tmp = Environment.GetEnvironmentVariable("TMPDIR");
            e["TMPDIR"] = string.IsNullOrEmpty(tmp) ? Path.GetTempPath() : tmp;
            e["LANG"] = "en_US.UTF-8";
            Copy(e, "SHELL");
            return e;
        }

        static void Copy(Dictionary<string, string> e, string key)
        {
            string v = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(v)) e[key] = v;
        }

        public static string BuildPath(string exe, char sep)
        {
            var parts = new List<string>();
            void Add(string d)
            {
                if (string.IsNullOrEmpty(d)) return;
                foreach (var p in parts) if (string.Equals(p, d, CliPaths.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
                parts.Add(d);
            }
            try { if (!string.IsNullOrEmpty(exe)) Add(Path.GetDirectoryName(exe)); } catch (Exception) { }
            string home = CliPaths.UserHome;
            if (CliPaths.IsWindows)
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(appData)) Add(Path.Combine(appData, "npm"));
                Add(Path.Combine(home, ".local", "bin"));
                Add(Path.Combine(home, ".bun", "bin"));
                string cur = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var d in cur.Split(';')) Add(d.Trim());
            }
            else
            {
                string shellPath = CliLocator.ShellPath;
                if (!string.IsNullOrEmpty(shellPath)) foreach (var d in shellPath.Split(':')) Add(d.Trim());
                Add(Path.Combine(home, ".local/bin"));
                Add("/opt/homebrew/bin");
                Add("/usr/local/bin");
                Add(Path.Combine(home, ".npm-global/bin"));
                Add(Path.Combine(home, ".bun/bin"));
                Add(Path.Combine(home, ".volta/bin"));
                Add("/usr/bin");
                Add("/bin");
                Add("/usr/sbin");
                Add("/sbin");
            }
            return string.Join(sep.ToString(), parts.ToArray());
        }
    }
}
