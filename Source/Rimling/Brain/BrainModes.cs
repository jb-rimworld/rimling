using System;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Rimling.Core;
using Rimling.Core.Compat;
using Verse;
using RimWorld;

namespace Rimling.Brain
{
    internal enum TempStop { TimeUp, GoalReached, Asked, Player, GameChanged }

    // Companion modes scheduler (MAIN THREAD): decides when the model is woken without the player
    // asking. OnDemand never wakes. Curious wakes on notable signals (daily cap + real-time gap).
    // Random wakes every randomMinutes +-50 % of unpaused play (what it does depends on the personality preset,
    // see Personality). Autopilot runs a cycle every autopilotSeconds of unpaused play and on important signals,
    // within its own hourly budget.
    // Temporary autopilot ("take over for an hour"): autopilot cycles on top of whatever mode is set, for a number of
    // minutes of unpaused play (or until the model reports the goal reached), then the normal mode simply continues.
    // It reacts to threats right away instead of pausing the game.
    internal sealed class BrainModes
    {
        public const string DefaultRandomFlavor = "Share one small, useful tip for this colony right now (check with a read tool first if needed).";
        const float SignalSettleSeconds = 1.5f;   // collect bursts (death letter + death signal) into one wake
        const float SignalMaxAgeSeconds = 60f;
        const float RetrySeconds = 30f;

        internal const string PactFlavor = "Playfully offer the player a small pact using the offer_pact tool (a boon now for a price later), described in one short sentence.";

        readonly BrainService brain;
        readonly List<GameSignal> buffer = new List<GameSignal>();
        float bufferStart;
        float lastCuriousWake = -99999f;
        float lastSlow = -1f;
        float randomAccum, randomNext = -1f;
        float autopilotAccum;
        bool capNotified;
        bool noBackendNotified;
        bool threatHold;                 // paused for a threat: no autopilot cycles until the player unpauses
        string urgentTrigger;            // a danger the autopilot must handle as soon as the brain is free
        float saveAccum;                 // real seconds of autopilot since its last own save
        bool saveSlotB;
        float lastDefendNotice = -999f;
        bool wasFight;                   // for the "fight is over" follow-up
        string followUpTrigger;          // calm follow-up (fight over): a normal cycle as soon as the brain is free
        bool orientedThisRun;            // the autopilot took stock since it was switched on (or the game changed)
        float holdReleaseCheck;
        int slowDangerHintRevision = -1;
        float lastDangerSignal = -999f;
        int incident;
        string dangerSignature;
        readonly Dictionary<int, float> downedSignals = new Dictionary<int, float>();
        bool incidentOpen;
        bool startupKick;
        CompanionMode lastMode = (CompanionMode)(-1);
        readonly List<KeyValuePair<float, double>> autopilotSpend = new List<KeyValuePair<float, double>>();
        readonly Random rng = new Random();

        // ---------- temporary autopilot ----------
        bool tempActive;
        bool tempKick;                   // run the first temporary cycle right away, even while the game is paused
        float tempSecondsLeft;
        string tempGoal;

        public bool TempActive => tempActive;
        public float TempSecondsLeft => tempActive ? Math.Max(0f, tempSecondsLeft) : 0f;
        public string TempGoal => tempActive ? tempGoal : null;
        public bool AutopilotRunning => tempActive || (S != null && S.mode == CompanionMode.Autopilot);

        public BrainModes(BrainService brain) { this.brain = brain; }

        // MAIN THREAD. Starting again replaces the running one (new time and goal). goal: for the model (any language);
        // displayGoal: what the chat shows (player's language); null = goal.
        public void StartTemporary(float minutes, string goal, string displayGoal = null)
        {
            minutes = Math.Max(1f, Math.Min(240f, minutes));
            tempActive = true;
            tempSecondsLeft = minutes * 60f;
            tempGoal = string.IsNullOrWhiteSpace(goal) ? null : goal.Trim();
            threatHold = false;
            capNotified = false;
            autopilotAccum = 0f;
            tempKick = true;                    // first cycle as soon as the brain is free
            orientedThisRun = false;            // take stock first (a short orientation)
            EndBackoff("player_restart");       // the player asked explicitly: try the brain again now
            BeginOrientationOwnership();
            brain.Presenter.TempAutopilotStarted(minutes, string.IsNullOrWhiteSpace(displayGoal) ? tempGoal : displayGoal.Trim());
        }

        // MAIN THREAD. reason: the model's short reason (goal reached), shown to the player; may be null.
        public void StopTemporary(TempStop why, string reason)
        {
            if (!tempActive) return;
            tempActive = false;
            tempKick = false;
            tempSecondsLeft = 0f;
            tempGoal = null;
            autopilotAccum = 0f;
            if (why != TempStop.GameChanged) brain.Presenter.TempAutopilotEnded(why, reason);
            // The temporary cycle loses its authority for every reason. Player/game change/time up cancel the running
            // turn (unless the permanent autopilot mode owns it); a model-initiated stop may only finish its reply.
            bool permanent = S != null && S.mode == CompanionMode.Autopilot;
            if (why == TempStop.Player || why == TempStop.GameChanged || (why == TempStop.TimeUp && !permanent)) brain.AbortActiveAutopilot();
            else if (!permanent) brain.RevokeActiveAutopilotMutations();
            if (!brain.Busy) brain.Presenter.Rest();
        }

        // Periodic cadence: effort-derived or the player's own seconds, never below 20 s (60 s while the game is paused).
        static float CycleInterval(RimlingSettings s)
        {
            float interval = Math.Max(EffortProfile.MinWakeIntervalSeconds, s == null || s.autopilotEffortCadence
                ? EffortProfile.ForSettings(s).WakeIntervalSeconds : s.autopilotSeconds);
            bool paused = false;
            try { paused = Find.TickManager?.Paused == true; } catch { }
            return paused ? Math.Max(60f, interval) : interval;
        }

        static RimlingSettings S => RimlingMod.Settings;
        static float Now { get { try { return UnityEngine.Time.realtimeSinceStartup; } catch { return 0f; } } }

