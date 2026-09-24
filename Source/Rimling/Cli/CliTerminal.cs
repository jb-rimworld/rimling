using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Rimling.Core;

namespace Rimling.Cli
{
    // Opens a visible terminal window that runs a CLI command, so the player can sign in with the
    // CLI's own prompts (used for agy, which has no login subcommand, and as a fallback).
    // The window uses the player's normal environment (real HOME); Rimling never types anything into it.
    public static class CliTerminal
    {
        public static bool Open(string exe, IList<string> args, out string error)
        {
            error = null;
            try
            {
                string tmp = Path.GetTempPath();
                if (CliPaths.IsWindows)
                {
                    string script = Path.Combine(tmp, "rimling-signin.cmd");
                    var sb = new StringBuilder("@echo off\r\n");
                    sb.Append(CliArgs.CmdQuote(exe));
                    if (args != null) foreach (var a in args) sb.Append(' ').Append(CliArgs.CmdQuote(a));
                    sb.Append("\r\necho.\r\npause\r\n");
                    File.WriteAllText(script, sb.ToString(), Encoding.ASCII);
                    string cmd = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "cmd.exe");
                    // `start "" <script>`: the first quoted argument is the window title (empty here).
                    return Detached(cmd, new List<string> { "/d", "/c", "start", "", script }, out error);
                }

                string scriptDir = NewPrivateDir(tmp, out error);
                if (scriptDir == null) return false;
                string sh = Path.Combine(scriptDir, CliPaths.IsMac ? "rimling-signin.command" : "rimling-signin.sh");
                var body = new StringBuilder("#!/bin/sh\ncd \"$HOME\"\n");
                body.Append(CliArgs.ShellQuote(exe));
                if (args != null) foreach (var a in args) body.Append(' ').Append(CliArgs.ShellQuote(a));
                body.Append("\necho\necho \"Rimling: you can close this window now.\"\n");
                if (!CliPaths.IsMac) body.Append("sleep 600\n");
                var bytes = CliPaths.Utf8NoBom.GetBytes(body.ToString());
                using (var fs = new FileStream(sh, FileMode.CreateNew, FileAccess.Write)) fs.Write(bytes, 0, bytes.Length);
                if (!CliPosix.Chmod(sh, Convert.ToInt32("700", 8))) { error = "could not make the sign-in script runnable"; return false; }

                if (CliPaths.IsMac)
                {
                    var r = CliProcess.Run("/usr/bin/open", new List<string> { "-a", "Terminal", sh }, tmp, CliEnv.Basic(), 15000, trackForQuit: false);
                    if (r.ExitCode == 0) return true;
                    error = CliErrors.Short(r.Stderr + " " + r.Error);
                    return false;
                }

                // Linux: first terminal emulator that exists.
                var env = CliEnv.ForBinary(exe);
                var tries = new List<string[]>
                {
                    new[] { "x-terminal-emulator", "-e" }, new[] { "gnome-terminal", "--" }, new[] { "konsole", "-e" },
                    new[] { "xfce4-terminal", "-x" }, new[] { "kitty", "" }, new[] { "alacritty", "-e" }, new[] { "xterm", "-e" },
                };
                foreach (var t in tries)
                {
                    string path = null;
                    foreach (var dir in new[] { "/usr/bin", "/usr/local/bin", "/bin", "/snap/bin" })
                        if (File.Exists(Path.Combine(dir, t[0]))) { path = Path.Combine(dir, t[0]); break; }
                    if (path == null) continue;
                    var a = new List<string>();
                    if (t[1].Length > 0) a.Add(t[1]);
                    a.Add("/bin/sh");
                    a.Add(sh);
                    if (Detached(path, a, out error, env)) return true;
                }
                error = error ?? "no terminal program found";
                return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        static readonly object dirGate = new object();
        static readonly List<KeyValuePair<string, DateTime>> oldDirs = new List<KeyValuePair<string, DateTime>>();

        // A fresh folder with an unguessable name that only the current user can open (0700). /tmp is shared on
        // Linux: with a fixed file name another account could plant or swap the script between writing and running.
        // Folders of earlier sign-ins are removed once they are old enough that their terminal has read the script.
        static string NewPrivateDir(string tmp, out string error)
        {
            error = null;
            lock (dirGate)
            {
                for (int i = oldDirs.Count - 1; i >= 0; i--)
                {
                    if (DateTime.UtcNow - oldDirs[i].Value < TimeSpan.FromMinutes(15)) continue;
                    try { Directory.Delete(oldDirs[i].Key, true); } catch (Exception) { }
                    oldDirs.RemoveAt(i);
                }
            }
            var rnd = new byte[16];
            for (int attempt = 0; attempt < 5; attempt++)
            {
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rnd);
                string dir = Path.Combine(tmp, "rimling-signin-" + BitConverter.ToString(rnd).Replace("-", "").ToLowerInvariant());
                if (Directory.Exists(dir) || File.Exists(dir)) continue;
                Directory.CreateDirectory(dir);
                if (!CliPosix.Chmod(dir, Convert.ToInt32("700", 8)))
                {
                    try { Directory.Delete(dir, true); } catch (Exception) { }
                    error = "could not protect the sign-in folder";
                    return null;
                }
                lock (dirGate) oldDirs.Add(new KeyValuePair<string, DateTime>(dir, DateTime.UtcNow));
                return dir;
            }
            error = "could not create the sign-in folder";
            return null;
        }

        // Starts a program without redirects and without waiting (the player's window is not ours to kill).
        static bool Detached(string exe, IList<string> args, out string error, IDictionary<string, string> env = null)
        {
            error = null;
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = false,
                    WorkingDirectory = CliPaths.UserHome,
                    Arguments = CliArgs.Join(args),
                };
                if (env != null)
                {
                    psi.EnvironmentVariables.Clear();
                    foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
                }
                var p = Process.Start(psi);
                try { p?.Dispose(); } catch (Exception) { }
                return p != null;
            }
            catch (Exception e)
            {
                error = e.Message;
                RLog.Debug("cli: terminal " + exe + " failed: " + e.Message);
                return false;
            }
        }
    }
}
