using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Rimling.Core;

namespace Rimling.Cli
{
    // chmod/symlink for the private agy HOME. P/Invoke first (no process, no quoting),
    // /bin/chmod and /bin/ln as fallback (relative paths + working directory, so no spaces in argv).
    public static class CliPosix
    {
        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "chmod", SetLastError = true)] static extern int chmod_mac(string path, int mode);
        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)] static extern int chmod_libc(string path, int mode);
        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "symlink", SetLastError = true)] static extern int symlink_mac(string target, string link);
        [DllImport("libc", EntryPoint = "symlink", SetLastError = true)] static extern int symlink_libc(string target, string link);

        public static bool Chmod(string path, int mode)
        {
            if (CliPaths.IsWindows) return true;
            try
            {
                int rc = CliPaths.IsMac ? chmod_mac(path, mode) : chmod_libc(path, mode);
                if (rc == 0) return true;
            }
            catch (Exception) { }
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

        static string Short(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 200 ? s.Substring(0, 200) : s;
        }
    }
}
