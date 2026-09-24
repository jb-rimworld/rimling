using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // Process-tree ownership for CLI children, so helpers a CLI starts end together with it: on Stop, on
    // quit, and when the CLI dies by itself (CliProcess).
    // macOS/Linux: Mono's Process cannot start a child in a new process group, so the CLI is started through
    //   a launcher that calls setsid() and then exec()s the CLI. exec keeps the pid, so Process.Id is the CLI
    //   itself and leads its own process group: kill(-pid, SIGKILL) ends the CLI and every descendant, even
    //   after the CLI has exited and its helpers were re-parented. Verified 24.09.2026 on macOS 27 with the
    //   perl launcher (pid kept, orphaned children stay in the group, one group kill ends them and releases
    //   the output pipes). Launchers (the first that passes a live probe wins):
    //     macOS: /usr/bin/perl (part of macOS)          Linux: setsid (util-linux), then perl
    //   The probe runs once, through Mono itself: the pid printed by the launched shell must equal
    //   Process.Id (util-linux setsid forks when the caller already leads a group) and that pid must lead its
    //   own group. No usable launcher: CliProcess falls back to remembering descendants (ps) while the CLI lives.
    // Windows: every CLI gets its own Job Object (kill on close, breakaway allowed for programs that ask for it).
    //   TerminateJobObject ends the CLI and everything it started, and Windows ends the job when the game
    //   exits, even after a crash. If the job cannot be set up, CliProcess uses taskkill /T while the CLI lives.
    internal static class CliProcessGroup
    {
        // No double quotes: Mono's argument splitter would need escapes (CliArgs handles them, this keeps it readable).
        const string PerlScript = "use POSIX (); POSIX::setsid() or setpgrp(0,0); exec {$ARGV[0]} @ARGV; "
                                  + "warn 'rimling: cannot start ' . $ARGV[0] . ': ' . $! . chr(10); exit 127;";

        static readonly object gate = new object();
        static volatile bool resolved;
        static string[] launcher; // program + leading arguments; null = none usable

        public sealed class Launch
        {
            public string Exe;
            public IList<string> Args;
            public bool Grouped;  // the started pid will lead its own process group
            public bool Perl;     // PERL_BADLANG=0 keeps locale warnings out of the CLI's stderr

            public void Apply(ProcessStartInfo psi)
            {
                if (Perl) psi.EnvironmentVariables["PERL_BADLANG"] = "0";
            }
        }

        public static Launch Direct(string exe, IList<string> args) => new Launch { Exe = exe, Args = args };

        // exe/args started through the group launcher when one is known. allowProbe=false (main thread): never
        // runs the one-time probe, the program is then started directly (no group).
        public static Launch For(string exe, IList<string> args, bool allowProbe)
        {
            var direct = Direct(exe, args);
            if (CliPaths.IsWindows || string.IsNullOrEmpty(exe)) return direct;
            // Only absolute, existing programs: for anything else Process.Start keeps reporting the problem itself.
            try { if (!Path.IsPathRooted(exe) || !File.Exists(exe)) return direct; }
            catch (Exception) { return direct; }
            var l = allowProbe ? Resolve() : (resolved ? launcher : null);
            if (l == null) return direct;
            var wrapped = new List<string>();
            for (int i = 1; i < l.Length; i++) wrapped.Add(l[i]);
            wrapped.Add(exe);
            if (args != null) wrapped.AddRange(args);
            return new Launch { Exe = l[0], Args = wrapped, Grouped = true, Perl = IsPerl(l) };
        }

        // Probe in the background (CliModule.Init when a CLI engine is configured), so the first turn does not wait.
        public static void WarmUp()
        {
            if (resolved || CliPaths.IsWindows) return;
            ThreadPool.QueueUserWorkItem(_ => { try { Resolve(); } catch (Exception e) { RLog.Exception("cli: process group probe", e); } });
        }

        static string[] Resolve()
        {
            if (resolved) return launcher;
            lock (gate)
            {
                if (resolved) return launcher;
                string[] found = null;
                foreach (var c in Candidates())
                {
                    bool exists;
                    try { exists = File.Exists(c[0]); } catch (Exception) { exists = false; }
                    if (exists && Probe(c)) { found = c; break; }
                }
                launcher = found;
                resolved = true;
                if (found != null) RLog.Debug("cli: CLIs run in their own process group (" + found[0] + ")");
                else RLog.Warn("cli: no process-group launcher found; helper processes of a crashed CLI are cleaned up on a best-effort basis");
                return found;
            }
        }

        static IEnumerable<string[]> Candidates()
        {
            if (CliPaths.IsMac)
            {
                yield return new[] { "/usr/bin/perl", "-e", PerlScript, "--" };
                yield break;
            }
            yield return new[] { "/usr/bin/setsid" };
            if (!File.Exists("/usr/bin/setsid")) yield return new[] { "/bin/setsid" };
            yield return new[] { "/usr/bin/perl", "-e", PerlScript, "--" };
            if (!File.Exists("/usr/bin/perl")) yield return new[] { "/bin/perl", "-e", PerlScript, "--" };
        }

        static bool IsPerl(string[] l) => l != null && l.Length > 1 && l[1] == "-e";

        // Starts `<launcher> /bin/sh -c 'echo $$; read x'` exactly like a CLI is started (Mono's Process) and checks
        // that the shell kept Process.Id and leads its own process group. Worker threads only.
        static bool Probe(string[] cand)
        {
            Process p = null;
            bool ok = false;
            try
            {
                var args = new List<string>();
                for (int i = 1; i < cand.Length; i++) args.Add(cand[i]);
                args.Add("/bin/sh");
                args.Add("-c");
                args.Add("echo $$; read x");
                var psi = CliProcess.MakeStartInfo(cand[0], args, "/", CliEnv.Basic());
                if (IsPerl(cand)) psi.EnvironmentVariables["PERL_BADLANG"] = "0";
                p = new Process { StartInfo = psi };
                if (!p.Start()) return false;
                int pid = p.Id;
                var outR = p.StandardOutput;
                var errR = p.StandardError;
                string line = null;
                var tOut = new Thread(() => { try { line = outR.ReadLine(); } catch (Exception) { } }) { IsBackground = true, Name = "rimling-group-probe" };
                var tErr = new Thread(() => { try { errR.ReadToEnd(); } catch (Exception) { } }) { IsBackground = true, Name = "rimling-group-probe-err" };
                tOut.Start();
                tErr.Start();
                bool answered = tOut.Join(4000);
                bool samePid = answered && line != null && line.Trim() == pid.ToString();
                int? pg = samePid ? CliPosix.GetPgid(pid) : -1;
                ok = samePid && (pg == null || pg.Value == pid); // null: no libc binding here, the exec chain is verified
                try { p.StandardInput.Close(); } catch (Exception) { }
                if (!p.WaitForExit(2000))
                {
                    if (ok) CliPosix.KillGroup(pid);
                    try { p.Kill(); } catch (Exception) { }
                }
                if (!ok) RLog.Debug("cli: process-group launcher " + cand[0] + " not usable (pid " + pid + ", shell said "
                                    + (line ?? "nothing") + ", group " + (pg?.ToString() ?? "?") + ")");
                return ok;
            }
            catch (Exception e)
            {
                RLog.Debug("cli: process-group launcher " + cand[0] + " not usable: " + e.Message);
                try { p?.Kill(); } catch (Exception) { }
                return false;
            }
            finally
            {
                try { p?.Dispose(); } catch (Exception) { }
            }
        }

        // ---------------- Windows: Job Objects ----------------

        const int JobObjectExtendedLimitInformation = 9;
        const uint JobLimitBreakawayOk = 0x00000800;
        const uint JobLimitKillOnJobClose = 0x00002000;
        const uint ProcessSetQuota = 0x0100;
        const uint ProcessTerminate = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);

        static volatile bool jobsUnavailable;

        // A new job holding the freshly started process pid (IntPtr.Zero: not possible, taskkill /T is used instead).
        // Children the CLI starts later are in the job automatically.
        public static IntPtr CreateJob(int pid)
        {
            if (!CliPaths.IsWindows || jobsUnavailable || pid <= 0) return IntPtr.Zero;
            IntPtr job = IntPtr.Zero, process = IntPtr.Zero;
            bool assigned = false;
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return IntPtr.Zero;
                var info = new ExtendedLimitInformation();
                info.BasicLimitInformation.LimitFlags = JobLimitKillOnJobClose | JobLimitBreakawayOk;
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf(typeof(ExtendedLimitInformation))))
                {
                    RLog.Debug("cli: job object limits refused (error " + Marshal.GetLastWin32Error() + ")");
                    return IntPtr.Zero;
                }
                process = OpenProcess(ProcessSetQuota | ProcessTerminate, false, pid);
                if (process == IntPtr.Zero) return IntPtr.Zero;
                assigned = AssignProcessToJobObject(job, process);
                if (!assigned) RLog.Debug("cli: could not put pid " + pid + " into a job object (error " + Marshal.GetLastWin32Error() + ")");
                return assigned ? job : IntPtr.Zero;
            }
            catch (Exception e)
            {
                jobsUnavailable = true;
                RLog.Debug("cli: job objects unavailable: " + e.Message);
                return IntPtr.Zero;
            }
            finally
            {
                // Closing an unused job is harmless; a job that holds the process is handed to the caller.
                if (!assigned && job != IntPtr.Zero) { try { CloseHandle(job); } catch (Exception) { } }
                if (process != IntPtr.Zero) { try { CloseHandle(process); } catch (Exception) { } }
            }
        }

        // Ends every process in the job (the CLI included) and releases the handle.
        public static void EndJob(IntPtr job)
        {
            if (job == IntPtr.Zero) return;
            try { TerminateJobObject(job, 1); } catch (Exception) { }
            try { CloseHandle(job); } catch (Exception) { }
        }
    }
}
