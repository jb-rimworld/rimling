using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Rimling.Voice
{
    // Runs an external program (WORKER THREAD) with timeout + cancellation, capturing stdout/stderr.
    // Used by SystemTts (macOS `say`, Windows PowerShell, Linux espeak-ng). Never uses a shell, so arguments
    // are not glob-expanded; callers quote paths themselves.
    public static class ProcessRunner
    {
        public sealed class Result
        {
            public int ExitCode = -1;
            public string StdOut = "", StdErr = "";
            public bool TimedOut, Cancelled;
            public string Error;
            public bool Ok => Error == null && !TimedOut && !Cancelled && ExitCode == 0;
        }

        public static Result Run(string file, string args, int timeoutMs, CancellationToken cancel)
        {
            var res = new Result();
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            try
            {
                var psi = new ProcessStartInfo(file, args ?? "")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = false,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
                    if (!p.Start()) { res.Error = "could not start " + file; return res; }
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    var sw = Stopwatch.StartNew();
                    while (!p.WaitForExit(100))
                    {
                        if (cancel.IsCancellationRequested) { res.Cancelled = true; Kill(p); break; }
                        if (sw.ElapsedMilliseconds > timeoutMs) { res.TimedOut = true; Kill(p); break; }
                    }
                    if (!res.Cancelled && !res.TimedOut)
                    {
                        try { p.WaitForExit(); } catch { }   // flush async readers
                        res.ExitCode = p.ExitCode;
                    }
                }
            }
            catch (Exception e) { res.Error = e.Message; }
            lock (stdout) res.StdOut = stdout.ToString();
            lock (stderr) res.StdErr = stderr.ToString();
            return res;
        }

        static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.WaitForExit(2000); } catch { }
        }

        // Quotes one argument for Mono/.NET's command-line splitter (Windows rules; Mono uses the same on Unix).
        public static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
                sb.Append('\\', backslashes); backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
