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
                if (changed) existing.deliveredTick = -1; // only new evidence re-wakes, not recurring identical telemetry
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
    }
}
