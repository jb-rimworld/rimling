using Rimling.Core;

int passed = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); passed++; }
string State(params bool?[] conditions) => PlanningRules.Outcome("running", conditions, true, true, 20, 30);
Check(State(true, true) == "completed", "All observed predicates must complete.");
Check(State(true, false) != "completed", "A cancelled blueprint cannot satisfy a missing built object.");
Check(State(true, null) != "completed", "Missing telemetry is unknown, not success.");
Check(State() != "completed", "A task with no predicate cannot auto-complete.");
Check(PlanningRules.Outcome("running", new bool?[] { true }, false, true, 20, 30) == "blocked", "An unloaded map cannot be verified.");
Check(PlanningRules.Outcome("ready", new bool?[] { true }, true, false, 20, 30) == "waiting", "Unfinished dependencies prevent completion.");
Check(PlanningRules.Outcome("running", new bool?[] { false }, true, true, 30, 30) == "blocked", "Deadline without completion needs intervention.");
Check(PlanningRules.Outcome("running", new bool?[] { true }, true, true, 31, 30) == "completed", "Late real success must still be recognized.");
Check(PlanningRules.Outcome("ready", new bool?[] { false }, true, true, 20, 30) == "waiting", "Pending work is waiting.");
foreach (var terminal in new[] { "completed", "cancelled", "superseded" })
    Check(PlanningRules.Outcome(terminal, new bool?[] { false }, false, false, 100, 30) == terminal, "Closed tasks must not restart.");

var events = new List<SavedAgentEvent>(); int seq = 0;
SavedAgentEvent Add(string key, int map = 1, int severity = 1, int tick = 0) => PlanningRules.Enqueue(events, ref seq, key, key + " text", map, severity, tick, out _);
var e = Add("injury", tick: 10); e.deliveredTick = 11;
var second = Add("injury", severity: 3, tick: 20000);
Check(events.Count == 1 && second.count == 2, "Long-running turns must retain and coalesce pending events.");
Check(second.firstTick == 10 && second.lastTick == 20000, "Coalescing preserves event times.");
Check(second.deliveredTick == -1 && second.severity == 3, "New evidence must requeue and preserve urgency.");
Check(!second.acknowledged, "Delivery is not acknowledgement.");
second.deliveredTick = 20001;
Add("injury", severity: 3, tick: 40000);
Check(second.deliveredTick == 20001, "Identical recurring telemetry must not cause a wake storm.");
Add("injury", map: 2);
Check(events.Count == 2, "Events on separate maps must not merge.");
second.acknowledged = true; var next = Add("injury");
Check(next.id != second.id && next.count == 1, "New event after acknowledgement needs a new identity.");
for (int i = 0; events.Count < 512; i++) Add("flood" + i, severity: 0, tick: i);
PlanningRules.Enqueue(events, ref seq, "new-one", "new", 1, 1, 500, out var noOverflow);
Check(noOverflow == null && events.Count == 512, "Closed history must be pruned before pending events.");
var urgent = Add("raid", severity: 3);
PlanningRules.Enqueue(events, ref seq, "more", "more", 1, 1, 1000, out var overflow);
Check(overflow != null && events.Count == 512, "Inbox size is bounded and overflow must be explicit.");
Check(events.Contains(urgent) && overflow.severity == 0, "Overflow must preserve higher-priority danger.");
Check(events.Last().text.Contains("overflow"), "Overflow is visible to the next agent.");

// Exercise actual ExposeData contracts through a small Scribe stand-in; this does not simulate RimWorld loading.
var task = new SavedOperation { id = "task-7", title = "Store winter food", mapId = 8, status = "waiting", predicates = "[{\"type\":\"item_count\"}]",
    reservations = "[{\"def\":\"Steel\",\"count\":80}]", dependencies = new List<string> { "task-1" }, dueTick = 7000,
    nextCheckTick = 6500, checks = 3, evidence = "not yet stored", blocker = "hauler", provenance = "Autopilot:turn-9" };
Verse.Scribe.Begin(false); task.ExposeData(); Verse.Scribe.Begin(true); var loaded = new SavedOperation(); loaded.ExposeData();
Check(loaded.id == task.id && loaded.mapId == 8 && loaded.status == "waiting", "Task identity, map and state must survive serialization.");
Check(loaded.predicates == task.predicates && loaded.reservations == task.reservations && loaded.dependencies.SequenceEqual(task.dependencies), "Predicates, reservations and dependencies must survive serialization.");
Check(loaded.dueTick == 7000 && loaded.nextCheckTick == 6500 && loaded.checks == 3, "Follow-up timing must survive serialization.");
Check(loaded.evidence == task.evidence && loaded.blocker == task.blocker && loaded.provenance == task.provenance, "Observation and provenance must survive serialization.");
Verse.Scribe.Begin(false); urgent.ExposeData(); Verse.Scribe.Begin(true); var restored = new SavedAgentEvent(); restored.ExposeData();
Check(restored.id == urgent.id && restored.mapId == urgent.mapId && !restored.acknowledged, "An unhandled event must survive save/load.");

