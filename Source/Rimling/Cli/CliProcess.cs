using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // A long-running child process with line-based stdout, drained stderr (ring buffer) and a
    // BOM-free UTF-8 stdin. All live instances are tracked so they can be killed on quit.
    public sealed class CliProcess
    {
        static readonly HashSet<CliProcess> live = new HashSet<CliProcess>();
        static readonly object liveGate = new object();

        public readonly string Label;
        Process proc;
        Stream stdin;
        readonly object writeGate = new object();
        readonly Queue<string> errTail = new Queue<string>();
        readonly object errGate = new object();
        volatile bool outClosed;
        volatile bool stopped;
        string secret;
        Thread errThread;
        int released;
        List<int> knownKids;   // descendants seen while the process was alive (see Stop)

        public int Pid { get; private set; }
        public bool Exited => outClosed || stopped || HasExitedSafe();

        CliProcess(string label) { Label = label; }

        // onLine: every non-empty stdout line (reader thread). onExit: stdout closed (reader thread).
        // secret: a value (e.g. the MCP token) scrubbed from anything we keep from stderr.
        public static CliProcess Start(string label, string exe, IList<string> args, string cwd, IDictionary<string, string> env,
            Action<string> onLine, Action onExit, string secret, out string error)
        {
            error = null;
            var cp = new CliProcess(label) { secret = secret };
            try
            {
                var psi = MakeStartInfo(exe, args, cwd, env);
                var p = new Process { StartInfo = psi };
                if (!p.Start()) { error = "process did not start"; return null; }
                cp.proc = p;
                try { cp.Pid = p.Id; } catch (Exception) { }
                cp.stdin = p.StandardInput.BaseStream;
                var outReader = p.StandardOutput;
                var errReader = p.StandardError;
                var tOut = new Thread(() => cp.ReadOut(outReader, onLine, onExit)) { IsBackground = true, Name = "rimling-" + label + "-out" };
                var tErr = new Thread(() => cp.ReadErr(errReader)) { IsBackground = true, Name = "rimling-" + label + "-err" };
                cp.errThread = tErr;
                lock (liveGate) live.Add(cp);
                tOut.Start();
                tErr.Start();
                RLog.Debug("cli: started " + label + " (pid " + cp.Pid + ")");
                return cp;
            }
            catch (Exception e)
            {
                error = e.Message;
                return null;
            }
        }

        static ProcessStartInfo MakeStartInfo(string exe, IList<string> args, string cwd, IDictionary<string, string> env)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = string.IsNullOrEmpty(cwd) ? CliPaths.UserHome : cwd,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = CliPaths.Utf8NoBom,
                StandardErrorEncoding = CliPaths.Utf8NoBom,
                Arguments = CliArgs.Join(args),
            };
            if (env != null)
            {
                psi.EnvironmentVariables.Clear();
                foreach (var kv in env) if (kv.Key != null && kv.Value != null) psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
            return psi;
        }

        void ReadOut(StreamReader r, Action<string> onLine, Action onExit)
        {
            try
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    try { onLine?.Invoke(line); }
                    catch (Exception e) { RLog.Exception("cli: " + Label + " line handler", e); }
                }
            }
            catch (Exception e) { if (!stopped) RLog.Debug("cli: " + Label + " stdout closed: " + e.Message); }
            outClosed = true;
            // A crash explains itself on stderr: let its last lines arrive before the turn reads StderrTail().
            if (!stopped) { try { errThread?.Join(500); } catch (Exception) { } }
            try { onExit?.Invoke(); } catch (Exception e) { RLog.Exception("cli: " + Label + " exit handler", e); }
            if (stopped) return; // Stop() untracks and releases
            RLog.Debug("cli: " + Label + " exited");
            // Natural exit (crash, or the CLI quit by itself): untrack and release the handle now instead of at
            // the next restart/quit. A process that closed stdout but keeps running stays tracked so that
            // Stop()/StopAll() can still kill it.
            if (WaitExit(2000))
            {
                lock (liveGate) live.Remove(this);
                ReleaseHandle();
            }
        }

        void ReleaseHandle()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            try { proc?.Dispose(); } catch (Exception) { }
        }

        void ReadErr(StreamReader r)
        {
            try
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    string clean = Scrub(line);
                    if (clean.Length > 400) clean = clean.Substring(0, 400) + "…";
                    lock (errGate)
                    {
                        errTail.Enqueue(clean);
                        while (errTail.Count > 40) errTail.Dequeue();
                    }
                    if (RLog.Verbose) RLog.Debug("cli: " + Label + " stderr: " + clean);
                }
            }
            catch (Exception) { }
        }

        public string Scrub(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            if (!string.IsNullOrEmpty(secret)) s = s.Replace(secret, "…");
            return RLog.Redact(s);
        }

        public string StderrTail(int maxChars = 400)
        {
            string[] lines;
            lock (errGate) lines = errTail.ToArray();
            var sb = new StringBuilder();
            for (int i = lines.Length - 1; i >= 0 && sb.Length < maxChars; i--)
            {
                if (sb.Length > 0) sb.Insert(0, " | ");
                sb.Insert(0, lines[i]);
            }
            string s = sb.ToString();
            return s.Length > maxChars ? "…" + s.Substring(s.Length - maxChars) : s;
        }

        public bool SendLine(string json)
        {
            if (json == null) return false;
            var bytes = CliPaths.Utf8NoBom.GetBytes(json + "\n");
            lock (writeGate)
            {
                if (stdin == null || Exited) return false;
                try { stdin.Write(bytes, 0, bytes.Length); stdin.Flush(); return true; }
                catch (Exception e) { RLog.Debug("cli: " + Label + " stdin write failed: " + e.Message); return false; }
            }
        }

        public bool SendJson(JsonValue v) => v != null && SendLine(v.ToJson());

        public void CloseStdin()
        {
            lock (writeGate)
            {
                try { stdin?.Close(); } catch (Exception) { }
                stdin = null;
            }
        }

        public bool WaitExit(int ms)
        {
            try { return proc == null || proc.WaitForExit(ms); }
            catch (Exception) { return true; }
        }

        bool HasExitedSafe()
        {
            try { return proc == null || proc.HasExited; }
            catch (Exception) { return true; }
        }

        // Close stdin (Claude, Codex app-server and agy exit on EOF), wait graceMs, then kill the whole tree.
        public void Stop(int graceMs)
        {
            if (stopped) return;
            stopped = true;
            // Children are found through their parent pid, which only works while this process is alive: after
            // it exits they are re-parented (and its pid may later belong to an unrelated process). So remember
            // them before asking it to quit, and never look up children of an already exited pid.
            if (knownKids == null && !HasExitedSafe()) knownKids = DescendantsOf(ProcessTable(), Pid);
            CloseStdin();
            try
            {
                if (graceMs > 0) WaitExit(graceMs);
                if (!HasExitedSafe()) KillTree(Pid, proc);
                SignalKill(knownKids); // helpers left behind by a graceful exit (already gone ones are ignored)
            }
            catch (Exception e) { RLog.Exception("cli: stop " + Label, e); }
            lock (liveGate) live.Remove(this);
            ReleaseHandle();
        }

        public void StopAsync(int graceMs = 1500)
        {
            ThreadPool.QueueUserWorkItem(_ => { try { Stop(graceMs); } catch (Exception) { } });
        }

        // Any tracked process with this label still running (e.g. "agy")?
        public static bool AnyLive(string label)
        {
            lock (liveGate)
                foreach (var p in live)
                    if (p.Label == label && !p.Exited) return true;
            return false;
        }

        public static void StopAll(int graceMs)
        {
            List<CliProcess> all;
            lock (liveGate) all = new List<CliProcess>(live);
            if (all.Count == 0) return;
            var table = ProcessTable(); // one ps call for all: remember children while their parents live
            foreach (var p in all)
            {
                if (p.knownKids == null && !p.stopped && !p.HasExitedSafe()) p.knownKids = DescendantsOf(table, p.Pid);
                p.CloseStdin();
            }
            if (graceMs > 0)
            {
                var sw = Stopwatch.StartNew();
                foreach (var p in all)
                {
                    int left = graceMs - (int)sw.ElapsedMilliseconds;
                    if (left <= 0) break;
                    p.WaitExit(left);
                }
            }
            foreach (var p in all) p.Stop(0);
            RLog.Debug("cli: stopped " + all.Count + " helper process(es)");
        }

        // ---------------- process tree ----------------

        static void KillTree(int pid, Process root)
        {
            if (pid <= 0) { try { root?.Kill(); } catch (Exception) { } return; }
            if (CliPaths.IsWindows)
            {
                string tk = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "taskkill.exe");
                Run(tk, new List<string> { "/PID", pid.ToString(), "/T", "/F" }, null, CliEnv.Basic(), 5000, trackForQuit: false);
                try { if (root != null && !root.HasExited) root.Kill(); } catch (Exception) { }
                return;
            }
            var kids = DescendantsOf(ProcessTable(), pid);
            try { root?.Kill(); } catch (Exception) { }
            SignalKill(kids);
        }

        static void SignalKill(List<int> pids)
        {
            if (pids == null || pids.Count == 0 || CliPaths.IsWindows) return;
            var args = new List<string> { "-KILL" };
            foreach (var p in pids) args.Add(p.ToString());
            Run("/bin/kill", args, "/", CliEnv.Basic(), 3000, trackForQuit: false);
        }

        // parent pid -> child pids, from one `ps` call (null on Windows or failure).
        static Dictionary<int, List<int>> ProcessTable()
        {
            if (CliPaths.IsWindows) return null;
            try
            {
                var r = Run("/bin/ps", new List<string> { "-A", "-o", "pid=", "-o", "ppid=" }, "/", CliEnv.Basic(), 3000, trackForQuit: false);
                if (string.IsNullOrEmpty(r.Stdout)) return null;
                var byParent = new Dictionary<int, List<int>>();
                foreach (var raw in r.Stdout.Split('\n'))
                {
                    var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    if (!int.TryParse(parts[0], out int pid) || !int.TryParse(parts[1], out int ppid)) continue;
                    if (!byParent.TryGetValue(ppid, out var l)) byParent[ppid] = l = new List<int>();
                    l.Add(pid);
                }
                return byParent;
            }
            catch (Exception e) { RLog.Debug("cli: ps failed: " + e.Message); return null; }
        }

        // All descendants of root (order is irrelevant: all get SIGKILL in one call).
        static List<int> DescendantsOf(Dictionary<int, List<int>> byParent, int root)
        {
            var res = new List<int>();
            if (byParent == null || root <= 0) return res;
            var stack = new Stack<int>();
            stack.Push(root);
            var seen = new HashSet<int> { root };
            while (stack.Count > 0)
            {
                int cur = stack.Pop();
                if (!byParent.TryGetValue(cur, out var kids)) continue;
                foreach (var k in kids) if (seen.Add(k)) { res.Add(k); stack.Push(k); }
            }
            return res;
        }

        // ---------------- one-shot commands ----------------

        public sealed class RunResult
        {
            public int? ExitCode;
            public string Stdout = "";
            public string Stderr = "";
            public bool TimedOut;
            public bool Cancelled;
            public string Error;
            public double Ms;
        }

        // Runs a short command to completion (worker thread). stdout/stderr drained on their own threads.
        // keepStdinOpen: for interactive-ish commands (login) that must not see EOF.
        // onLine: every stdout and stderr line (reader threads).
        public static RunResult Run(string exe, IList<string> args, string cwd, IDictionary<string, string> env, int timeoutMs,
            bool keepStdinOpen = false, CancellationToken cancel = default(CancellationToken), Action<string> onLine = null,
            bool trackForQuit = true)
        {
            var res = new RunResult();
            var sw = Stopwatch.StartNew();
            Process p = null;
            CliProcess tracker = null;
            try
            {
                var psi = MakeStartInfo(exe, args, cwd, env);
                p = new Process { StartInfo = psi };
                if (!p.Start()) { res.Error = "process did not start"; return res; }
                if (trackForQuit)
                {
                    tracker = new CliProcess("run:" + Path.GetFileName(exe)) { proc = p };
                    try { tracker.Pid = p.Id; } catch (Exception) { }
                    lock (liveGate) live.Add(tracker);
                }
                var outSb = new StringBuilder();
                var errSb = new StringBuilder();
                var outR = p.StandardOutput;
                var errR = p.StandardError;
                var tOut = new Thread(() => Drain(outR, outSb, onLine)) { IsBackground = true, Name = "rimling-run-out" };
                var tErr = new Thread(() => Drain(errR, errSb, onLine)) { IsBackground = true, Name = "rimling-run-err" };
                tOut.Start();
                tErr.Start();
                Stream input = p.StandardInput.BaseStream;
                if (!keepStdinOpen) { try { input.Close(); } catch (Exception) { } }
                bool exited = false;
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    if (cancel.IsCancellationRequested) { res.Cancelled = true; break; }
                    if (p.WaitForExit(100)) { exited = true; break; }
                }
                if (!exited)
                {
                    res.TimedOut = !res.Cancelled;
                    int pid = 0;
                    try { pid = p.Id; } catch (Exception) { }
                    KillTree(pid, p);
                }
                if (keepStdinOpen) { try { input.Close(); } catch (Exception) { } }
                tOut.Join(1500);
                tErr.Join(500);
                lock (outSb) res.Stdout = outSb.ToString();
                lock (errSb) res.Stderr = errSb.ToString();
                if (exited) { try { res.ExitCode = p.ExitCode; } catch (Exception) { } }
            }
            catch (Exception e) { res.Error = e.Message; }
            finally
            {
                if (tracker != null) lock (liveGate) live.Remove(tracker);
                try { p?.Dispose(); } catch (Exception) { }
                res.Ms = sw.Elapsed.TotalMilliseconds;
            }
            return res;
        }

        static void Drain(StreamReader r, StringBuilder sb, Action<string> onLine)
        {
            try
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    lock (sb) { if (sb.Length < 65536) sb.Append(line).Append('\n'); }
                    if (onLine != null) { try { onLine(line); } catch (Exception) { } }
                }
            }
            catch (Exception) { }
        }
    }
}
