using System.Diagnostics;
using System.Threading;

namespace Rimling.Core
{
    // Small shared state between the Brain (autopilot scheduler), the tools and the CLI backends.
    public static class AutopilotState
    {
        // ---------- danger pause ----------
        // When a danger arrives the autopilot pauses the game itself (whatever the game's or other mods' auto-pause
        // settings do) and keeps it paused while its defence turn thinks. set_time_speed from the model releases it;
        // the Brain releases it when the defence turn ends. MAIN THREAD.
        public static bool DangerPauseHold { get; private set; }
        public static void HoldForDanger() { DangerPauseHold = true; }
        public static void ReleaseDangerPause() { DangerPauseHold = false; }

        // ---------- activity pulse ----------
        // Every tool call (in-process or through MCP) counts as progress of the running model turn: CLI turn deadlines
        // are measured from the last activity instead of the turn start, so a big model working through many tool calls
        // is not cut off after a fixed time. Any thread.
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static long lastActivityMs;
        public static void Touch() => Interlocked.Exchange(ref lastActivityMs, clock.ElapsedMilliseconds);
        public static double MsSinceActivity => clock.ElapsedMilliseconds - Interlocked.Read(ref lastActivityMs);
    }
}
