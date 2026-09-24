using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Rimling.Core;

namespace Rimling.Cli
{
    // chmod/symlink for the private agy HOME, kill/getpgid for CLI process groups. P/Invoke first (no process,
    // no quoting), /bin/chmod, /bin/ln and /bin/kill as fallback (relative paths + working directory, so no
    // spaces in argv).
    public static class CliPosix
    {
        public const int SigKill = 9; // same number on macOS and Linux

        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "chmod", SetLastError = true)] static extern int chmod_mac(string path, int mode);
        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)] static extern int chmod_libc(string path, int mode);
        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "symlink", SetLastError = true)] static extern int symlink_mac(string target, string link);
        [DllImport("libc", EntryPoint = "symlink", SetLastError = true)] static extern int symlink_libc(string target, string link);
        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "kill", SetLastError = true)] static extern int kill_mac(int pid, int sig);
        [DllImport("libc", EntryPoint = "kill", SetLastError = true)] static extern int kill_libc(int pid, int sig);
        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "getpgid", SetLastError = true)] static extern int getpgid_mac(int pid);
        [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)] static extern int getpgid_libc(int pid);

        static volatile bool signalsUnavailable;

        // False when the mode could not be set. On the main thread only the direct call is tried (no helper
        // process); callers then treat the file as unprotected.
        public static bool Chmod(string path, int mode)
        {
            if (CliPaths.IsWindows) return true;
            try
            {
                int rc = CliPaths.IsMac ? chmod_mac(path, mode) : chmod_libc(path, mode);
                if (rc == 0) return true;
            }
            catch (Exception) { }
            if (RimlingMainThread.IsMainThread) return false;
            try
            {
                string dir = Path.GetDirectoryName(path), name = Path.GetFileName(path);
                var r = CliProcess.Run("/bin/chmod", new List<string> { Convert.ToString(mode, 8), name }, dir, CliEnv.Basic(), 5000);
                return r.ExitCode == 0;
            }
            catch (Exception e) { RLog.Exception("cli: chmod", e); return false; }
        }

        public static bool Symlink(string target, string link, out string error)
        {
            error = null;
            if (CliPaths.IsWindows)
            {
                string cmd = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "cmd.exe");
                var r = CliProcess.Run(cmd, new List<string> { "/d", "/c", "mklink", link, target }, Path.GetDirectoryName(link), CliEnv.Basic(), 10000);
                if (r.ExitCode == 0 && File.Exists(link)) return true;
                error = Short(r.Stderr + " " + r.Stdout + " " + r.Error);
                return false;
            }
            try
            {
                int rc = CliPaths.IsMac ? symlink_mac(target, link) : symlink_libc(target, link);
                if (rc == 0) return true;
            }
            catch (Exception) { }
            try
            {
                string dir = Path.GetDirectoryName(link), name = Path.GetFileName(link);
                var r = CliProcess.Run("/bin/ln", new List<string> { "-sfn", target, name }, dir, CliEnv.Basic(), 5000);
                if (r.ExitCode == 0) return true;
                error = Short(r.Stderr + " " + r.Error);
            }
            catch (Exception e) { error = e.Message; }
            return false;
        }

        // kill(2). null: the C library cannot be called from here (callers fall back to /bin/kill).
        // false: nothing was signalled (e.g. no such process or group any more).
        public static bool? Signal(int pid, int sig)
        {
            if (CliPaths.IsWindows || signalsUnavailable) return null;
            try { return (CliPaths.IsMac ? kill_mac(pid, sig) : kill_libc(pid, sig)) == 0; }
            catch (Exception) { signalsUnavailable = true; return null; }
        }

        // Process group of pid (0 = this game), -1 on error, null when the C library cannot be called.
        public static int? GetPgid(int pid)
        {
            if (CliPaths.IsWindows || signalsUnavailable) return null;
            try { return CliPaths.IsMac ? getpgid_mac(pid) : getpgid_libc(pid); }
            catch (Exception) { signalsUnavailable = true; return null; }
        }

        // SIGKILL to every process in group pgid: a CLI started through CliProcessGroup and everything it started.
        // Never pgid <= 1 (kill(-1) would hit every process of the user) and never the game's own group.
        // Worker threads only when the C library is unavailable (then /bin/kill runs as a helper process).
        public static bool KillGroup(int pgid)
        {
            if (CliPaths.IsWindows || pgid <= 1) return false;
            int? mine = GetPgid(0);
            if (mine.HasValue && mine.Value == pgid) return false;
            bool? sent = Signal(-pgid, SigKill);
            if (sent.HasValue) return sent.Value;
            try
            {
                var r = CliProcess.Run("/bin/kill", new List<string> { "-KILL", "--", "-" + pgid }, "/", CliEnv.Basic(), 3000, trackForQuit: false);
                return r.ExitCode == 0;
            }
            catch (Exception) { return false; }
        }

        static string Short(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 200 ? s.Substring(0, 200) : s;
        }
    }
}
