using System;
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
        // Tactical rechecks are driven by simulation time. A slow model therefore never turns a nominal
        // "30 second" combat window into minutes of frozen game time.
        public const int CombatRecheckTicks = 1800;
        public static int CombatRecheckAtTick { get; private set; }
        public static bool PlayerPaused { get; private set; }
        public static string PauseReason { get; private set; }
        public static int PauseIncident { get; private set; }
        public static int PauseTargetId { get; private set; } = -1;
        public static double HoldStartedAt { get; private set; }
        public static int HoldStartedTick { get; private set; }
        public static double LongestOwnedHoldSeconds { get; private set; }
        public static double TotalOwnedHoldSeconds { get; private set; }
        public static bool DangerBlocked { get; private set; }
        public static string DangerBlockReason { get; private set; }
        public static int ActiveTurnId { get; private set; }
        public static string ActiveCycle { get; private set; }

        public static bool OrientationOwnsPause { get; private set; }
        public static double OrientationStartedAt { get; private set; }
        public static double OrientationResumeDeadline { get; private set; }
        public static string OrientationBlockReason { get; private set; }

        public static void PlayerTimeChanged(bool paused)
        {
            PlayerPaused = paused;
            OrientationOwnsPause = false; // a later time-control action always belongs to the player
            OwnedPause = false;
            CombatRecheckAtTick = 0;
            if (!paused) ReleaseDangerPause();
        }
        public static bool OwnedPause { get; private set; }
        public static void HoldForDanger(bool newRevision = true, bool ownsPause = true, string reason = null,
            int incident = 0, int targetId = -1, int tick = 0)
        {
            if (newRevision) DangerRevision++;
            if (!DangerPauseHold)
            {
                HoldStartedAt = PlanBroker.RealtimeApprox();
                HoldStartedTick = tick;
            }
            DangerPauseHold = true;
            OwnedPause = OwnedPause || ownsPause;
            CombatRecheckAtTick = 0;
            PauseReason = string.IsNullOrEmpty(reason) ? "danger" : reason;
            PauseIncident = incident;
            PauseTargetId = targetId;
            DangerBlocked = false;
            DangerBlockReason = null;
        }
        public static bool ReleaseDangerPause(int revision = -1)
        {
            if (revision >= 0 && revision != DangerRevision) return false;
            bool wasHeld = DangerPauseHold;
            string oldReason = PauseReason;
            int oldIncident = PauseIncident;
            int oldTarget = PauseTargetId;
            double heldSeconds = HoldStartedAt > 0 ? Math.Max(0, PlanBroker.RealtimeApprox() - HoldStartedAt) : 0;
            if (DangerPauseHold && OwnedPause && HoldStartedAt > 0)
            {
                TotalOwnedHoldSeconds += heldSeconds;
                LongestOwnedHoldSeconds = Math.Max(LongestOwnedHoldSeconds, heldSeconds);
            }
            DangerPauseHold = false;
            OwnedPause = false;
            DangerBlocked = false;
            DangerBlockReason = null;
            HoldStartedAt = 0;
            HoldStartedTick = 0;
            if (wasHeld)
                SessionLog.Write("danger_pause", o => o.Set("state", "release").Set("reason", oldReason ?? "danger")
                    .Set("revision", DangerRevision).Set("incident", oldIncident).Set("target", oldTarget)
                    .Set("heldSeconds", Math.Round(heldSeconds, 1)).Set("turn", ActiveTurnId));
            return true;
        }
        public static void MarkDangerBlocked(string reason)
        {
            DangerBlocked = true;
            DangerBlockReason = reason ?? "Unresolved danger hold.";
        }
        public static void ResetDanger()
        {
            DangerRevision++; DangerPauseHold = false; OwnedPause = false; PlayerPaused = false; CombatRecheckAtTick = 0;
            PauseReason = null; PauseIncident = 0; PauseTargetId = -1; HoldStartedAt = 0; HoldStartedTick = 0;
            DangerBlocked = false; DangerBlockReason = null; ActiveTurnId = 0; ActiveCycle = null;
            OrientationOwnsPause = false; OrientationStartedAt = 0; OrientationResumeDeadline = 0; OrientationBlockReason = null;
            LongestOwnedHoldSeconds = 0; TotalOwnedHoldSeconds = 0;
        }
        public static void EndCombatWindow() { CombatRecheckAtTick = 0; }
        public static bool ResumeWindow(int revision, int currentTick = 0)
        {
            if (PlayerPaused || !ReleaseDangerPause(revision)) return false;
            CombatRecheckAtTick = Math.Max(1, currentTick + CombatRecheckTicks);
            return true;
        }
        public static bool CombatRecheckDue(int currentTick) => CombatRecheckAtTick > 0 && currentTick >= CombatRecheckAtTick;

        public static void BeginOrientation(bool gamePaused, bool establishedColony)
        {
            OrientationStartedAt = PlanBroker.RealtimeApprox();
            OrientationResumeDeadline = OrientationStartedAt + (establishedColony ? 5 : 30);
            OrientationOwnsPause = gamePaused && !PlayerPaused;
            OrientationBlockReason = null;
        }
        public static void SetOrientationBlock(string reason) { OrientationBlockReason = reason; }
        public static void FinishOrientationResume()
        {
            OrientationOwnsPause = false;
            OrientationBlockReason = null;
        }
        public static void SetActiveTurn(int id, string cycle) { ActiveTurnId = id; ActiveCycle = cycle; }
        public static void ClearActiveTurn(int id) { if (ActiveTurnId == id) { ActiveTurnId = 0; ActiveCycle = null; } }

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