        public void Reset()
        {
            buffer.Clear();
            randomAccum = 0f;
            randomNext = -1f;
            autopilotAccum = 0f;
            noBackendNotified = false;
            threatHold = false;
            urgentTrigger = null;
            followUpTrigger = null;
            silentStreak = 0;
            orientedThisRun = false;
            wasFight = false;
            incidentOpen = false;
            dangerSignature = null; downedSignals.Clear();
            lastDangerSignal = -999f;
            holdReleaseCheck = saveAccum = 0;
            slowDangerHintRevision = -1;
            lastHoldNudge = -999;
            lastSlow = -1f;
            tempKick = tempActive;
            lastDefendNotice = -999f;
            startupKick = AutopilotRunning;
            EndBackoff("reset");
            WakeupEngine.Reset();
            CombatWatcher.RefreshGame();
            AutopilotAssessment.Reset();
            AutopilotState.ResetDanger();
            if (AutopilotRunning) BeginOrientationOwnership();
        }

        void BeginOrientationOwnership()
        {
            try
            {
                bool paused = Current.ProgramState == ProgramState.Playing && Find.TickManager != null && Find.TickManager.Paused;
                AutopilotState.BeginOrientation(paused, AutopilotAssessment.IsEstablishedColony(Find.CurrentMap));
                SessionLog.Write("orientation_start", o => o.Set("adoptedPause", AutopilotState.OrientationOwnsPause)
                    .Set("resumeDeadline", AutopilotState.OrientationResumeDeadline).Set("established", AutopilotAssessment.IsEstablishedColony(Find.CurrentMap)));
            }
            catch { AutopilotState.BeginOrientation(false, false); }
        }

        // ---------- cycle kinds (orientation / review / normal) ----------

        internal enum Cycle { Normal, Orientation, Review, Defence }

        // MAIN THREAD, when an autopilot turn starts: which kind of cycle this one is. Orientation: the first cycle after
        // the autopilot was switched on (or a new game / other save), or when the colony notebook is still empty - the
        // model takes stock and writes its notebook. Review: every ~1.5 game days or 12 cycles - it questions its own
        // plans and changes or cancels what does not work.
        internal Cycle NextCycle(string trigger)
        {
            if ((trigger != null && trigger.StartsWith("DANGER")) || CombatWatcher.AnyFight) return Cycle.Defence;
            var comp = brain.Store.Component;
            int now = 0;
            try { now = Find.TickManager.TicksGame; } catch { }
            if (comp != null) comp.autopilotCycles++;
            if (!orientedThisRun)
            {
                orientedThisRun = true;
                if (comp != null) { comp.lastOrientationTick = now; comp.lastReviewTick = now; comp.autopilotCycles = 0; }
                return Cycle.Orientation;
            }
            if (comp != null && !CombatWatcher.AnyFight && (comp.lastReviewTick < 0 || now - comp.lastReviewTick > 90000 || comp.autopilotCycles >= 12))
            {
                comp.lastReviewTick = now;
                comp.autopilotCycles = 0;
                return Cycle.Review;
            }
            return Cycle.Normal;
        }

        // Danger in autopilot: pause at once, whatever the game's or other mods' auto-pause does, so the model can think.
        // The pause is held until the model picks a speed (set_time_speed) or the defence turn ends (BrainService).
        internal void PrepareDefence() { /* QueueDanger owns real pauses; a running tactical recheck must never create one. */ }

        void PauseForDefence(bool newRevision = true, string reason = null, int targetId = -1)
        {
            try
            {
                var tm = Find.TickManager;
                bool owned = tm != null && !tm.Paused;
                if (owned) { tm.Pause(); AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Paused, "autopilot_danger_hold"); }
                AutopilotState.HoldForDanger(newRevision, owned, reason, incident, targetId, tm?.TicksGame ?? 0);
                if (newRevision)
                {
                    lastHoldNudge = AutopilotState.HoldStartedAt;
                    slowDangerHintRevision = -1;
                }
                SessionLog.Write("danger_pause", o => o.Set("state", "hold").Set("reason", AutopilotState.PauseReason ?? "danger")
                    .Set("owner", AutopilotState.PauseOwner).Set("revision", AutopilotState.DangerRevision)
                    .Set("incident", incident).Set("target", targetId).Set("turn", AutopilotState.ActiveTurnId));
            }
            catch (Exception e) { BrainLog.Exception("pause for defence", e); }
        }

        // Hold age at which a still busy autopilot turn is stopped so the failsafe can release the paused game.
        const double DangerHoldTurnLimitSeconds = 240;

