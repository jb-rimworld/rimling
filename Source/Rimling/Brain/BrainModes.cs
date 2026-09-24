using System;
using System.Collections.Generic;
using System.Text;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Companion modes scheduler (MAIN THREAD): decides when the model is woken without the player
    // asking. OnDemand never wakes. Curious wakes on notable signals (daily cap + real-time gap).
    // Random wakes every randomMinutes +-50 % of unpaused play. Autopilot runs a cycle every
    // autopilotSeconds of unpaused play and on important signals, within its own hourly budget.
    internal sealed class BrainModes
    {
        public const string DefaultRandomFlavor = "Share one small, useful tip for this colony right now (check with a read tool first if needed).";
        const float SignalSettleSeconds = 1.5f;   // collect bursts (death letter + death signal) into one wake
        const float SignalMaxAgeSeconds = 60f;
        const float RetrySeconds = 30f;

        static readonly string[] Flavors =
        {
            DefaultRandomFlavor,
            "Make one light, friendly joke about the colony or life on the Rim (look at the colony first if you like).",
            "Share one curious observation about something or someone in the colony (check with a read tool first if needed).",
            "Say something warm and encouraging about how the colony is doing, based on what you can see."
        };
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
        CompanionMode lastMode = (CompanionMode)(-1);
        readonly List<KeyValuePair<float, double>> autopilotSpend = new List<KeyValuePair<float, double>>();
        readonly Random rng = new Random();

        public BrainModes(BrainService brain) { this.brain = brain; }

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
                Reset();
                if (!brain.Busy) brain.Presenter.Rest();
            }

            bool inColony = InColony(out bool unpaused);
            if (!inColony)
            {
                if (!brain.Store.InGame) buffer.Clear();   // keep signals across short long-events (autosave)
                return;
            }
            if (unpaused) threatHold = false;

            FlushSignals(now, s);

            if (s.mode == CompanionMode.Random && unpaused)
            {
                if (randomNext < 0f) randomNext = NextRandomInterval(s);
                randomAccum += dt;
                if (randomAccum >= randomNext)
                {
                    if (CanWakeNow())
                    {
                        randomAccum = 0f;
                        randomNext = NextRandomInterval(s);
                        brain.Wake(WakeReason.Random, PickFlavor(s));
                    }
                    else randomAccum = Math.Max(0f, randomNext - RetrySeconds);
                }
            }

            if (s.mode == CompanionMode.Autopilot)
            {
                double cap = s.autopilotCapUsdPerHour;
                if (capNotified && (cap <= 0 || AutopilotSpendLastHour() < cap * 0.9)) capNotified = false;
                if (unpaused)
                {
                    float interval = Math.Max(20f, s.autopilotSeconds);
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

        string PickFlavor(RimlingSettings s)
        {
            bool pactPossible = false;
            try
            {
                var pact = ToolRegistry.Get(ToolRunner.PactTool);
                pactPossible = pact != null && ToolRegistry.TierAllowed(pact.Tier, out _) && (int)s.maxTier >= (int)ToolTier.Cheat;
            }
            catch { }
            if (pactPossible && rng.NextDouble() < 0.2) return PactFlavor;
            return Flavors[rng.Next(Flavors.Length)];
        }

        // ---------- signals ----------

        public void OnSignal(GameSignal sig)
        {
            var s = S;
            if (s == null || sig == null) return;
            if (!InColony(out _)) return;

            if (s.mode == CompanionMode.Autopilot && s.autopilotPauseOnThreat && sig.Kind == SignalKind.ThreatArrived)
            {
                PauseForThreat(sig);
                return;
            }

            int threshold;
            if (s.mode == CompanionMode.Curious) threshold = Math.Max(0, Math.Min(3, s.curiousMinSeverity));
            else if (s.mode == CompanionMode.Autopilot) threshold = 2;
            else return;
            if (sig.Severity < threshold) return;

            float now = Now;
            if (buffer.Count == 0) bufferStart = now;
            foreach (var b in buffer) if (b.Text == sig.Text && b.Kind == sig.Kind) return;
            if (buffer.Count < 8) buffer.Add(sig);
        }

        void PauseForThreat(GameSignal sig)
        {
            brain.AbortActiveWake();   // a running autopilot cycle must not keep acting after the pause
            try
            {
                var tm = Find.TickManager;
                if (tm != null && !tm.Paused) tm.Pause();
            }
            catch (Exception e) { BrainLog.Exception("pause on threat", e); }
            bool notify = !threatHold;
            threatHold = true;
            buffer.Clear();
            autopilotAccum = 0f;
            if (notify) brain.Presenter.AutopilotThreat(BrainText.OneLine(SignalRaiser.DisplayLabel(sig), 120));
        }

        void FlushSignals(float now, RimlingSettings s)
        {
            if (buffer.Count == 0) return;
            if (now - bufferStart < SignalSettleSeconds) return;
            if (now - bufferStart > SignalMaxAgeSeconds || (threatHold && s.mode == CompanionMode.Autopilot)) { buffer.Clear(); return; }
            if (!CanWakeNow()) return;   // keep the burst until the brain is free (max 60 s)

            if (s.mode == CompanionMode.Curious)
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
            else if (s.mode == CompanionMode.Autopilot)
            {
                string text = Compose();
                buffer.Clear();
                autopilotAccum = 0f;
                if (AutopilotCapReached(s)) OnAutopilotCapReached();
                else brain.Wake(WakeReason.Autopilot, text);
            }
            else buffer.Clear();
        }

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

        public void NotifyNoBackend()
        {
            if (noBackendNotified) return;
            noBackendNotified = true;
            brain.Presenter.AutopilotNoBackend();
        }
    }
}
