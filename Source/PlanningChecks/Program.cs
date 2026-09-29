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
// Autopilot backoff: provider retry hints and the two ladders (Core/AutopilotBackoff.cs).
var utc = TimeZoneInfo.Utc;
var berlin = TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test+2", "test+2");
var nowUtc = new DateTime(2026, 9, 29, 22, 0, 0, DateTimeKind.Utc);   // 30 Sep 00:00 at +2
double? Hint(string text, TimeZoneInfo zone = null) => AutopilotBackoff.RetryDelaySeconds(text, nowUtc, zone ?? utc);
bool Near(double? value, double expected) => value.HasValue && Math.Abs(value.Value - expected) < 1;
const string codex = "Error running remote compact task: You've hit your usage limit. Upgrade to Pro (https://openai.com/chatgpt/pricing) or try again at Oct 4th, 2026 12:30 PM.";
Check(Near(Hint(codex), (new DateTime(2026, 10, 4, 12, 30, 0, DateTimeKind.Utc) - nowUtc).TotalSeconds), "Codex 'try again at <date time>' is parsed.");
Check(Near(Hint(codex, berlin), (new DateTime(2026, 10, 4, 10, 30, 0, DateTimeKind.Utc) - nowUtc).TotalSeconds), "A hint without zone is the player's local time.");
Check(AutopilotBackoff.HintPhrase(codex, nowUtc, utc) == "try again at Oct 4th, 2026 12:30 PM", "The provider's retry phrase is kept for display.");
Check(Near(Hint("Rate limit reached for gpt-5. Please try again in 20s."), 20), "Relative seconds.");
Check(Near(Hint("usage limit: try again in 3 days 4 hours"), 3 * 86400 + 4 * 3600), "Relative days and hours.");
Check(Near(Hint("Your quota will reset after 1h13m38s."), 3600 + 13 * 60 + 38), "Compact relative duration.");
Check(Near(Hint("Quota exceeded. Please retry in 23.456s."), 23.456), "Fractional retry seconds.");
Check(Near(Hint("429 Too Many Requests, Retry-After: 30"), 30), "Retry-After seconds without unit.");
Check(Near(Hint("5-hour limit reached - resets 3am"), 5 * 3600), "A clock time alone is the next occurrence.");
long epochNow = (long)(nowUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
Check(Near(Hint("Claude AI usage limit reached|" + (epochNow + 3600)), 3600) && Hint("Claude AI usage limit reached|" + (epochNow - 60)) == null, "Epoch reset of Claude Code.");
Check(Near(Hint("limit reached, resets at 2026-09-30T01:00:00Z"), 3 * 3600), "ISO time with zone.");
Check(Near(Hint("Your plan's limit for Codex is used up for now. Try again later, or pick another AI in the settings. (try again in 5 minutes)"), 300), "A failed 'try again later' does not hide the later hint.");
Check(Hint("Try again later, or pick another AI in the settings.") == null, "No hint: null (the ladder decides).");
Check(Hint("try again at 9:55 PM") == null, "A clock time just passed is stale, not tomorrow.");
Check(Hint("try again at Sep 1st, 2026 10:00 AM") == null && Hint("try again in 30 days") == null, "Past or implausibly far hints are ignored.");
Check(Hint("try again at 25:99") == null && Hint("resets at Feb 31st") == null && Hint(null) == null && Hint("retry") == null, "Unparsable hints are ignored without errors.");

var bo = new AutopilotBackoffState(); double t = 1000;
Check(bo.OnTurnEnd(true, BackoffTurnResult.Error, 1, true, null, t) == BackoffChange.Started && bo.Kind == AutopilotBackoff.LimitKind && Near(bo.Until - t, 300), "Limit without hint: 5 minutes.");
Check(bo.Active(t + 299) && !bo.Active(t + 300), "The backoff lasts its seconds.");
Check(bo.OnTurnEnd(false, BackoffTurnResult.Error, 1, true, null, t + 10) == BackoffChange.None && Near(bo.Until - t, 300), "A chat limit error while waiting does not climb the ladder.");
Check(bo.OnTurnEnd(false, BackoffTurnResult.Error, 1, true, 3600, t + 20) == BackoffChange.Extended && Near(bo.Until - (t + 20), 3600) && bo.FromHint, "A later provider hint extends the backoff.");
Check(bo.Expire(t + 3620) && !bo.Active(t + 3620) && bo.EndReason == "expired", "Expiry ends the backoff; the next turn is the probe.");
Check(bo.OnTurnEnd(true, BackoffTurnResult.Error, 1, true, null, t + 4000) == BackoffChange.Started && Near(bo.LastSeconds, 600), "Second limit: 10 minutes.");
bo.Expire(t + 5000); bo.OnTurnEnd(true, BackoffTurnResult.Error, 1, true, null, t + 5000);
Check(Near(bo.LastSeconds, 1200), "Third limit: 20 minutes.");
for (int i = 0; i < 3; i++) { bo.Expire(t + 10000 * (i + 1)); bo.OnTurnEnd(true, BackoffTurnResult.Error, 1, true, null, t + 10000 * (i + 1)); }
Check(Near(bo.LastSeconds, 3600), "The limit ladder stops at 60 minutes.");
Check(bo.OnTurnEnd(false, BackoffTurnResult.Good, 5, false, null, t + 30010) == BackoffChange.Ended && bo.LimitStep == 0 && !bo.Notified, "A good chat turn ends a limit backoff and resets the ladder.");
Check(bo.OnTurnEnd(true, BackoffTurnResult.Error, 1, true, 5, t + 40000) == BackoffChange.Started && Near(bo.LastSeconds, AutopilotBackoff.MinHintSeconds), "A tiny provider hint never spins faster than the minimum.");

var spin = new AutopilotBackoffState(); t = 0;
Check(spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t) == BackoffChange.None && spin.OnTurnEnd(true, BackoffTurnResult.Error, 2, false, null, t + 20) == BackoffChange.None, "Two fast errors do not back off yet.");
Check(spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 40) == BackoffChange.Started && spin.Kind == AutopilotBackoff.SpinKind && Near(spin.LastSeconds, 30), "Three fast errors in a row: 30 s.");
spin.Expire(t + 70);
Check(spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 71) == BackoffChange.Started && Near(spin.LastSeconds, 120), "The next immediate failure: 2 minutes.");
spin.Expire(t + 200); spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 200);
Check(Near(spin.LastSeconds, 300), "Then 5 minutes.");
spin.Expire(t + 600); spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 600);
Check(Near(spin.LastSeconds, 300), "The spin ladder stops at 5 minutes.");
Check(spin.OnTurnEnd(false, BackoffTurnResult.Good, 3, false, null, t + 610) == BackoffChange.None && spin.Active(t + 610), "A good chat turn does not end a spin backoff of the autopilot.");
spin.Expire(t + 1000);
Check(spin.OnTurnEnd(true, BackoffTurnResult.Good, 30, false, null, t + 1000) == BackoffChange.None && spin.SpinStep == 0 && spin.FastErrors == 0, "A good autopilot turn resets the spin ladder.");
spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 1100); spin.OnTurnEnd(true, BackoffTurnResult.Error, 10, false, null, t + 1200);
Check(spin.OnTurnEnd(true, BackoffTurnResult.Error, 1, false, null, t + 1300) == BackoffChange.None && spin.FastErrors == 1, "A slow error breaks the streak.");
spin.OnTurnEnd(true, BackoffTurnResult.Other, 0, false, null, t + 1400);
Check(spin.FastErrors == 0, "A cancelled turn breaks the streak.");
Check(spin.OnTurnEnd(false, BackoffTurnResult.Error, 0.5, false, null, t + 1500) == BackoffChange.None && spin.FastErrors == 0, "Chat errors never count as autopilot spin.");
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