        // MAIN THREAD, every slow update while an autopilot runs: keep the danger pause (mods or keys may unpause).
        void EnforceDangerPause(float dt)
        {
            if (!AutopilotState.DangerPauseHold) return;
            if (!AutopilotRunning) { AutopilotState.ReleaseDangerPause(); return; }
            // A finished/failed model turn is not evidence that the concrete halt reason disappeared. Keep the
            // hold until a validated release. The 120-second path is a progress release when the model is free; a
            // busy turn gets one hint at 120 s and is stopped at DangerHoldTurnLimitSeconds, then the failsafe releases.
            holdReleaseCheck = 0f;
            try
            {
                var tm = Find.TickManager;
                if (AutopilotState.PlayerPaused) return;
                if (tm != null && !tm.Paused) { tm.Pause(); AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Paused, "autopilot_hold_reasserted"); }
                double held = AutopilotState.HoldStartedAt > 0 ? PlanBroker.RealtimeApprox() - AutopilotState.HoldStartedAt : 0;
                if (held >= 30 && !AutopilotState.DangerBlocked)
                {
                    var map = Find.CurrentMap;
                    if (CombatOrderGuard.CanAdvance(map, out string why))
                    {
                        int revision = AutopilotState.DangerRevision;
                        if (AutopilotState.ResumeWindow(revision, tm?.TicksGame ?? 0, "validated_local_release"))
                        {
                            if (tm != null) { tm.CurTimeSpeed = TimeSpeed.Normal; AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "validated_local_release"); }
                            SessionLog.Write("danger_pause", o => o.Set("state", "local_release").Set("revision", revision)
                                .Set("reason", "cause_resolved_and_formation_valid").Set("heldSeconds", Math.Round(held, 1)));
                        }
                        return;
                    }
                    // A busy turn may extend beyond hold age 120 s, but it receives one explicit progress hint. It usually
                    // ends at its own absolute deadline (Defence turns); at DangerHoldTurnLimitSeconds it is stopped here.
                    // Only a hold Rimling can release itself (owned/event pause) stops the turn; otherwise every new turn
                    // would be stopped while the pre-existing pause stays.
                    bool overdue = held >= DangerHoldTurnLimitSeconds && (AutopilotState.OwnedPause || AutopilotState.EventPause);
                    if (held >= 120 && brain.Busy && !overdue && slowDangerHintRevision != AutopilotState.DangerRevision)
                    {
                        slowDangerHintRevision = AutopilotState.DangerRevision;
                        brain.RequestActiveAutopilotHint("[DANGER PROGRESS] The hold is over 120 real seconds. Complete the current rescue/reload/movement decision from live evidence; resume when the halt reason is resolved and recheck the result. Do not claim a hard 120-second safety guarantee.");
                        SessionLog.Write("turn_hint_pending", o => o.Set("turn", AutopilotState.ActiveTurnId).Set("cycle", "Defence")
                            .Set("afterHoldSeconds", Math.Round(held, 1)).Set("reason", why ?? "unresolved danger"));
                        return;
                    }
                    int busyTurn = AutopilotState.ActiveTurnId;
                    if (overdue && brain.Busy && brain.AbortActiveAutopilot("danger_hold_limit"))
                        SessionLog.Write("danger_pause", o => o.Set("state", "turn_stopped").Set("revision", AutopilotState.DangerRevision)
                            .Set("turn", busyTurn).Set("heldSeconds", Math.Round(held, 1)).Set("reason", why ?? "unresolved danger"));
                    // No model turn is working on the paused danger (or it ran past the limit): release first at 120 s,
                    // otherwise ask once per 45 s measured from this incident's hold start. Release and nudge never happen
                    // together. Past the limit the release does not wait for a busy chat turn either.
                    if (held >= 120 && (!brain.Busy || overdue))
                    {
                        int rev = AutopilotState.DangerRevision;
                        if (AutopilotState.ResumeWindow(rev, tm?.TicksGame ?? 0, "failsafe_resumed"))
                        {
                            if (tm != null) { tm.CurTimeSpeed = TimeSpeed.Normal; AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "failsafe_resumed"); }
                            urgentTrigger = null;
                            SessionLog.Write("danger_pause", o => o.Set("state", "failsafe_release").Set("revision", rev)
                                .Set("incident", incident).Set("heldSeconds", Math.Round(held, 1)).Set("reason", why ?? "unresolved danger"));
                        }
                        return;
                    }
                    if (!brain.Busy && urgentTrigger == null && PlanBroker.RealtimeApprox() - lastHoldNudge >= 45)
                    {
                        lastHoldNudge = PlanBroker.RealtimeApprox();
                        urgentTrigger = "DANGER (the game is still paused for you: " + (why ?? "unresolved danger") + "). Decide now: give the missing orders, " +
                                        "or resume with set_time_speed normal if waiting is the better tactic.";
                    }
                }
            }
            catch { }
        }

        // The defence turn is over (BrainService): end the hold; if the model forgot to resume, resume at normal speed.
        internal void DefenceTurnEnded(TurnJob job, TurnOutcome outcome)
        {
            if (BackingOff) return;   // nobody can answer: the backoff already released the hold (EnterBackoff)
            if (job.DangerRevision != AutopilotState.DangerRevision) return;
            // Release is evidence-based, not action-count based: an already valid formation or meaningful wait counts.
            string why = null;
            if (outcome?.Kind != OutcomeKind.Done || !CombatOrderGuard.CanAdvance(Find.CurrentMap, out why))
            {
                SessionLog.Write("danger_pause", o => o.Set("state", "held_after_turn").Set("revision", job.DangerRevision)
                    .Set("reason", why ?? outcome?.Kind.ToString() ?? "empty turn"));
                return;
            }
            if (!AutopilotState.DangerPauseHold) return; // model selected speed or player owned pause
            if (AutopilotState.ResumeWindow(job.DangerRevision, Find.TickManager?.TicksGame ?? 0, "defence_turn_completed"))
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "defence_turn_completed");
            }
        }

        bool QueueDanger(GameSignal sig)
        {
            // Backing off: no hold and no defence turn (nobody can answer); the event stays in the saved inbox.
            if (BackingOff) return false;
            if (!brain.AutopilotBackendReady()) { NotifyNoBackend(); return false; }
            // Raid letter + first CombatStarted describe the same incident, not two independent turns.
            var map = sig.Target.Thing?.MapHeld ?? Find.CurrentMap;
            var ids = map?.mapPawns.AllPawnsSpawned.Where(p => !p.Dead && !p.Downed && !p.Position.Fogged(map) &&
                p.HostileTo(RimWorld.Faction.OfPlayer) && RimWorld.GenHostility.IsActiveThreatToPlayer(p)).Select(p => p.thingIDNumber).OrderBy(id => id).ToArray() ?? new int[0];
            string signature = (map?.uniqueID ?? -1) + ":" + string.Join(",", ids);
            bool downed = sig.Kind == SignalKind.ColonistDowned;
            if (downed && sig.Target.Thing != null)
            {
                int pawnId = sig.Target.Thing.thingIDNumber;
                if (downedSignals.TryGetValue(pawnId, out float when) && Now - when < 2f) return true;
                downedSignals[pawnId] = Now;
            }
            bool duplicate = incidentOpen && !downed && sig.Severity < 3 && (signature == dangerSignature || (dangerSignature == (map?.uniqueID ?? -1) + ":" && Now - lastDangerSignal < 5f));
            if (duplicate) return true;
            if (!incidentOpen) { incident++; incidentOpen = true; CombatRecoveryState.Reset(); }
            lastDangerSignal = Now; dangerSignature = signature;
            urgentTrigger = "DANGER incident " + incident + ": " + BrainText.OneLine(sig.Text ?? sig.Kind.ToString(), 200);
            int targetId = sig.Target.Thing?.thingIDNumber ?? -1;
            PauseForDefence(true, sig.Kind + ": " + BrainText.OneLine(sig.Text ?? "danger", 120), targetId);
            brain.AbortActiveAutopilot();
            SessionLog.Write("incident", o => o.Set("incident", incident).Set("revision", AutopilotState.DangerRevision)
                .Set("phase", "active").Set("map", map?.uniqueID ?? -1).Set("threatIds", JsonValue.ArrayOf(ids.Select(id => id.ToString()))).Set("signal", sig.Kind.ToString()));
            return true;
        }

        static bool InColony(out bool unpaused)
        {
            unpaused = false;
            try
            {
                if (Current.ProgramState != ProgramState.Playing || Current.Game == null || LongEventHandler.AnyEventNowOrWaiting) return false;
                var tm = Find.TickManager;
                if (tm == null) return false;
                unpaused = !tm.Paused;
                return true;
            }
            catch { return false; }
        }

        double lastHoldNudge = -999;
        double lastAutoSpeed = -999;

        double lastUndraftCheck = -999;

        // After a fight the autopilot sometimes forgets drafted colonists (they then neither work nor eat). 60 s after the raid
        // ended, idle drafted colonists are released. MAIN THREAD.
        void UndraftAfterFight()
        {
            double now = PlanBroker.RealtimeApprox();
            if (now - lastUndraftCheck < 10) return;
            lastUndraftCheck = now;
            try
            {
                if (pendingWoundCheck != null && urgentTrigger == null && !brain.Busy) { urgentTrigger = pendingWoundCheck; pendingWoundCheck = null; }
                var ids = CombatWatcher.DraftedAtRaidEnd;
                float since = UnityEngine.Time.realtimeSinceStartup - CombatWatcher.LastRaidEndReal;
                if (since < 60f || since > 900f) return;
                if (AutopilotState.PlayerPaused || AutopilotState.DangerPauseHold || CombatWatcher.AnyThreatAnywhere()) return;
                CombatWatcher.LastRaidEndReal = -9999f;   // once per fight
                var names = new System.Collections.Generic.List<string>();
                var bleeding = new System.Collections.Generic.List<string>();
                foreach (var map in Find.Maps)
                {
                    if (map == null || !map.IsPlayerHome) continue;
                    foreach (var p in map.mapPawns.FreeColonistsSpawned.ToList())
                    {
                        if (ids.Contains(p.thingIDNumber) && p.Drafted && (p.CurJob == null || p.CurJobDef == JobDefOf.Wait_Combat || p.CurJobDef == JobDefOf.Wait))
                        { p.drafter.Drafted = false; names.Add(p.LabelShort); }
                        if (NeedsUrgentCare(p)) bleeding.Add(p.LabelShort);
                    }
                }
                ids.Clear();
                if (names.Count > 0) SessionLog.Write("auto_undraft", o => o.Set("pawns", string.Join(", ", names.ToArray())));
                if (names.Count == 0 && bleeding.Count == 0) return;
                string msg = "The fight is over." + (names.Count > 0 ? " Rimling released the idle drafted colonists " + string.Join(", ", names.ToArray()) + "." : "") +
                    (bleeding.Count > 0 ? " Untended bleeding: " + string.Join(", ", bleeding.ToArray()) + " - make sure a doctor tends them now (medical bed, medicine)." : " Check wounds and put the colony back to work.");
                if (urgentTrigger == null && !brain.Busy) urgentTrigger = msg; else pendingWoundCheck = msg;
            }
            catch (System.Exception e) { RLog.Debug("undraft after fight: " + e.Message); }
        }
        string pendingWoundCheck;

        static bool NeedsUrgentCare(Pawn p)
        {
            try { return p.health != null && p.health.hediffSet.BleedRateTotal > 0.1f && p.health.HasHediffsNeedingTend(); } catch { return false; }
        }

        // Speed is part of playing: calm -> fast, fight -> normal. The model's own choice wins for 3 minutes. Never unpauses.
        void AutoSpeed(RimlingSettings s)
        {
            if (s == null || !s.autopilotAutoSpeed) return;
            double now = PlanBroker.RealtimeApprox();
            if (now - lastAutoSpeed < 5) return;
            try
            {
                var tm = Find.TickManager;
                if (tm == null || tm.Paused || AutopilotState.DangerPauseHold || AutopilotState.PlayerPaused) return;
                bool fight = CombatWatcher.AnyThreatAnywhere();
                // an untended bleeding colonist is an emergency too: no fast-forwarding while someone bleeds out
                if (!fight) try { fight = Find.Maps.Any(m => m.IsPlayerHome && m.mapPawns.FreeColonistsSpawned.Any(NeedsUrgentCare)); } catch { }
                if (fight && (int)tm.CurTimeSpeed > (int)TimeSpeed.Normal)
                {
                    tm.CurTimeSpeed = TimeSpeed.Normal; lastAutoSpeed = now;
                    SessionLog.Write("auto_speed", o => o.Set("speed", "normal").Set("why", "fight_or_bleeding"));
                    return;
                }
                if (!fight && tm.CurTimeSpeed == TimeSpeed.Normal && now - AutopilotState.ModelSpeedAt > 180 && brain.Store.InGame)
                {
                    tm.CurTimeSpeed = TimeSpeed.Fast; lastAutoSpeed = now;
                    SessionLog.Write("auto_speed", o => o.Set("speed", "fast").Set("why", "calm"));
                }
            }
            catch { }
        }
        bool CanWakeNow() => !brain.Busy && !brain.HasOwnPlanPending && brain.CurrentPlan == null;

        // ---------- periodic ----------

        public void SlowUpdate()
        {
            var s = S;
            if (s == null) return;
            float now = Now;
            float dt = lastSlow < 0f ? 0f : Math.Min(2f, Math.Max(0f, now - lastSlow));
            lastSlow = now;

            if (s.mode != lastMode)
            {
                lastMode = s.mode;
                Reset();   // also: take stock again when the autopilot is switched on
                if (!brain.Busy) brain.Presenter.Rest();
            }

            bool inColony = InColony(out bool unpaused);
            if (!inColony)
            {
                if (!brain.Store.InGame) buffer.Clear();   // keep signals across short long-events (autosave)
                return;
            }
            if (AutopilotRunning) ColonyOperations.Poll(brain.Store.Component);
            if (unpaused) threatHold = false;

            if (tempActive && unpaused)
            {
                tempSecondsLeft -= dt;
                if (tempSecondsLeft <= 0f) StopTemporary(TempStop.TimeUp, null);
            }

            FlushSignals(now, s);

            if (s.mode == CompanionMode.Random && unpaused && !tempActive)
            {
                if (randomNext < 0f) randomNext = NextRandomInterval(s);
                randomAccum += dt;
                if (randomAccum >= randomNext)
                {
                    if (CanWakeNow())
                    {
                        randomAccum = 0f;
                        randomNext = NextRandomInterval(s);
                        brain.WakeRandom(Personality.Pick(s, rng));
                    }
                    else randomAccum = Math.Max(0f, randomNext - RetrySeconds);
                }
            }

            if (s.mode == CompanionMode.Autopilot || tempActive)
            {
                AutoSave(s, dt);
                bool backingOff = UpdateBackoff();
                EnforceDangerPause(dt);
                AutoSpeed(s);
                UndraftAfterFight();
                // A fight just ended: one calm follow-up cycle (undraft, rescue, tend, capture, allow loot, repair).
                bool fightNow = CombatWatcher.AnyFight;
                int gameTick = Find.TickManager?.TicksGame ?? 0;
                if (fightNow && AutopilotState.CombatRecheckDue(gameTick)
                    && brain.AutopilotBackendReady())
                {
                    // Tactical re-check while the game keeps running; only escalations pause (QueueDanger).
                    string recheckReason = AutopilotState.CombatRecheckReason;
                    AutopilotState.EndCombatWindow();
                    if (urgentTrigger == null && followUpTrigger == null)
                        followUpTrigger = (recheckReason == "failsafe_resumed" ? "FAILSAFE RESUMED RECHECK" : "COMBAT RECHECK") +
                                          " (game running): re-check jobs, wounds, ammunition and targets; keep valid orders and adjust only what changed.";
                }
                // Orientation must not keep a calm game paused: once it has made a useful change, the game runs.
                brain.ResumeAfterFirstOrientationAction();
                if (wasFight && !fightNow && !threatHold)
                {
                    string restore = CombatRecoveryState.TakeRecoveryPrompt();
                    followUpTrigger = "The fight is over: no active enemies are left on the map right now. Secure rescue and urgent treatment, then undraft idle fighters, capture downed " +
                                      "enemies worth recruiting (if there is a prison bed), allow the loot, repair and rebuild, restore temporary combat settings, and put everyone back to work. " +
                                      "Only after critical care and cleanup are secured, explicitly choose set_time_speed fast." +
                                      (restore == null ? "" : "\n" + restore);
                }
                if (wasFight && !fightNow)
                {
                    incidentOpen = false; dangerSignature = null; downedSignals.Clear();
                    SessionLog.Write("incident", o => o.Set("incident", incident).Set("phase", "recovery"));
                }
                wasFight = fightNow;
                // Backing off (provider limit or failing turns): no turn starts and no urgent trigger waits for one. Speed
                // control, auto-undraft and saving above keep working; the model's own wake-ups stay pending.
                if (backingOff) { EnterBackoff(); return; }
                if (AutopilotState.DangerBlocked && Find.TickManager != null && Find.TickManager.Paused) return;
                // The model's own wake-ups (time or conditions).
                string wake = null;
                try { wake = WakeupEngine.Poll(brain.Store.Component, dt, unpaused); } catch (Exception e) { BrainLog.Exception("wakeups", e); }
                if (wake != null)
                {
                    if (CanWakeNow() && urgentTrigger == null && followUpTrigger == null) { autopilotAccum = 0f; if (AutopilotCapReached(s)) OnAutopilotCapReached(); else brain.Wake(WakeReason.Autopilot, wake); return; }
                    followUpTrigger = followUpTrigger == null ? wake : followUpTrigger + " Also: " + wake;
                }
                // A danger arrived while the brain was busy: handle it first.
                if (urgentTrigger != null && threatHold) urgentTrigger = null;   // "pause on danger": the player takes over
                if (urgentTrigger != null && CanWakeNow())
                {
                    string trig = urgentTrigger;
                    urgentTrigger = null;
                    autopilotAccum = 0f;
                    if (AutopilotCapReached(s)) OnAutopilotCapReached();
                    else brain.Wake(WakeReason.Autopilot, trig);
                    return;
                }
                if (followUpTrigger != null && urgentTrigger == null && CanWakeNow())
                {
                    string trig = followUpTrigger;
                    followUpTrigger = null;
                    autopilotAccum = 0f;
                    if (AutopilotCapReached(s)) OnAutopilotCapReached();
                    else brain.Wake(WakeReason.Autopilot, trig);
                    return;
                }
                double cap = s.autopilotCapUsdPerHour;
                if (capNotified && (cap <= 0 || AutopilotSpendLastHour() < cap * 0.9)) capNotified = false;
                if ((startupKick || (tempActive && tempKick)) && CanWakeNow())
                {
                    // The player just asked Rimling to take over (maybe while paused, e.g. right when a raid arrives).
                    tempKick = false;
                    startupKick = !brain.AutopilotBackendReady();
                    autopilotAccum = 0f;
                    if (AutopilotCapReached(s)) OnAutopilotCapReached();
                    else brain.Wake(WakeReason.Autopilot, null);
                }
                else if (unpaused || (!tempActive && !threatHold && s.autopilotWhilePaused))
                {
                    // Full autopilot can wake while paused at the same effort-derived cadence.
                    float interval = CycleInterval(s) * SilentFactor();
                    if (CombatWatcher.AnyFight) interval = Math.Min(interval, 25f);
                    // A requested quiet period ends for a profile-derived review, never suppressing combat.
                    if (WakeupEngine.QuietUntil && !CombatWatcher.AnyFight)
                    {
                        WakeupEngine.QuietSeconds += dt;
                        if (WakeupEngine.QuietSeconds < EffortProfile.ForSettings(s).IdleSeconds) { autopilotAccum = 0f; return; }
                        WakeupEngine.QuietUntil = false;
                        WakeupEngine.QuietSeconds = 0f;
                    }
                    autopilotAccum += dt;
                    if (autopilotAccum >= interval)
                    {
                        if (CanWakeNow())
                        {
                            autopilotAccum = 0f;
                            if (AutopilotCapReached(s)) OnAutopilotCapReached();
                            else brain.Wake(WakeReason.Autopilot, null);
                        }
                        else autopilotAccum = Math.Max(0f, interval - 5f);
                    }
                }
            }
        }

        float NextRandomInterval(RimlingSettings s)
        {
            float minutes = Math.Max(1f, s.randomMinutes);
            double factor = 0.5 + rng.NextDouble();   // +-50 %
            return (float)(minutes * 60.0 * factor);
        }

        // ---------- signals ----------

        public void OnSignal(GameSignal sig)
        {
            var s = S;
            if (s == null || sig == null) return;
            if (!InColony(out _)) return;
            // An autopilot keeps every signal in its saved inbox. Offers (trade/quest/caravan windows, fight start) are
            // context for the next regular cycle, never news that wakes it; the danger paths below carry their signal.
            SavedAgentEvent inbox = null;
            if (AutopilotRunning)
                inbox = ColonyOperations.Enqueue(brain.Store.Component, sig.Kind + ":" + (sig.Target.Thing?.ThingID ?? "global") + ":" + BrainText.OneLine(sig.Text, 180),
                    sig.Text ?? sig.Kind.ToString(), sig.Target.Thing?.MapHeld?.uniqueID ?? Find.CurrentMap?.uniqueID ?? -1,
                    IsOfferSignal(sig.Kind) ? Math.Min(1, sig.Severity) : sig.Severity);

            // A temporary autopilot was asked to handle things (often: a fight): it reacts right away instead of pausing.
            if (tempActive)
            {
                bool urgent = sig.Kind == SignalKind.ThreatArrived || sig.Kind == SignalKind.CombatStarted || sig.Kind == SignalKind.ColonistDowned;
                if (urgent)
                {
                    if (!QueueDanger(sig)) return;
                    ColonyOperations.MarkDelivered(inbox, "danger_trigger");
                    brain.AbortCalmAutopilot();
                    return;
                }
                if (sig.Severity < 2) return;
            }
            else
            {
                if (s.mode == CompanionMode.Autopilot && s.autopilotPauseOnThreat && sig.Kind == SignalKind.ThreatArrived)
                {
                    PauseForThreat(sig);
                    ColonyOperations.MarkDelivered(inbox, "threat_hold");   // the player takes over; no inbox wake afterwards
                    return;
                }
                // Full autopilot defends the colony itself: a danger starts a cycle right away (after the current one).
                if (s.mode == CompanionMode.Autopilot && !s.autopilotPauseOnThreat && !threatHold &&
                    (sig.Kind == SignalKind.ThreatArrived || sig.Kind == SignalKind.CombatStarted || sig.Kind == SignalKind.ColonistDowned))
                {
                    if (!QueueDanger(sig)) return;
                    ColonyOperations.MarkDelivered(inbox, "danger_trigger");
                    // A calm cycle still running would delay the defence by minutes: stop it (its finished actions stay).
                    brain.AbortCalmAutopilot();
                    float t = Now;
                    if (t - lastDefendNotice > 90f)
                    {
                        lastDefendNotice = t;
                        brain.Presenter.AutopilotDefending(BrainText.OneLine(SignalRaiser.DisplayLabel(sig), 120));
                    }
                    return;
                }

                int threshold;
                if (s.mode == CompanionMode.Curious) threshold = Math.Max(0, Math.Min(3, s.curiousMinSeverity));
                else if (s.mode == CompanionMode.Autopilot) threshold = 2;
                else return;
                if (sig.Severity < threshold) return;
                // Context signals for help offers (trade window, quest, caravan, fight) are not news for a wake.
                if (IsOfferSignal(sig.Kind)) return;
            }

            float now = Now;
            if (buffer.Count == 0) bufferStart = now;
            foreach (var b in buffer) if (b.Text == sig.Text && b.Kind == sig.Kind) return;
            if (buffer.Count < 8) buffer.Add(sig);
        }

        // The autopilot keeps its own two save slots (alternating, so a crash while saving never loses both) every
        // autopilotSaveMinutes of real time, never during a fight or while the brain works.
        void AutoSave(RimlingSettings s, float dt)
        {
            if (s.autopilotSaveMinutes <= 0f) return;
            saveAccum += dt;
            if (saveAccum < s.autopilotSaveMinutes * 60f || CombatWatcher.AnyFight || !CanWakeNow()) return;
            try
            {
                if (LongEventHandler.AnyEventNowOrWaiting || GameDataSaveLoader.SavingIsTemporarilyDisabled) return;
                string colony = "";
                try { colony = Find.World?.info?.name ?? ""; } catch { }
                colony = new string((colony ?? "").Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_').ToArray()).Trim();
                if (colony.Length > 40) colony = colony.Substring(0, 40);
                bool slotB = !saveSlotB;
                string name = "Rimling Autopilot " + (colony.Length > 0 ? colony + " " : "") + (slotB ? "B" : "A");
                // Not through save_game (the model's autopilot may not save or load on its own): a fixed internal save.
                // Commitment mode keeps its single save file.
                bool commitment = false;
                try { commitment = Find.GameInfo != null && Find.GameInfo.permadeathMode; } catch { }
                string file = commitment ? Find.GameInfo.permadeathModeUniqueName : name;
                if (string.IsNullOrEmpty(file)) return;
                LongEventHandler.QueueLongEvent(() => GameDataSaveLoader.SaveGame(file), "SavingLongEvent", false, null);
                saveAccum = 0f;
                if (!commitment) saveSlotB = slotB;
                brain.Presenter.SystemEntryText("Rimling.Brain.Autopilot.Saved".Translate(file).Resolve());
            }
            catch (Exception e) { BrainLog.Exception("autopilot save", e); }
        }

        void PauseForThreat(GameSignal sig)
        {
            brain.AbortActiveWake();   // a running autopilot cycle must not keep acting after the pause
            try
            {
                var tm = Find.TickManager;
                if (tm != null && !tm.Paused) { tm.Pause(); AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Paused, "autopilot_threat_hold"); }
            }
            catch (Exception e) { BrainLog.Exception("pause on threat", e); }
            bool notify = !threatHold;
            threatHold = true;
            urgentTrigger = null;
            buffer.Clear();
            autopilotAccum = 0f;
            if (notify) brain.Presenter.AutopilotThreat(BrainText.OneLine(SignalRaiser.DisplayLabel(sig), 120));
        }

        float inboxIdleSince = -1f;      // real time since the brain is free with new important inbox news
        float lastInboxWake = -99999f;

        void FlushSignals(float now, RimlingSettings s)
        {
            if (AutopilotRunning)
            {
                // The saved inbox replaces the burst buffer. Every autopilot turn lists open events in its context (they
                // count as delivered there), so lower-severity news simply rides along with the next regular cycle.
                // Only new important news wakes a turn early: settled, at most once per cycle interval, not in a quiet
                // period unless critical. Danger, startup and wake-ups have their own higher-priority paths below.
                buffer.Clear();
                var c = brain.Store.Component;
                int pending = PlanningRules.PendingSeverity(c?.agentEvents);
                if (pending < 2 || !CanWakeNow() || threatHold || AutopilotState.DangerPauseHold || urgentTrigger != null || followUpTrigger != null || BackingOff
                    || (Find.TickManager?.Paused == true && (tempActive || !s.autopilotWhilePaused)))
                { inboxIdleSince = -1f; return; }
                if (inboxIdleSince < 0f) inboxIdleSince = now;
                if (!PlanningRules.InboxWakeDue(pending, now - inboxIdleSince, now - lastInboxWake, CycleInterval(s),
                        WakeupEngine.QuietUntil && !CombatWatcher.AnyFight)) return;
                if (!brain.AutopilotBackendReady()) return;
                if (AutopilotCapReached(s)) { OnAutopilotCapReached(); return; }
                var news = PlanningRules.Open(c.agentEvents).Where(e => e.deliveredTick < 0 && e.severity >= 2).Take(6).ToList();
                brain.Wake(WakeReason.Autopilot, "Pending saved events (important; listed in context, verify current state): " + string.Join("; ", news.Select(e =>
                    "event " + e.id + " map " + e.mapId + ": " + BrainText.OneLine(e.text, 160))));
                if (brain.Busy) { lastInboxWake = now; inboxIdleSince = -1f; autopilotAccum = 0f; }
                return;
            }
            if (buffer.Count == 0) return;
            if (now - bufferStart < SignalSettleSeconds) return;
            if (now - bufferStart > SignalMaxAgeSeconds || (threatHold && s.mode == CompanionMode.Autopilot && !tempActive)) { buffer.Clear(); return; }
            if (!CanWakeNow()) return;   // keep the burst until the brain is free (max 60 s)

            if (tempActive || s.mode == CompanionMode.Autopilot)
            {
                string text = Compose();
                buffer.Clear();
                autopilotAccum = 0f;
                if (AutopilotCapReached(s)) OnAutopilotCapReached();
                else brain.Wake(WakeReason.Autopilot, text);
            }
            else if (s.mode == CompanionMode.Curious)
            {
                if (now - lastCuriousWake < Math.Max(0f, s.curiousMinGapSeconds)) return;
                var comp = brain.Store.Component;
                if (comp != null)
                {
                    int day = 0;
                    try { day = Find.TickManager.TicksGame / 60000; } catch { }
                    if (comp.wakesDay != day) { comp.wakesDay = day; comp.wakesToday = 0; }
                    if (comp.wakesToday >= Math.Max(0, s.curiousMaxWakesPerDay)) { buffer.Clear(); return; }
                }
                string text = Compose();
                buffer.Clear();
                lastCuriousWake = now;
                brain.Wake(WakeReason.Curious, text);          // runs synchronously on the main thread
                if (brain.Busy && comp != null) comp.wakesToday++;   // only count wakes that really started
            }
            else buffer.Clear();
        }

        internal static bool IsOfferSignal(SignalKind k) =>
            k == SignalKind.TradeOpened || k == SignalKind.CombatStarted || k == SignalKind.QuestAvailable || k == SignalKind.CaravanFormingOpened;

        // Most severe signal first, then up to three others.
        string Compose()
        {
            buffer.Sort((a, b) => b.Severity.CompareTo(a.Severity));
            var sb = new StringBuilder(BrainText.OneLine(buffer[0].Text, 200));
            for (int i = 1; i < buffer.Count && i < 4; i++) sb.Append(i == 1 ? "; also: " : "; ").Append(BrainText.OneLine(buffer[i].Text, 120));
            return sb.ToString();
        }

        // ---------- autopilot budget ----------

        public void AddAutopilotSpend(double usd)
        {
            if (usd <= 0) return;
            autopilotSpend.Add(new KeyValuePair<float, double>(Now, usd));
        }

        public double AutopilotSpendLastHour()
        {
            float now = Now;
            autopilotSpend.RemoveAll(kv => now - kv.Key > 3600f);
            double sum = 0;
            foreach (var kv in autopilotSpend) sum += kv.Value;
            return sum;
        }

        // Only real money is recorded here (BrainService.AccountCost skips CLI subscription turns), so
        // the recorded spend alone decides - also when billingPath is Cli but a turn failed over to a
        // paid fallback backend.
        bool AutopilotCapReached(RimlingSettings s) =>
            s.autopilotCapUsdPerHour > 0f && AutopilotSpendLastHour() >= s.autopilotCapUsdPerHour;

        public void OnAutopilotCapReached()
        {
            if (capNotified) return;
            capNotified = true;
            brain.Presenter.AutopilotCap();
        }

        // ---------- backoff (no brain can answer) ----------
        // A provider limit (usage/rate limit, quota - after any configured fallback failed too) or autopilot turns that
        // fail at once (Core/AutopilotBackoff): until the backoff ends no autopilot turn of any kind starts, no danger
        // hold keeps the game paused and nothing is queued for a brain. The player's chat still works.
        readonly AutopilotBackoffState backoff = new AutopilotBackoffState();
        string backoffBackend;           // the AI when the backoff started: choosing another one ends it
        bool backoffNoticePending;
        string backoffNoticeDetail;

        // Regular turns that changed nothing ([silent]) stretch the regular cadence (up to 5x) so an idle colony does not burn a turn
        // every 30 s; any real action, danger, event, wake-up or other cycle resets it.
        int silentStreak;
        float SilentFactor() => CombatWatcher.AnyFight ? 1f : 1f + Math.Min(silentStreak, 4);

        internal bool BackingOff => AutopilotRunning && backoff.Active(PlanBroker.RealtimeApprox());

        // MAIN THREAD (BrainService.OnJobFinished, turns of the current conversation). true = this autopilot error belongs
        // to a backoff: the player gets one backoff notice per episode instead of an error entry per failed turn.
        internal bool NoteTurnFinished(TurnJob job, TurnOutcome o)
        {
            if (job == null || o == null || !AutopilotRunning) return false;
            bool autopilot = job.Kind == TurnKind.Autopilot;
            if (!autopilot && job.Kind != TurnKind.Chat) return false;
            if (autopilot)
            {
                bool quiet = job.Cycle == Cycle.Normal && o.Kind == OutcomeKind.Done && (job.Actions == null || job.Actions.Count == 0);
                if (quiet) silentStreak++; else silentStreak = 0;
            }
            double now = PlanBroker.RealtimeApprox();
            var result = o.Kind == OutcomeKind.Done || o.Kind == OutcomeKind.AwaitingPlan ? BackoffTurnResult.Good
                : o.Kind == OutcomeKind.Error ? BackoffTurnResult.Error : BackoffTurnResult.Other;
            bool limit = result == BackoffTurnResult.Error && BrainText.Classify(o.Error) == ErrorKind.RateLimit;
            double? hint = limit ? AutopilotBackoff.RetryDelaySeconds(o.Error, DateTime.UtcNow, AutopilotBackoff.LocalZone()) : null;
            bool wasActive = backoff.Active(now);
            var change = backoff.OnTurnEnd(autopilot, result, now - job.StartedAt, limit, hint, now);
            if (change == BackoffChange.Ended) { LogBackoffEnd("good_turn"); return false; }
            if (change == BackoffChange.None) return autopilot && result == BackoffTurnResult.Error && wasActive;
            backoffBackend = BackendIdentity();
            EnterBackoff();
            string kind = backoff.Kind, phase = change == BackoffChange.Started ? "start" : "extend", source = backoff.FromHint ? "provider_hint" : "ladder";
            double seconds = Math.Round(backoff.LastSeconds, 1);
            int step = kind == AutopilotBackoff.LimitKind ? backoff.LimitStep : backoff.SpinStep;
            string until = DateTime.UtcNow.AddSeconds(backoff.Until - now).ToString("o", CultureInfo.InvariantCulture);
            string reason = BrainText.OneLine(o.Error ?? "", 300);
            SessionLog.Write("autopilot_backoff", x => x.Set("kind", kind).Set("reason", reason).Set("seconds", seconds).Set("untilUtc", until)
                .Set("phase", phase).Set("source", source).Set("step", step).Set("turn", job.Id).Set("cycle", autopilot ? job.Cycle.ToString() : "Chat"));
            if (!backoff.Notified)
            {
                backoff.Notified = true;   // once per episode (until a good turn), shown on the next slow update
                backoffNoticePending = true;
                backoffNoticeDetail = o.Error;
            }
            return autopilot;
        }

        // MAIN THREAD, every slow update while an autopilot runs. true = backing off.
        bool UpdateBackoff()
        {
            if (backoff.Until <= 0) return false;
            double now = PlanBroker.RealtimeApprox();
            // Another AI was chosen, or the time is over: the next regular cycle (the probe) is due at once, under the
            // usual pause rules.
            if (backoffBackend != null && BackendIdentity() != backoffBackend) { EndBackoff("backend_changed"); autopilotAccum = Math.Max(autopilotAccum, CycleInterval(S)); return false; }
            if (backoff.Expire(now))
            {
                LogBackoffEnd("expired");
                backoffNoticePending = false;
                autopilotAccum = Math.Max(autopilotAccum, CycleInterval(S));
                return false;
            }
            EnterBackoff();
            if (backoffNoticePending)
            {
                backoffNoticePending = false;
                brain.Presenter.AutopilotBackingOff(backoff.Kind == AutopilotBackoff.LimitKind, WhenText(backoff.Until - now), backoffNoticeDetail);
                backoffNoticeDetail = null;
            }
            return true;
        }

        // Nobody can answer: drop the urgent triggers and never keep the game paused for a turn. A calm follow-up (the fight
        // is over, with its settings-restore note) stays pending: it becomes the first turn after the backoff.
        void EnterBackoff()
        {
            urgentTrigger = null;
            pendingWoundCheck = null;
            try
            {
                var tm = Find.TickManager;
                if (AutopilotState.DangerPauseHold)
                {
                    int rev = AutopilotState.DangerRevision;
                    string kind = backoff.Kind ?? "backoff";
                    // Only a pause Rimling owns (or adopted from an event letter) is lifted; a player pause stays the player's.
                    if (AutopilotState.ResumeWindow(rev, tm?.TicksGame ?? 0, "autopilot_backoff"))
                    {
                        if (tm != null) { tm.CurTimeSpeed = TimeSpeed.Normal; AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "autopilot_backoff"); }
                    }
                    else AutopilotState.ReleaseDangerPause();
                    SessionLog.Write("danger_pause", o => o.Set("state", "backoff_release").Set("revision", rev).Set("reason", kind));
                }
                if (AutopilotState.CombatRecheckAtTick > 0) AutopilotState.EndCombatWindow();
                // The start pause the orientation adopted would wait for a turn that cannot come.
                if (AutopilotState.OrientationOwnsPause && !AutopilotState.PlayerPaused && tm != null && tm.Paused
                    && !LongEventHandler.AnyEventNowOrWaiting && !ToolRegistry.GameBusy() && !GameCompat.ForcePaused(tm))
                {
                    AutopilotState.FinishOrientationResume();
                    tm.CurTimeSpeed = TimeSpeed.Normal;
                    AutopilotTelemetry.NoteRequestedSpeed(TimeSpeed.Normal, "autopilot_backoff");
                    SessionLog.Write("orientation_resume", o => o.Set("reason", "autopilot_backoff"));
                }
            }
            catch (Exception e) { BrainLog.Exception("autopilot backoff", e); }
        }

        void EndBackoff(string reason)
        {
            if (backoff.Until > 0) LogBackoffEnd(reason);
            backoff.Reset();
            backoffBackend = null;
            backoffNoticePending = false;
            backoffNoticeDetail = null;
        }

        void LogBackoffEnd(string reason)
        {
            string kind = backoff.Kind ?? "";
            double lasted = backoff.StartedAt > 0 ? Math.Round(PlanBroker.RealtimeApprox() - backoff.StartedAt, 1) : 0;
            SessionLog.Write("autopilot_backoff_end", o => o.Set("kind", kind).Set("reason", reason).Set("seconds", lasted));
        }

        static string BackendIdentity()
        {
            var s = S;
            if (s == null) return "";
            try
            {
                switch (s.billingPath)
                {
                    case BillingPath.Cli: return "cli|" + s.cliKind + "|" + s.CliModelFor(s.cliKind);
                    case BillingPath.OpenRouter: return "openrouter|" + s.orTextModel + "|" + s.orTextFallback;
                    default: return s.billingPath + "|" + s.customTextModel;
                }
            }
            catch { return ""; }
        }

        // "in 30 seconds" / "in 20 minutes" / "on 2026-10-04 at 12:30" (the player's local time). MAIN THREAD.
        static string WhenText(double seconds)
        {
            try
            {
                if (seconds < 120) return "Rimling.Brain.AutopilotBackoff.InSeconds".Translate(Math.Max(1, (int)Math.Ceiling(seconds))).Resolve();
                if (seconds < 2 * 3600) return "Rimling.Brain.AutopilotBackoff.InMinutes".Translate((int)Math.Ceiling(seconds / 60)).Resolve();
                var at = DateTime.Now.AddSeconds(seconds);
                return "Rimling.Brain.AutopilotBackoff.At".Translate(at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), at.ToString("HH:mm", CultureInfo.InvariantCulture)).Resolve();
            }
            catch { return ""; }
        }

        public void NotifyNoBackend()
        {
            if (noBackendNotified) return;
            noBackendNotified = true;
            brain.Presenter.AutopilotNoBackend();
        }
    }
}