// Model text is cleaned before Scribe writes it: one control character or lone surrogate would break every later save.
bool XmlClean(string v) => v != null && !v.Any(ch => (ch < ' ' && ch != '\t' && ch != '\n' && ch != '\r') || char.IsSurrogate(ch));
var dirty = new SavedOperation { id = "task-8", title = "Build\u0001 freezer", blocker = "no\u0002 steel", evidence = "pawn Bob\u0003 missing",
    predicates = "[{\"pawn\":\"Bob\ud800\"}]", reservations = "[]", provenance = "Autopilot:turn-1" };
Verse.Scribe.Begin(false); dirty.ExposeData();
Check(new[] { "title", "blocker", "evidence", "predicates" }.All(k => XmlClean((string)Verse.Scribe.Fields[k])), "Saved task text must already be XML-safe when written.");
var dirtyEvent = new SavedAgentEvent { id = 99, key = "LetterReceived:global:x\u0001", text = "raid\u0001 incoming" };
Verse.Scribe.Begin(false); dirtyEvent.ExposeData();
Check(XmlClean((string)Verse.Scribe.Fields["key"]) && XmlClean((string)Verse.Scribe.Fields["text"]), "Saved event key and text must already be XML-safe when written.");

// Inbox delivery: lower severity rides along with the next regular cycle; important news wakes early but settled,
// rate-limited by the cycle interval and, unless critical, not during a requested quiet period.
Check(!PlanningRules.InboxWakeDue(1, 99, 999, 30, false), "Severity 0/1 news never wakes a turn by itself.");
Check(!PlanningRules.InboxWakeDue(2, 0.5f, 999, 30, false), "Bursts settle before an inbox wake.");
Check(!PlanningRules.InboxWakeDue(2, 5, 10, 30, false), "Inbox wakes keep at least the cycle interval apart.");
Check(!PlanningRules.InboxWakeDue(2, 5, 999, 30, true) && PlanningRules.InboxWakeDue(3, 5, 999, 30, true), "Quiet periods hold important but not critical news.");
Check(PlanningRules.InboxWakeDue(2, 5, 999, 30, false), "Settled important news wakes after the interval.");
var inbox = new List<SavedAgentEvent>(); int inboxSeq = 0;
SavedAgentEvent Put(string key, int severity, int tick) => PlanningRules.Enqueue(inbox, ref inboxSeq, key, key + " text", 1, severity, tick, out _);
var older = Put("older", 2, 100); var newer = Put("newer", 2, 200); var minor = Put("minor", 1, 300);
Check(PlanningRules.Open(inbox).First() == newer && PlanningRules.Open(inbox).Last() == minor, "Events list newest first within a severity.");
Check(PlanningRules.PendingSeverity(inbox) == 2, "Pending severity covers undelivered events.");
older.deliveredTick = newer.deliveredTick = 400; minor.deliveredTick = 400;
Check(PlanningRules.PendingSeverity(inbox) == -1, "Delivered events are no longer news.");
Check(PlanningRules.AutoAcknowledge(inbox, 5000, 2500, false).Count == 0, "A trigger delivery alone is not acknowledgement; a turn must list the event.");
older.shownTurns = newer.shownTurns = 1; minor.shownTurns = 2;
Check(PlanningRules.AutoAcknowledge(inbox, 5000, 2500, true).Count == 0, "Nothing is acknowledged under a running turn.");
var acked = PlanningRules.AutoAcknowledge(inbox, 1000, 2500, false);
Check(acked.Count == 1 && acked[0] == minor, "A second listing acknowledges even while game time stands still.");
Put("newer", 3, 1200);
Check(newer.deliveredTick == -1 && newer.shownTurns == 0, "New evidence is news again and restarts acknowledgement.");
acked = PlanningRules.AutoAcknowledge(inbox, 2900, 2500, false);
Check(acked.Count == 1 && acked[0] == older && !newer.acknowledged, "Listed events expire after the recheck period once the turn ended.");
Console.WriteLine($"{passed} planning checks passed.");

namespace Verse
{
    public interface IExposable { void ExposeData(); }
    public enum LookMode { Value }
    public enum LoadSaveMode { Inactive, Saving, LoadingVars }
    public static class Scribe
    {
        public static LoadSaveMode mode; public static bool Loading => mode == LoadSaveMode.LoadingVars;
        public static Dictionary<string, object> Fields = new();
        public static void Begin(bool loading) { mode = loading ? LoadSaveMode.LoadingVars : LoadSaveMode.Saving; if (!loading) Fields.Clear(); }
    }
    public static class Scribe_Values
    {
        public static void Look<T>(ref T value, string key, T fallback = default)
        { if (Scribe.Loading) value = Scribe.Fields.TryGetValue(key, out var v) ? (T)v : fallback; else Scribe.Fields[key] = value; }
    }
    public static class Scribe_Collections
    {
        public static void Look<T>(ref List<T> value, string key, LookMode mode)
        { if (Scribe.Loading) value = Scribe.Fields.TryGetValue(key, out var v) ? new List<T>((List<T>)v) : new(); else Scribe.Fields[key] = new List<T>(value); }
    }
}
