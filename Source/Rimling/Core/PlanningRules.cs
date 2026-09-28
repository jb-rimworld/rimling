using System.Collections.Generic;
using System.Linq;

namespace Rimling.Core
{
    // Pure lifecycle rules shared by in-game evaluation and regression checks.
    public static class PlanningRules
    {
        public static bool IsTerminal(string status) => status == "completed" || status == "cancelled" || status == "superseded";
        public static string Outcome(string previous, IEnumerable<bool?> predicates, bool mapLoaded, bool dependenciesComplete, int tick, int dueTick)
        {
            if (IsTerminal(previous)) return previous;
            if (!mapLoaded) return "blocked";
            if (!dependenciesComplete) return "waiting";
            var states = predicates?.ToList();
            // No observation, a missing entity or an evaluator exception must never equal success.
            if (states == null || states.Count == 0) return previous;
            if (states.All(x => x == true)) return "completed";
            if (dueTick >= 0 && tick >= dueTick) return "blocked";
            return previous == "ready" || previous == "planned" ? "waiting" : previous;
        }

        public static SavedAgentEvent Enqueue(List<SavedAgentEvent> events, ref int sequence, string key, string text, int map, int severity, int tick, out SavedAgentEvent overflow)
        {
            overflow = null;
            var existing = events.FirstOrDefault(e => !e.acknowledged && e.key == key && e.mapId == map);
            if (existing != null)
            {
                bool changed = existing.text != text || severity > existing.severity;
                existing.count++; existing.lastTick = tick; existing.text = text;
                existing.severity = System.Math.Max(existing.severity, severity);
                if (changed) { existing.deliveredTick = -1; existing.shownTurns = 0; } // only new evidence re-wakes, not recurring identical telemetry
                return existing;
            }
            if (events.Count >= 512) events.RemoveAll(e => e.acknowledged);
            if (events.Count >= 512)
            {
                overflow = events.OrderBy(e => e.severity).ThenBy(e => e.lastTick).First();
                events.Remove(overflow);
                text = "[Inbox overflow: inspect live state and audit for omitted details] " + text;
            }
            var item = new SavedAgentEvent { id = ++sequence, key = key, text = text, mapId = map, severity = severity, firstTick = tick, lastTick = tick };
            events.Add(item);
            return item;
        }

        // Prompt and list order: most severe first, newest first within a severity.
        public static IEnumerable<SavedAgentEvent> Open(IEnumerable<SavedAgentEvent> events) =>
            (events ?? Enumerable.Empty<SavedAgentEvent>()).Where(e => !e.acknowledged)
                .OrderByDescending(e => e.severity).ThenByDescending(e => e.lastTick).ThenByDescending(e => e.id);

        // Highest severity no autopilot turn has received yet (-1 = nothing new).
        public static int PendingSeverity(IEnumerable<SavedAgentEvent> events) =>
            (events ?? Enumerable.Empty<SavedAgentEvent>()).Where(e => !e.acknowledged && e.deliveredTick < 0).Select(e => e.severity).DefaultIfEmpty(-1).Max();

        // Every autopilot turn lists open events in its context. Only important news (severity >= 2) wakes a turn
        // before the regular cycle, and only after a settle window, at most once per cycle interval and, unless
        // critical, not during a quiet period the model requested.
        public const float InboxSettleSeconds = 1.5f;
        public static bool InboxWakeDue(int pendingSeverity, float idleSeconds, float sinceLastInboxWake, float cycleSeconds, bool quiet) =>
            pendingSeverity >= 2 && idleSeconds >= InboxSettleSeconds && sinceLastInboxWake >= cycleSeconds && (!quiet || pendingSeverity >= 3);

        // Delivered events are reports, not live state. After an autopilot turn listed one and that turn ended, it is
        // acknowledged once game time moved on by a recheck period, or when a second turn listed it (paused game).
        public static List<SavedAgentEvent> AutoAcknowledge(List<SavedAgentEvent> events, int tick, int recheckTicks, bool turnActive)
        {
            var done = new List<SavedAgentEvent>();
            if (turnActive || events == null) return done;
            foreach (var e in events)
                if (!e.acknowledged && e.deliveredTick >= 0 && e.shownTurns > 0 && (e.shownTurns >= 2 || tick - e.deliveredTick >= recheckTicks))
                { e.acknowledged = true; done.Add(e); }
            return done;
        }
    }
}
