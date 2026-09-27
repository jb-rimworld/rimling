using System;
using Rimling.Core;
using RimWorld.Planet;
using Verse;

namespace Rimling.Brain
{
    // Shared helpers for the signal-producing Harmony patches. Patches may run on the long-event
    // thread during game init, so signals are marshalled to the main thread when needed.
    // Nothing in here may throw into RimWorld code.
    internal static class SignalRaiser
    {
        // Real time (stopwatch seconds) of the last colonist death signal, used to skip the matching
        // "Death" letter so one death does not wake the brain twice.
        static double lastDeathAt = -999;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        public static bool Playing
        {
            get { try { return Current.ProgramState == ProgramState.Playing; } catch { return false; } }
        }

        // The game whose start (StartedNewGame) or load (LoadedGame) has completed. Before that, a new game is still
        // being set up (ProgramState is already Playing while the scenario and the starting research are applied),
        // so events from then are set-up noise, not news. Written from the long-event thread.
        static volatile Game readyGame;
        public static void MarkGameReady() { try { readyGame = Current.Game; } catch { } }

        // True once the current game finished starting/loading. Falls back to "yes" once the game clock runs, in case
        // another mod skipped the start hooks.
        public static bool GameReady
        {
            get
            {
                try
                {
                    var g = Current.Game;
                    if (g == null) return false;
                    if (ReferenceEquals(readyGame, g)) return true;
                    return Find.TickManager != null && Find.TickManager.TicksGame > 0;
                }
                catch { return false; }
            }
        }

        public static void Raise(SignalKind kind, int severity, string text, GlobalTargetInfo target, string displayText = null)
        {
            try
            {
                var s = new GameSignal
                {
                    Kind = kind,
                    Severity = Math.Max(0, Math.Min(3, severity)),
                    Text = string.IsNullOrEmpty(text) ? kind.ToString() : text,
                    DisplayText = displayText,
                    Target = target
                };
                if (kind == SignalKind.PawnDied) lastDeathAt = clock.Elapsed.TotalSeconds;
                if (RimlingMainThread.IsMainThread) RimlingEvents.Raise(s);
                else RimlingMainThread.Enqueue(() => RimlingEvents.Raise(s));
            }
            catch (Exception e) { BrainLog.Exception("raise signal " + kind, e); }
        }

        public static bool DeathJustSignalled => clock.Elapsed.TotalSeconds - lastDeathAt < 3.0;

        public static string Name(Pawn p)
        {
            try
            {
                string n = p?.LabelShortCap;
                return string.IsNullOrEmpty(n) ? "A colonist" : n.StripTags();
            }
            catch { return "A colonist"; }
        }

        public static GlobalTargetInfo Target(Thing t)
        {
            try { return t != null ? new GlobalTargetInfo(t) : GlobalTargetInfo.Invalid; }
            catch { return GlobalTargetInfo.Invalid; }
        }

        // Player-facing part of a signal text (drops the English prefixes added for the model).
        public static string DisplayLabel(GameSignal s)
        {
            if (!string.IsNullOrEmpty(s?.DisplayText)) return s.DisplayText;
            string t = s?.Text ?? "";
            foreach (var prefix in new[] { "Threat letter: ", "Letter: " })
                if (t.StartsWith(prefix, StringComparison.Ordinal)) return t.Substring(prefix.Length);
            return t;
        }

        public static string Clean(TaggedString s, int max = 160)
        {
            try { return BrainText.OneLine(s.Resolve().StripTags(), max); } catch { return ""; }
        }
    }
}
