using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    [RimlingToolProvider]
    public static class ColonyOperations
    {
        static int Tick => Find.TickManager?.TicksGame ?? 0;
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "colony_tasks", Category = "meta", Scope = ToolScope.InGame, Tier = ToolTier.Observe,
                Description = "Durable colony goals and observed outcomes, saved with the game. list/add/update/check/cancel; events/ack for durable event inbox. " +
                    "A task is completed only when ALL success predicates are observed, never merely because a tool accepted an order. " +
                    "Predicates: building_at {def,x,z}; research_done {def}; item_count {def,value}; pawn_safe {pawn}; pawn_tended {pawn}. " +
                    "Use real ids/defs. dependencies are existing task ids; reservations [{def,count}] are planning reservations, not physical locks. " +
                    "For unsupported outcomes record a waiting task and inspect native state; do not invent completion. " +
                    "update permits planned/ready/running/waiting/blocked/superseded plus a factual blocker. Do not store private reasoning. " +
                    "events lists unacknowledged events; ack requires event_ids. offset/limit paginate all lists.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"add\",\"update\",\"check\",\"cancel\",\"events\",\"ack\"]}," +
                    "\"id\":{\"type\":\"string\"},\"title\":{\"type\":\"string\"},\"status\":{\"type\":\"string\",\"enum\":[\"planned\",\"ready\",\"running\",\"waiting\",\"blocked\",\"superseded\"]}," +
                    "\"blocker\":{\"type\":\"string\"},\"due_tick\":{\"type\":\"integer\"},\"map_id\":{\"type\":\"integer\"}," +
                    "\"dependencies\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
                    "\"success\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{" +
                    "\"type\":{\"type\":\"string\",\"enum\":[\"building_at\",\"research_done\",\"item_count\",\"pawn_safe\",\"pawn_tended\"]}," +
                    "\"def\":{\"type\":\"string\"},\"pawn\":{\"type\":\"string\"},\"value\":{\"type\":\"number\"},\"x\":{\"type\":\"integer\"},\"z\":{\"type\":\"integer\"}},\"required\":[\"type\"]}}," +
                    "\"reservations\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"def\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"}},\"required\":[\"def\",\"count\"]}}," +
                    "\"event_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"}},\"include_closed\":{\"type\":\"boolean\"}," +
                    "\"offset\":{\"type\":\"integer\"},\"limit\":{\"type\":\"integer\"}},\"required\":[\"action\"]}",
                Execute = Invoke
            });
        }

        static ToolResult Invoke(ToolContext ctx, JsonValue a)
        {
            var c = GameComponent_Rimling.Get();
            if (c == null) return ToolResult.Fail("unavailable", "No loaded colony.");
            string action = a.GetString("action") ?? "list";
            if (ctx?.Turn != null && ctx.Turn.Policy != AgentTurnPolicy.Full && action != "list" && action != "events")
                return ToolResult.Fail("not_allowed", "This turn may only observe plans.");
            if (ctx?.DryRun == true && action != "list" && action != "events") return ToolResult.NoChange("Would update the saved task ledger.");
            int offset = Math.Max(0, a.GetInt("offset", 0)), limit = Math.Max(1, Math.Min(100, a.GetInt("limit", 20)));
            if (action == "list")
            {
                var all = c.operations.Where(o => a.GetBool("include_closed") || !o.Terminal).ToList();
                return ToolResult.NoChange("Saved colony tasks.", Page(all.Skip(offset).Take(limit).Select(ToJson), all.Count, offset, limit));
            }
            if (action == "events")
            {
                var all = c.agentEvents.Where(e => !e.acknowledged).OrderByDescending(e => e.severity).ThenBy(e => e.id).ToList();
                return ToolResult.NoChange("Pending events (delivered is not acknowledged).", Page(all.Skip(offset).Take(limit).Select(EventJson), all.Count, offset, limit));
            }
            if (action == "ack")
            {
                var ids = a["event_ids"];
                if (ids == null || !ids.IsArray) return ToolResult.Fail("invalid_args", "event_ids must be an array.");
                int changed = 0;
                foreach (var id in ids.Arr)
                {
                    int.TryParse(id.ToJson(), out int n);
                    var e = c.agentEvents.FirstOrDefault(x => x.id == n);
                    if (e == null || e.acknowledged) continue;
                    e.acknowledged = true; changed++;
                    SessionLog.Write("agent_event_ack", o => o.Set("event", n).Set("turn", ctx?.Turn?.TurnId ?? 0));
                }
                return ToolResult.NoChange("Acknowledged " + changed + " event(s).");
            }
            if (action == "add")
            {
                string title = BrainText.OneLine(a.GetString("title"), 300);
                if (string.IsNullOrWhiteSpace(title)) return ToolResult.Fail("invalid_args", "title is required.");
                var map = ctx?.Map ?? Find.CurrentMap;
                if (a.Has("map_id")) map = Find.Maps.FirstOrDefault(m => m.uniqueID == a.GetInt("map_id"));
                if (map == null) return ToolResult.Fail("not_found", "Loaded map not found.");
                var duplicate = c.operations.FirstOrDefault(o => !o.Terminal && o.mapId == map.uniqueID && o.title == title);
                if (duplicate != null) return ToolResult.NoChange("Task already exists.", ToJson(duplicate));
                var deps = a.GetStringList("dependencies");
                if (deps.Any(id => !c.operations.Any(o => o.id == id))) return ToolResult.Fail("not_found", "Every dependency must reference an existing task.");
                var predicates = a["success"] ?? JsonValue.NewArray();
                string err = ValidatePredicates(predicates, map);
                if (err != null) return ToolResult.Fail("invalid_args", err);
                var reservations = a["reservations"] ?? JsonValue.NewArray();
                err = ValidateReservations(c, reservations, map);
                if (err != null) return ToolResult.Fail("blocked", err);
                var task = new SavedOperation { id = "task-" + (++c.operationSeq), title = title, mapId = map.uniqueID,
                    predicates = predicates.ToJson(), reservations = reservations.ToJson(), dependencies = deps,
                    createdTick = Tick, updatedTick = Tick, nextCheckTick = Tick + RecheckTicks,
                    dueTick = a.GetInt("due_tick", -1), provenance = (ctx?.Caller.ToString() ?? "unknown") + ":turn-" + (ctx?.Turn?.TurnId ?? 0) };
                c.operations.Add(task);
                Log(task, "created");
                return ToolResult.NoChange("Task saved; check verifies its outcome in the simulation.", ToJson(task));
            }
            var t = c.operations.FirstOrDefault(o => o.id == a.GetString("id"));
            if (t == null) return action == "cancel" ? ToolResult.NoChange("Task already absent.") : ToolResult.Fail("not_found", "Unknown task id.");
            if (action == "check") { Check(c, t); return ToolResult.NoChange(t.evidence, ToJson(t)); }
            if (action == "cancel")
            {
                if (!t.Terminal) { t.status = "cancelled"; t.updatedTick = Tick; Log(t, "cancelled"); }
                return ToolResult.NoChange("Task cancelled; physical orders must be cancelled separately when appropriate.", ToJson(t));
            }
            if (action != "update") return ToolResult.Fail("invalid_args", "Unknown action.");
            if (t.Terminal) return ToolResult.Fail("blocked", "Task is closed; create a new task for new work.");
            string state = a.GetString("status") ?? t.status;
            if (!new[] { "planned", "ready", "running", "waiting", "blocked", "superseded" }.Contains(state))
                return ToolResult.Fail("invalid_args", "Completion requires check with observed success predicates.");
            if (a.Has("blocker")) t.blocker = BrainText.OneLine(a.GetString("blocker"), 500);
            t.status = state; t.updatedTick = Tick;
            if (a.Has("due_tick")) t.dueTick = a.GetInt("due_tick", -1);
            Log(t, "updated");
            return ToolResult.NoChange("Task updated.", ToJson(t));
        }

        static int RecheckTicks => EffortProfile.ForSettings(RimlingMod.Settings).PlannedRecheckTicks;
        static JsonValue Page(IEnumerable<JsonValue> items, int total, int offset, int limit)
        {
            var rows = JsonValue.NewArray(); foreach (var i in items) rows.Add(i);
            return JsonValue.NewObject().Set("items", rows).Set("total", total).Set("offset", offset)
                .Set("has_more", offset + limit < total).Set("next_offset", Math.Min(total, offset + limit));
        }
        static JsonValue ToJson(SavedOperation t) => JsonValue.NewObject().Set("id", t.id).Set("title", t.title).Set("status", t.status)
            .Set("map_id", t.mapId).Set("created_tick", t.createdTick).Set("observed_tick", t.updatedTick).Set("next_check_tick", t.nextCheckTick)
            .Set("due_tick", t.dueTick).Set("checks", t.checks).Set("blocker", t.blocker).Set("evidence", t.evidence)
            .Set("success", JsonValue.ParseOrNull(t.predicates)).Set("reservations", JsonValue.ParseOrNull(t.reservations))
            .Set("dependencies", JsonValue.ArrayOf(t.dependencies)).Set("provenance", t.provenance);
        static JsonValue EventJson(SavedAgentEvent e) => JsonValue.NewObject().Set("id", e.id).Set("text", e.text).Set("kind", e.key)
            .Set("map_id", e.mapId).Set("severity", e.severity).Set("count", e.count).Set("first_tick", e.firstTick)
            .Set("last_tick", e.lastTick).Set("delivered_tick", e.deliveredTick);
        static void Log(SavedOperation t, string change) => SessionLog.Write("operation", o => o.Set("change", change).Set("operation", ToJson(t)));

        static string ValidatePredicates(JsonValue predicates, Map map)
        {
            if (!predicates.IsArray) return "success must be an array.";
            foreach (var p in predicates.Arr)
            {
                string kind = p?.GetString("type");
                switch (kind)
                {
                    case "building_at":
                        var d = DefDatabase<ThingDef>.GetNamedSilentFail(p.GetString("def") ?? "");
                        if (d == null || d.category != ThingCategory.Building || !p.Has("x") || !p.Has("z") ||
                            !new IntVec3(p.GetInt("x"), 0, p.GetInt("z")).InBounds(map)) return "building_at needs a real building def and in-bounds x/z.";
                        break;
                    case "research_done":
                        if (DefDatabase<ResearchProjectDef>.GetNamedSilentFail(p.GetString("def") ?? "") == null) return "research_done needs a real research def.";
                        break;
                    case "item_count":
                        if (DefDatabase<ThingDef>.GetNamedSilentFail(p.GetString("def") ?? "") == null || p.GetDouble("value", -1) < 0) return "item_count needs a real def and non-negative value.";
                        break;
                    case "pawn_safe": case "pawn_tended":
                        if (!map.mapPawns.AllPawnsSpawned.Any(x => x.ThingID == p.GetString("pawn"))) return kind + " needs a spawned pawn ThingID on this map.";
                        break;
                    default: return "Unsupported success predicate: " + kind;
                }
            }
            return null;
        }
        static string ValidateReservations(GameComponent_Rimling c, JsonValue rows, Map map)
        {
            if (!rows.IsArray) return "reservations must be an array.";
            var requested = new Dictionary<string, long>();
            foreach (var r in rows.Arr)
            {
                string def = r?.GetString("def") ?? ""; int count = r?.GetInt("count", -1) ?? -1;
                if (count < 1 || DefDatabase<ThingDef>.GetNamedSilentFail(def) == null) return "Each reservation needs a real def and positive count.";
                requested[def] = (requested.TryGetValue(def, out long prev) ? prev : 0) + count;
            }
            foreach (var r in requested)
            {
                long reserved = 0;
                foreach (var t in c.operations.Where(x => !x.Terminal && x.mapId == map.uniqueID))
                {
                    var old = JsonValue.ParseOrNull(t.reservations);
                    if (old?.IsArray == true) reserved += old.Arr.Where(x => x.GetString("def") == r.Key).Sum(x => (long)x.GetInt("count"));
                }
                int available = map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamedSilentFail(r.Key))
                    .Where(x => !x.IsForbidden(Faction.OfPlayer) && !x.Position.Fogged(map)).Sum(x => x.stackCount);
                if (reserved + r.Value > available) return r.Key + ": " + available + " observed, " + reserved + " already reserved; requested " + r.Value + ". Inspect or revise other tasks first.";
            }
            return null;
        }

        public static void Poll(GameComponent_Rimling c)
        {
            if (c == null) return;
            foreach (var t in c.operations.Where(x => !x.Terminal && x.nextCheckTick <= Tick).ToList())
            {
                string before = t.status + "|" + t.evidence + "|" + t.blocker; Check(c, t);
                if (before != t.status + "|" + t.evidence + "|" + t.blocker)
                    Enqueue(c, "operation:" + t.id, t.title + ": " + t.status + ". " + t.evidence, t.mapId, t.status == "blocked" ? 2 : 1);
            }
        }
        static void Check(GameComponent_Rimling c, SavedOperation t)
        {
            if (t.Terminal) return;
            t.updatedTick = Tick; t.nextCheckTick = Tick + RecheckTicks; t.checks++;
            var dependency = t.dependencies.Select(id => c.operations.FirstOrDefault(x => x.id == id)).FirstOrDefault(x => x == null || x.status != "completed");
            if (t.dependencies.Any(id => !c.operations.Any(x => x.id == id && x.status == "completed")))
            { t.status = "waiting"; t.evidence = "Dependency not complete: " + (dependency?.id ?? "missing"); Log(t, "checked"); return; }
            var map = Find.Maps.FirstOrDefault(m => m.uniqueID == t.mapId);
            if (map == null) { t.status = "blocked"; t.evidence = "Map is not loaded; outcome unknown."; Log(t, "checked"); return; }
            var predicates = JsonValue.ParseOrNull(t.predicates);
            if (predicates?.IsArray != true || predicates.Arr.Count == 0)
            { t.evidence = "No automatic success predicate. Inspect the outcome; accepted orders are not completion."; Log(t, "checked"); return; }
            var states = new List<string>(); var satisfied = new List<bool?>();
            foreach (var p in predicates.Arr)
            {
                bool ok = false; string kind = p.GetString("type"), detail = "";
                try
                {
                    switch (kind)
                    {
                        case "building_at":
                            var cell = new IntVec3(p.GetInt("x"), 0, p.GetInt("z"));
                            ok = cell.InBounds(map) && cell.GetThingList(map).Any(x => x is Building && x.Faction == Faction.OfPlayer && x.def.defName == p.GetString("def"));
                            detail = p.GetString("def") + " at " + cell; break;
                        case "research_done": ok = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(p.GetString("def"))?.IsFinished == true; detail = p.GetString("def"); break;
                        case "item_count":
                            var def = DefDatabase<ThingDef>.GetNamedSilentFail(p.GetString("def"));
                            int n = def == null ? 0 : map.listerThings.ThingsOfDef(def).Where(x => !x.IsForbidden(Faction.OfPlayer) && !x.Position.Fogged(map)).Sum(x => x.stackCount);
                            ok = def != null && n >= p.GetDouble("value"); detail = n + "/" + p.GetDouble("value") + " " + p.GetString("def"); break;
                        case "pawn_safe": case "pawn_tended":
                            var pawn = map.mapPawns.AllPawnsSpawned.FirstOrDefault(x => x.ThingID == p.GetString("pawn"));
                            ok = pawn != null && !pawn.Dead && !pawn.Downed && !pawn.InMentalState && !pawn.IsBurning()
                                && pawn.health != null && pawn.health.hediffSet.BleedRateTotal <= 0
                                && !GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out _);
                            if (kind == "pawn_tended") ok = pawn != null && !pawn.Dead && pawn.health != null && !pawn.health.HasHediffsNeedingTend() && pawn.health.hediffSet.BleedRateTotal <= 0;
                            detail = p.GetString("pawn") + (pawn == null ? " missing (unknown)" : pawn.Dead ? " dead (failure)" : " observed"); break;
                    }
                }
                catch (Exception e) { detail = "unknown: " + e.GetType().Name; }
                satisfied.Add(ok); states.Add(kind + ": " + (ok ? "satisfied " : "pending ") + detail);
            }
            t.evidence = string.Join("; ", states);
            t.status = PlanningRules.Outcome(t.status, satisfied, true, true, Tick, t.dueTick);
            if (t.status == "completed") t.blocker = "";
            else if (t.status == "blocked" && t.dueTick >= 0 && Tick >= t.dueTick) t.blocker = "Due tick passed without verified completion; revise plan or due tick.";
            Log(t, "checked");
        }

        public static void Enqueue(GameComponent_Rimling c, string key, string message, int mapId, int severity)
        {
            if (c == null) return;
            var e = PlanningRules.Enqueue(c.agentEvents, ref c.agentEventSeq, key, BrainText.OneLine(message, 1200), mapId, severity, Tick, out var overflow);
            if (overflow != null) SessionLog.Write("agent_event_overflow", o => o.Set("event", EventJson(overflow)).Set("incoming_kind", key));
            SessionLog.Write("agent_event", o => o.Set("event", EventJson(e)));
        }

        public static string Context(GameComponent_Rimling c)
        {
            if (c == null) return "";
            var sb = new StringBuilder();
            var tasks = c.operations.Where(t => !t.Terminal).OrderBy(t => t.dueTick < 0 ? int.MaxValue : t.dueTick).ToList();
            if (tasks.Count > 0)
            {
                sb.AppendLine("Saved tasks (colony_tasks lists all, check verifies outcomes): " + tasks.Count);
                foreach (var t in tasks.Take(12)) sb.AppendLine(t.id + " [" + t.status + ", map " + t.mapId + "] " + t.title + "; next check " + t.nextCheckTick + "; " + BrainText.OneLine(t.evidence, 200));
            }
            var events = c.agentEvents.Where(e => !e.acknowledged).OrderByDescending(e => e.severity).ThenBy(e => e.id).ToList();
            if (events.Count > 0)
            {
                sb.AppendLine("Unacknowledged events: " + events.Count + ". Inspect, handle and ack event_ids with colony_tasks; historical reports are not live state.");
                foreach (var e in events.Take(10)) sb.AppendLine("event " + e.id + " map " + e.mapId + " tick " + e.lastTick + " x" + e.count + ": " + BrainText.OneLine(e.text, 250));
            }
            return sb.ToString();
        }
    }
}
