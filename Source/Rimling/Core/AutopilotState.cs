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
        public static int DangerRevision { get; private set; }
        public static double CombatWindowUntil { get; private set; }
        public static bool PlayerPaused { get; private set; }
        public static void PlayerTimeChanged(bool paused) { PlayerPaused = paused; OwnedPause = false; CombatWindowUntil = 0; if (!paused) DangerPauseHold = false; }
        public static bool OwnedPause { get; private set; }
        public static void HoldForDanger(bool newRevision = true, bool ownsPause = true)
        {
            if (newRevision) DangerRevision++;
            DangerPauseHold = true;
            OwnedPause = OwnedPause || ownsPause;
            CombatWindowUntil = 0;
        }
        public static bool ReleaseDangerPause(int revision = -1)
        {
            if (revision >= 0 && revision != DangerRevision) return false;
            DangerPauseHold = false;
            return true;
        }
        public static void ResetDanger()
        {
            DangerRevision++; DangerPauseHold = false; OwnedPause = false; PlayerPaused = false; CombatWindowUntil = 0;
        }
        // After validated combat orders the game runs this long before the next tactical check (which does NOT pause again;
        // only escalations - new enemies, a colonist downed - pause). 4 s froze fights for slow models (test series V2).
        public const double CombatWindowSeconds = 30;
        public static void EndCombatWindow() { CombatWindowUntil = 0; }
        public static bool ResumeWindow(int revision)
        {
            if (PlayerPaused || !ReleaseDangerPause(revision)) return false;
            CombatWindowUntil = PlanBroker.RealtimeApprox() + CombatWindowSeconds;
            return true;
        }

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
