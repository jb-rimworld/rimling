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
    // Threads per process: stdout reader, stderr reader, stdin writer (SendLine only queues, so a CLI that stops
    // reading can never block a caller or a Stop), and a watcher that notices the exit and cleans up after it.
    // Process-tree ownership (CliProcessGroup): the CLI leads its own process group (macOS/Linux) or sits in its
    // own Job Object (Windows), so it and every helper it started end together, on Stop and quit as well as when
    // the CLI dies by itself. Without either (fallback) its descendants are remembered (ps) while it lives.
    public sealed class CliProcess
    {
        const int InputMaxLines = 256;             // queued stdin lines before SendLine reports a stuck CLI
        const int InputMaxBytes = 8 * 1024 * 1024;
        const int QuitBudgetMs = 2000;             // StopAll never holds its caller (the main thread on quit) longer
        const int KidScanMs = 5000;                // fallback: how often descendants are recorded while the CLI lives
        const int KidListMaxAgeSeconds = 15;       // older records are not trusted (pids could have been reused)

        static readonly HashSet<CliProcess> live = new HashSet<CliProcess>();
        static readonly object liveGate = new object();

        public readonly string Label;
        Process proc;
        Stream stdin;

        // stdin writer: SendLine queues, the writer thread alone writes and finally closes the pipe
        readonly object inGate = new object();
        readonly Queue<byte[]> inQueue = new Queue<byte[]>();
        int inBytes;
        bool inClosing;
        volatile bool inFailed;     // a write failed: the session cannot be used any more (Exited is true)

        readonly Queue<string> errTail = new Queue<string>();
        readonly object errGate = new object();
        volatile bool outClosed;
        volatile bool stopped;
        int stopClaimed, released, exitFired, deadGroupKilled;
        string secret;
        Action onExit;
        Thread errThread;

        // process-tree ownership
        volatile bool groupLaunched;  // started through the setsid launcher
        volatile bool ownsGroup;      // confirmed: Pid leads its own process group
        IntPtr job;                   // Windows Job Object (IntPtr.Zero: none)
        readonly object kidsGate = new object();
        List<int> knownKids;          // descendants seen (ps) while the process was alive
        DateTime knownKidsUtc;

        public int Pid { get; private set; }
        public bool Exited => outClosed || stopped || inFailed || HasExitedSafe();

        CliProcess(string label) { Label = label; }

        bool NeedsKidScan => !CliPaths.IsWindows && !groupLaunched && job == IntPtr.Zero;
        bool NeedsHelperToKill => !groupLaunched && job == IntPtr.Zero; // fallback: ps/kill or taskkill

        // onLine: every non-empty stdout line (reader thread). onExit: stdout closed or the process ended (once, any thread).
        // secret: a value (e.g. the MCP token) scrubbed from anything we keep from stderr.
        public static CliProcess Start(string label, string exe, IList<string> args, string cwd, IDictionary<string, string> env,
            Action<string> onLine, Action onExit, string secret, out string error)
        {
            error = null;
            var cp = new CliProcess(label) { secret = secret, onExit = onExit };
            try
            {
                var launch = CliProcessGroup.For(exe, args, allowProbe: !RimlingMainThread.IsMainThread);
                var psi = MakeStartInfo(launch.Exe, launch.Args, cwd, env);
                launch.Apply(psi);
                var p = new Process { StartInfo = psi };
                if (!p.Start()) { error = "process did not start"; return null; }
                cp.proc = p;
                try { cp.Pid = p.Id; } catch (Exception) { }
                cp.groupLaunched = launch.Grouped;
                if (CliPaths.IsWindows) cp.job = CliProcessGroup.CreateJob(cp.Pid);
                cp.stdin = p.StandardInput.BaseStream;
                var outReader = p.StandardOutput;
                var errReader = p.StandardError;
                var tOut = new Thread(() => cp.ReadOut(outReader, onLine)) { IsBackground = true, Name = "rimling-" + label + "-out" };
                var tErr = new Thread(() => cp.ReadErr(errReader)) { IsBackground = true, Name = "rimling-" + label + "-err" };
                var tIn = new Thread(cp.WriteLoop) { IsBackground = true, Name = "rimling-" + label + "-in" };
                var tWatch = new Thread(cp.Watch) { IsBackground = true, Name = "rimling-" + label + "-watch" };
                cp.errThread = tErr;
                lock (liveGate) live.Add(cp);
                tOut.Start();
                tErr.Start();
                tIn.Start();
                tWatch.Start();
                RLog.Debug("cli: started " + label + " (pid " + cp.Pid + (cp.groupLaunched ? ", own process group"
                           : cp.job != IntPtr.Zero ? ", own job object" : "") + ")");
                return cp;
            }
            catch (Exception e)
            {
                error = e.Message;
                if (cp.proc != null)
                {
                    // Started, but the reader/writer threads could not be set up: do not leave it running untracked.
                    try { cp.stopped = true; cp.KillOwned(rescan: false); } catch (Exception) { }
                    lock (liveGate) live.Remove(cp);
                    cp.ReleaseHandle();
                }
                return null;
            }
        }

        internal static ProcessStartInfo MakeStartInfo(string exe, IList<string> args, string cwd, IDictionary<string, string> env)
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

        void ReadOut(StreamReader r, Action<string> onLine)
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
            FireExit();
            // Untracking and releasing the handle is the watcher's job (it waits for the process itself: a CLI can
            // close stdout and keep running, and then must stay tracked so that Stop()/StopAll() can still kill it).
        }

        void FireExit()
        {
            if (Interlocked.Exchange(ref exitFired, 1) != 0) return;
            try { onExit?.Invoke(); } catch (Exception e) { RLog.Exception("cli: " + Label + " exit handler", e); }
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
            return CliErrors.RedactAll(s);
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

        // ---------------- stdin ----------------

        // Queues one line for the writer thread and returns at once. False when the process is gone or stopping,
        // a write already failed, or the CLI has stopped reading (queue full): callers treat that like a dead
        // process, and the session is restarted.
        public bool SendLine(string json)
        {
            if (json == null) return false;
            var bytes = CliPaths.Utf8NoBom.GetBytes(json + "\n");
            lock (inGate)
            {
                if (stdin == null || inClosing || inFailed || Exited) return false;
                if (inQueue.Count > 0 && (inQueue.Count >= InputMaxLines || inBytes + bytes.Length > InputMaxBytes))
                {
                    RLog.Debug("cli: " + Label + " is not reading its input (" + inQueue.Count + " lines waiting)");
                    return false;
                }
                inQueue.Enqueue(bytes);
                inBytes += bytes.Length;
                Monitor.PulseAll(inGate);
            }
            return true;
        }

        public bool SendJson(JsonValue v) => v != null && SendLine(v.ToJson());

        // EOF for the CLI (Claude, Codex app-server and agy quit on it). Never blocks: the writer thread closes the
        // pipe after its current write; lines still queued are dropped. A writer stuck on a full pipe therefore
        // cannot hold up Stop, which kills the process next (and that ends the stuck write).
        public void CloseStdin()
        {
            lock (inGate)
            {
                inClosing = true;
                inQueue.Clear();
                inBytes = 0;
                Monitor.PulseAll(inGate);
            }
        }

        void WriteLoop()
        {
            var s = stdin;
            try
            {
                while (true)
                {
                    byte[] item;
                    lock (inGate)
                    {
                        while (inQueue.Count == 0 && !inClosing)
                        {
                            Monitor.Wait(inGate, 1000);
                            if (inQueue.Count == 0 && (stopped || HasExitedSafe())) inClosing = true; // process gone: end
                        }
                        if (inQueue.Count == 0) break; // closing, nothing left
                        item = inQueue.Dequeue();
                        inBytes -= item.Length;
                    }
                    try
                    {
                        s.Write(item, 0, item.Length);
                        s.Flush();
                    }
                    catch (Exception e)
                    {
                        lock (inGate)
                        {
                            inFailed = true;
                            inClosing = true;
                            inQueue.Clear();
                            inBytes = 0;
                        }
                        if (!stopped) RLog.Debug("cli: " + Label + " stdin write failed: " + e.Message);
                        break;
                    }
                }
            }
            catch (Exception e) { RLog.Exception("cli: " + Label + " stdin writer", e); }
            finally
            {
                try { s?.Close(); } catch (Exception) { }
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

        // ---------------- exit watcher ----------------

        void Watch()
        {
            try
            {
                var sw = Stopwatch.StartNew();
                long nextScan = 0;
                while (!stopped)
                {
                    if (groupLaunched && !ownsGroup)
                    {
                        // The launcher calls setsid() and exec()s the CLI within milliseconds of the start.
                        if (!ConfirmGroup() && sw.ElapsedMilliseconds > 5000 && !HasExitedSafe())
                        {
                            groupLaunched = false;
                            RLog.Debug("cli: " + Label + " did not get its own process group - remembering its helpers instead");
                        }
                    }
                    else if (NeedsKidScan && sw.ElapsedMilliseconds >= nextScan)
                    {
                        nextScan = sw.ElapsedMilliseconds + KidScanMs;
                        var kids = DescendantsOf(ProcessTable(), Pid);
                        // Only a listing taken while the process was alive shows its children (afterwards they are re-parented).
                        if (!stopped && !HasExitedSafe()) SetKnownKids(kids);
                    }
                    if (WaitExit(250)) break;
                }
                if (stopped) return; // Stop()/StopAll() clean up

                string code = "";
                try { code = " (exit code " + proc.ExitCode + ")"; } catch (Exception) { }
                RLog.Debug("cli: " + Label + " exited" + code);
                // Helpers it started must not outlive it (they would also keep its output pipes open).
                KillOwned(rescan: false);
                CloseStdin();
                // Normally stdout reaches EOF now. If something we could not reach still holds the pipe, report the
                // exit anyway, so a turn does not wait for an answer that cannot come.
                var until = DateTime.UtcNow.AddMilliseconds(2000);
                while (!outClosed && !stopped && DateTime.UtcNow < until) Thread.Sleep(50);
                if (!outClosed && !stopped)
                {
                    RLog.Debug("cli: " + Label + " output is still held open by another process - treating the session as ended");
                    FireExit();
                }
                lock (liveGate) live.Remove(this);
                ReleaseHandle();
            }
            catch (Exception e) { RLog.Exception("cli: " + Label + " watcher", e); }
        }

        bool ConfirmGroup()
        {
            if (ownsGroup) return true;
            int? pg = CliPosix.GetPgid(Pid);
            if (pg == null) ownsGroup = true; // no libc binding here: trust the launcher (its probe verified it)
            else if (pg.Value == Pid && !HasExitedSafe()) ownsGroup = true;
            return ownsGroup;
        }

        void SetKnownKids(List<int> kids)
        {
            lock (kidsGate) { knownKids = kids; knownKidsUtc = DateTime.UtcNow; }
        }

        // The remembered descendants (once), if recent enough to still be the same processes.
        List<int> TakeKnownKids()
        {
            lock (kidsGate)
            {
                var k = knownKids;
                knownKids = null;
                if (k == null || (DateTime.UtcNow - knownKidsUtc).TotalSeconds > KidListMaxAgeSeconds) return null;
                return k;
            }
        }

        void KillRoot()
        {
            try { proc?.Kill(); } catch (Exception) { }
        }

        // Ends the CLI (if it still runs) and everything it started. Process group / job: one system call, which
        // also reaches helpers that were re-parented after the CLI exited. On macOS/Linux the remembered
        // descendants and, with rescan, a fresh ps listing while the CLI lives are killed too (this also catches
        // a helper that moved into a session of its own); on Windows without a job: taskkill /T while it lives.
        void KillOwned(bool rescan)
        {
            bool alive = !HasExitedSafe();
            IntPtr j = Interlocked.Exchange(ref job, IntPtr.Zero);
            if (j != IntPtr.Zero)
            {
                CliProcessGroup.EndJob(j);
                if (alive) KillRoot();
                return;
            }
            if (CliPaths.IsWindows)
            {
                if (alive)
                {
                    if (rescan) TaskkillTree(Pid);
                    KillRoot();
                }
                return;
            }
            var targets = new List<int>();
            if (alive && rescan) targets.AddRange(DescendantsOf(ProcessTable(), Pid)); // before the kill re-parents them
            var kids = TakeKnownKids();
            if (kids != null) targets.AddRange(kids);
            bool groupKilled = false;
            if (groupLaunched)
            {
                // While the CLI lives its pid can only name its own group. After it exited the group is killed
                // once, right away (Watch / Stop): later its number could belong to an unrelated new group.
                // Alive but not yet confirmed: the launcher has not exec'd the CLI yet, so nothing was started by it.
                bool mayKill = alive ? ConfirmGroup() : Interlocked.Exchange(ref deadGroupKilled, 1) == 0;
                if (mayKill) groupKilled = CliPosix.KillGroup(Pid);
            }
            if (alive && !groupKilled) KillRoot();
            SignalKill(targets);
        }

        // ---------------- stopping ----------------

        // Close stdin (the CLIs exit on EOF), wait up to graceMs, then kill the CLI and everything it started.
        // Worker threads (on the main thread it continues in the background). graceMs 0 = kill right away.
        public void Stop(int graceMs)
        {
            if (RimlingMainThread.IsMainThread) { StopAsync(graceMs); return; }
            if (Interlocked.Exchange(ref stopClaimed, 1) != 0) return;
            stopped = true;
            try
            {
                bool alive = !HasExitedSafe();
                // Children are found through their parent pid, which only works while it is alive (afterwards they
                // are re-parented). So remember them before asking it to quit (the process group covers the rest).
                if (alive && !CliPaths.IsWindows) SetKnownKids(DescendantsOf(ProcessTable(), Pid));
                CloseStdin();
                if (alive && graceMs > 0) WaitExit(graceMs);
                KillOwned(rescan: true); // needs no lock: works even while a stdin write is stuck
            }
            catch (Exception e) { RLog.Exception("cli: stop " + Label, e); }
            lock (liveGate) live.Remove(this);
            ReleaseHandle();
        }

        public void StopAsync(int graceMs = 1500)
        {
            ThreadPool.QueueUserWorkItem(_ => { try { Stop(graceMs); } catch (Exception) { } });
        }

        // Any tracked process with this label still running (e.g. "agy")? The process itself counts, not the
        // session: one that is being stopped stays "live" until it is really gone.
        public static bool AnyLive(string label)
        {
            lock (liveGate)
                foreach (var p in live)
                    if (p.Label == label && !p.HasExitedSafe()) return true;
            return false;
        }

        // Quit/shutdown: stops every tracked process. The work runs on its own thread; the caller (the main thread
        // on quit) waits at most QuitBudgetMs. Group/job kills are single system calls and finish well within it.
        public static void StopAll(int graceMs)
        {
            List<CliProcess> all;
            lock (liveGate)
            {
                all = new List<CliProcess>(live);
                live.Clear();
            }
            if (all.Count == 0) return;
            foreach (var p in all)
            {
                Interlocked.Exchange(ref p.stopClaimed, 1); // a later Stop() has nothing left to do
                p.stopped = true;
            }
            int grace = Math.Max(0, Math.Min(graceMs, QuitBudgetMs / 2));
            Thread worker = null;
            try
            {
                worker = new Thread(() => StopAllCore(all, grace)) { IsBackground = true, Name = "rimling-cli-stopall" };
                worker.Start();
            }
            catch (Exception e)
            {
                RLog.Exception("cli: stop all thread", e);
                StopAllCore(all, 0);
                return;
            }
            if (!worker.Join(QuitBudgetMs)) RLog.Warn("cli: helper processes are still being stopped in the background");
        }

        static void StopAllCore(List<CliProcess> all, int graceMs)
        {
            try
            {
                // List children while their parents are still alive, in one short ps call (not needed for jobs).
                Dictionary<int, List<int>> table = null;
                bool listed = false;
                foreach (var p in all)
                {
                    if (CliPaths.IsWindows || p.HasExitedSafe()) continue;
                    if (!listed) { table = ProcessTable(1000); listed = true; }
                    p.SetKnownKids(DescendantsOf(table, p.Pid));
                }
                foreach (var p in all) p.CloseStdin();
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
                // Group/job kills first (instant), then the fallback ones (Windows without a job needs taskkill).
                var slow = new List<CliProcess>();
                foreach (var p in all)
                {
                    if (p.NeedsHelperToKill) { slow.Add(p); continue; }
                    try { p.KillOwned(rescan: false); } catch (Exception e) { RLog.Exception("cli: stop " + p.Label, e); }
                }
                foreach (var p in slow)
                {
                    try { p.KillOwned(rescan: CliPaths.IsWindows); } catch (Exception e) { RLog.Exception("cli: stop " + p.Label, e); }
                }
                foreach (var p in all) p.ReleaseHandle();
                RLog.Debug("cli: stopped " + all.Count + " helper process(es)");
            }
            catch (Exception e) { RLog.Exception("cli: stop all", e); }
        }

        // ---------------- process tree (fallback without group/job) ----------------

        static void KillTree(int pid, Process root)
        {
            if (pid <= 0) { try { root?.Kill(); } catch (Exception) { } return; }
            if (CliPaths.IsWindows)
            {
                TaskkillTree(pid);
                try { if (root != null && !root.HasExited) root.Kill(); } catch (Exception) { }
                return;
            }
            var kids = DescendantsOf(ProcessTable(), pid);
            try { root?.Kill(); } catch (Exception) { }
            SignalKill(kids);
        }

        static void TaskkillTree(int pid)
        {
            if (pid <= 0) return;
            string tk = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "taskkill.exe");
            Run(tk, new List<string> { "/PID", pid.ToString(), "/T", "/F" }, null, CliEnv.Basic(), 5000, trackForQuit: false);
        }

        static void SignalKill(List<int> pids)
        {
            if (pids == null || pids.Count == 0 || CliPaths.IsWindows) return;
            var rest = new List<int>();
            foreach (var pid in new HashSet<int>(pids))
            {
                if (pid <= 1) continue;
                if (CliPosix.Signal(pid, CliPosix.SigKill) == null) rest.Add(pid);
            }
            if (rest.Count == 0) return;
            var args = new List<string> { "-KILL" };
            foreach (var p in rest) args.Add(p.ToString());
            Run("/bin/kill", args, "/", CliEnv.Basic(), 3000, trackForQuit: false);
        }

        // parent pid -> child pids, from one `ps` call (null on Windows or failure).
        static Dictionary<int, List<int>> ProcessTable(int timeoutMs = 3000)
        {
            if (CliPaths.IsWindows) return null;
            try
            {
                var r = Run("/bin/ps", new List<string> { "-A", "-o", "pid=", "-o", "ppid=" }, "/", CliEnv.Basic(), timeoutMs, trackForQuit: false);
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

        // All descendants of root (order is irrelevant: all get SIGKILL).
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
        // trackForQuit: killed on quit; such commands also run in their own process group (macOS/Linux), so a
        // timeout, a cancel or the quit ends everything they started.
        public static RunResult Run(string exe, IList<string> args, string cwd, IDictionary<string, string> env, int timeoutMs,
            bool keepStdinOpen = false, CancellationToken cancel = default(CancellationToken), Action<string> onLine = null,
            bool trackForQuit = true, int maxStdoutChars = 65536)
        {
            var res = new RunResult();
            var sw = Stopwatch.StartNew();
            Process p = null;
            CliProcess tracker = null;
            try
            {
                var launch = trackForQuit
                    ? CliProcessGroup.For(exe, args, allowProbe: !RimlingMainThread.IsMainThread)
                    : CliProcessGroup.Direct(exe, args);
                var psi = MakeStartInfo(launch.Exe, launch.Args, cwd, env);
                launch.Apply(psi);
                p = new Process { StartInfo = psi };
                if (!p.Start()) { res.Error = "process did not start"; return res; }
                if (trackForQuit)
                {
                    tracker = new CliProcess("run:" + Path.GetFileName(exe)) { proc = p, groupLaunched = launch.Grouped };
                    try { tracker.Pid = p.Id; } catch (Exception) { }
                    lock (liveGate) live.Add(tracker);
                }
                var outSb = new StringBuilder();
                var errSb = new StringBuilder();
                var outR = p.StandardOutput;
                var errR = p.StandardError;
                var tOut = new Thread(() => Drain(outR, outSb, onLine, maxStdoutChars)) { IsBackground = true, Name = "rimling-run-out" };
                var tErr = new Thread(() => Drain(errR, errSb, onLine, 65536)) { IsBackground = true, Name = "rimling-run-err" };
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
                    if (tracker != null) tracker.KillOwned(rescan: true);
                    else KillTree(pid, p);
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

        static void Drain(StreamReader r, StringBuilder sb, Action<string> onLine, int max)
        {
            try
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    lock (sb) { if (sb.Length < max) sb.Append(line).Append('\n'); }
                    if (onLine != null) { try { onLine(line); } catch (Exception) { } }
                }
            }
            catch (Exception) { }
        }
    }
}
