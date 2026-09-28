using System;

namespace Rimling.Core
{
    // Rimling's operating envelope, not a quota of game actions. Native provider effort is mapped by
    // the adapter. User cancellation, financial caps and game-state validity are always independent.
    public sealed class EffortProfile
    {
        public string Level { get; private set; }
        public int OutputTokens { get; private set; }
        public int ContextTokens { get; private set; }
        public int IdleSeconds { get; private set; }
        // Absolute backstop for one CLI turn (time a plan card waits for the player does not count). Generous on
        // purpose: it only ends turns that stay busy without finishing, e.g. a stream that keeps ticking forever.
        public int TurnBackstopSeconds => Math.Max(900, 4 * IdleSeconds);
        public int RepeatedRoundTolerance { get; private set; }
        public int HistoryCharacters { get; private set; }
        public int HistoryTurns => Math.Min(120, HistoryCharacters / 1000);
        public float WakeIntervalSeconds { get; private set; }
        // Faster periodic cycles mostly multiplied review turns and cost; urgent events wake Rimling sooner anyway.
        public const float MinWakeIntervalSeconds = 20f;
        public int PlannedRecheckTicks { get; private set; }
        // Largest single tool result handed to the model before it is turned into a cursor stub (about a quarter of the context in tokens).
        public int ResultChars => Math.Max(12000, Math.Min(80000, ContextTokens / 2));

        public static EffortProfile ForSettings(RimlingSettings s)
        {
            string level = s?.agentEffort;
            // An explicit CLI choice is the user's provider-specific preference, never overwritten
            // by an urgency heuristic. Empty means use the shared Rimling profile.
            if (s != null && s.billingPath == BillingPath.Cli && !string.IsNullOrWhiteSpace(s.CliEffortFor(s.cliKind)))
                level = s.CliEffortFor(s.cliKind);
            return For(level);
        }

        public static EffortProfile For(string level)
        {
            level = (level ?? "medium").Trim().ToLowerInvariant();
            int rank;
            switch (level)
            {
                case "none": case "minimal": case "low": rank = 0; break;
                case "high": rank = 2; break;
                case "xhigh": case "max": case "ultra": rank = 3; break;
                default: level = "medium"; rank = 1; break;
            }
            return new EffortProfile
            {
                Level = level,
                OutputTokens = new[] { 4096, 8192, 16384, 32768 }[rank],
                ContextTokens = new[] { 24000, 48000, 96000, 160000 }[rank],
                IdleSeconds = new[] { 180, 300, 600, 900 }[rank],
                RepeatedRoundTolerance = new[] { 3, 5, 8, 12 }[rank],
                HistoryCharacters = new[] { 16000, 32000, 64000, 96000 }[rank],
                WakeIntervalSeconds = new[] { 60f, 30f, 20f, 20f }[rank],
                PlannedRecheckTicks = new[] { 5000, 2500, 1250, 600 }[rank]
            };
        }
    }
}
