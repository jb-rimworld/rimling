using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // Autopilot helpers owned by the Brain (round 4):
    //  - notebook: the autopilot's own notes, hidden from the player's chat. scope "colony" lives in the save
    //    (GameComponent_Rimling.notebook), scope "lessons" is ONE file for all games (Rimling/lessons.md), so Rimling
    //    gets a bit wiser with every colony.
    //  - schedule_wakeup: the model asks to be woken after some time and/or when conditions become true
    //    (mood, construction finished, idle colonists, research done, ...). Checked by WakeupEngine from BrainModes.
    [RimlingToolProvider]
    public static class AutopilotTools
    {
        public const string NotebookTool = "notebook";
        public const string WakeupTool = "schedule_wakeup";
        public const int ColonyNotebookCap = 32000; // save storage guard; never silently evict notes
        public const int LessonsCap = 48000;
        public const int MaxWakeups = 128; // storage protection, not a reasoning/action budget

        internal static readonly string[] ConditionTypes =
        {
            "mood_below", "idle_colonists", "construction_done", "research_done", "food_days_below", "item_below", "item_above",
            "colonist_downed", "mental_break", "enemies_gone", "enemies_present", "hour_is", "outdoor_temp_below", "outdoor_temp_above", "pawn_idle"
        };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = NotebookTool,
                Category = "meta",
                Description =
                    "Your own notebook (the player does not see it in the chat). scope \"colony\" (default): notes for THIS colony, saved with the game - " +
                    "keep your picture of the colony and your plan here: colonists and their roles, the map and season plan, which mods matter and how you use " +
                    "them, observed facts and public plans; track open projects with colony_tasks. Do not store private model reasoning. scope \"lessons\": ONE shared file for ALL games - short, general lessons you learned " +
                    "(e.g. 'check that walls never enclose animals', 'with Combat Extended set loadouts early'); write one only when you truly learned " +
                    "something from an observed outcome, include relevant mod/game prerequisites, and keep it general, never colony details. Check applicability before reusing an old lesson. action: read | append (add lines) | write (replace the whole notebook of that scope; " +
                    "use it to tidy up: keep it current, remove what is done or wrong) | remove (lines containing the given text). The colony notebook is shown to you " +
                    "in [CONTEXT] of autopilot turns; lessons too (the newest part).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"action\":{\"type\":\"string\",\"enum\":[\"read\",\"append\",\"write\",\"remove\"],\"description\":\"What to do.\"}," +
                                   "\"scope\":{\"type\":\"string\",\"enum\":[\"colony\",\"lessons\"],\"description\":\"colony (this save, default) or lessons (all games).\"}," +
                                   "\"text\":{\"type\":\"string\",\"description\":\"append/write: the text (several lines allowed). remove: text the lines to remove contain.\"}}," +
                                   "\"required\":[\"action\"]}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = Notebook
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = WakeupTool,
                Category = "meta",
                Description =
                    "Autopilot only: ask to be woken up again later - after some time and/or as soon as conditions are true - instead of waiting for the regular " +
                    "check. Use it for things you want to follow up on: 'wake me when the new bedroom is built', 'in 60 s check whether the fire is out', 'when " +
                    "someone's mood drops below 30 %', 'when research is done pick the next project', 'when colonists stand idle'. Raids, fights and other " +
                    "dangers wake you anyway. A wake-up fires once. action add (default) | list | cancel (id, or all). " +
                    "Time: after_seconds (real seconds of running game, 10-3600) and/or after_game_hours (0.1-240; 1 game hour = 2500 ticks, about 42 s at " +
                    "normal speed). conditions (mode any = first true one, all = all at once): mood_below {value 0-100, optional pawn}; idle_colonists " +
                    "{value = how many}; construction_done {optional def: that building}; research_done {optional def: that project, default the current one}; " +
                    "food_days_below {value}; item_below / item_above {def, value}; colonist_downed; mental_break; enemies_gone; enemies_present; hour_is {value 0-23}; " +
                    "outdoor_temp_below / outdoor_temp_above {value °C}; pawn_idle {pawn}. With conditions AND a time, it fires on whichever comes first. " +
                    "quiet_until: true = skip regular autopilot checks until a wake-up or effort-derived review; danger and new important events still wake you.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"action\":{\"type\":\"string\",\"enum\":[\"add\",\"list\",\"cancel\"]}," +
                                   "\"reason\":{\"type\":\"string\",\"description\":\"What you want to do when woken (shown back to you then).\"}," +
                                   "\"after_seconds\":{\"type\":\"number\"}," +
                                   "\"after_game_hours\":{\"type\":\"number\"}," +
                                   "\"conditions\":{\"type\":\"array\",\"maxItems\":6,\"items\":{\"type\":\"object\",\"properties\":{" +
                                   "\"type\":{\"type\":\"string\",\"enum\":[" + string.Join(",", ConditionTypes.Select(t => "\"" + t + "\"").ToArray()) + "]}," +
                                   "\"value\":{\"type\":\"number\"},\"pawn\":{\"type\":\"string\"},\"def\":{\"type\":\"string\"}},\"required\":[\"type\"]}}," +
                                   "\"mode\":{\"type\":\"string\",\"enum\":[\"any\",\"all\"]}," +
                                   "\"quiet_until\":{\"type\":\"boolean\"}," +
                                   "\"id\":{\"type\":\"string\",\"description\":\"cancel: the wake-up id, or all.\"}}}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = Wakeup
            });
        }

        static GameComponent_Rimling Comp => BrainModule.Service?.Store?.Component;

        static bool AllowedHere(ToolContext ctx, out ToolResult block)
        {
            block = null;
            // Automatic moments (observations, random wakes) and help offers may not steer later turns.
            var t = ctx?.Turn;
            if (t != null && t.Policy != AgentTurnPolicy.Full)
            {
                block = ToolResult.Fail("not_allowed", "Not in this moment.");
                return false;
            }
            return true;
        }

        // ================= notebook =================

        static string LessonsPath()
        {
            try { return Path.Combine(Path.Combine(GenFilePaths.SaveDataFolderPath, "Rimling"), "lessons.md"); } catch { return null; }
        }

        public static string ReadLessons()
        {
            try
            {
                string p = LessonsPath();
                if (p == null || !File.Exists(p)) return "";
                return XmlSafe.Clean(File.ReadAllText(p)) ?? "";
            }
            catch { return ""; }
        }

        static void WriteLessons(string text)
        {
            string p = LessonsPath();
            if (p == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, text ?? "");
        }

        static ToolResult Notebook(ToolContext ctx, JsonValue a)
        {
            if (!AllowedHere(ctx, out var block)) return block;
            string action = (a?.GetString("action") ?? "read").Trim().ToLowerInvariant();
            bool lessons = string.Equals(a?.GetString("scope"), "lessons", StringComparison.OrdinalIgnoreCase);
            string text = BrainText.StripControl(XmlSafe.Clean(a?.GetString("text") ?? "")).Replace("\r", "").Trim();
            var comp = Comp;
            if (!lessons && comp == null) return ToolResult.Fail("unavailable", "The colony notebook needs a loaded game.");
            int cap = lessons ? LessonsCap : ColonyNotebookCap;
            string cur = lessons ? ReadLessons() : (comp.notebook ?? "");
            string next;
            switch (action)
            {
                case "read":
                    return ToolResult.Success(cur.Trim().Length == 0 ? "(empty)" : cur);
                case "append":
                    if (text.Length == 0) return ToolResult.Fail("invalid_args", "text is empty.");
                    if (lessons)
                    {
                        string day = "";
                        try { day = DateTime.Now.ToString("yyyy-MM-dd"); } catch { }
                        text = string.Join("\n", text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => "- " + l.Trim().TrimStart('-', ' ') + (day.Length > 0 ? " (" + day + ")" : "")).ToArray());
                    }
                    next = cur.TrimEnd() + (cur.Trim().Length > 0 ? "\n" : "") + text;
                    break;
                case "write":
                    next = text;
                    break;
                case "remove":
                    if (text.Length == 0) return ToolResult.Fail("invalid_args", "text is empty.");
                    var kept = cur.Split('\n').Where(l => l.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0).ToArray();
                    next = string.Join("\n", kept);
                    break;
                default:
                    return ToolResult.Fail("invalid_args", "action must be read, append, write or remove.");
            }
            if (next.Length > cap) return ToolResult.Fail("storage_full", "Notebook would exceed " + cap + " characters; no notes were removed. Read and explicitly consolidate it, preserving user requirements and open colony_tasks.");
            try
            {
                if (lessons) WriteLessons(next);
                else comp.notebook = next;
            }
            catch (Exception e) { return ToolResult.Fail("failed", "Could not save: " + e.Message); }
            return ToolResult.Success((lessons ? "Lessons" : "Colony notebook") + " saved (" + next.Length + "/" + cap + " chars).");
        }

        // ================= schedule_wakeup =================

        static ToolResult Wakeup(ToolContext ctx, JsonValue a)
        {
            if (!AllowedHere(ctx, out var block)) return block;
            var comp = Comp;
            if (comp == null) return ToolResult.Fail("unavailable", "Needs a loaded game.");
            string action = (a?.GetString("action") ?? "add").Trim().ToLowerInvariant();
            if (action == "list") return ToolResult.Success(ListText(comp));
            if (action == "cancel")
            {
                string id = (a?.GetString("id") ?? "").Trim();
                if (id.Length == 0) return ToolResult.Fail("invalid_args", "Give id (from list) or \"all\".");
                int n = id.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? comp.wakeups.RemoveAll(w => true)
                    : comp.wakeups.RemoveAll(w => ("w" + w.id).Equals(id, StringComparison.OrdinalIgnoreCase) || w.id.ToString() == id);
                if (comp.wakeups.Count == 0) WakeupEngine.QuietUntil = false;
                return n > 0 ? ToolResult.Success("Cancelled " + n + " wake-up(s).") : ToolResult.NoChange("Wake-up already absent. " + ListText(comp));
            }
            if (action != "add") return ToolResult.Fail("invalid_args", "action must be add, list or cancel.");

            float secs = (float)(a?.GetDouble("after_seconds", -1) ?? -1);
            float hours = (float)(a?.GetDouble("after_game_hours", -1) ?? -1);
            var conds = a?["conditions"] == null ? null : JsonValue.ParseOrNull(a["conditions"].ToJson());
            bool hasConds = conds != null && conds.IsArray && conds.Arr != null && conds.Arr.Count > 0;
            if (secs <= 0 && hours <= 0 && !hasConds) return ToolResult.Fail("invalid_args", "Give after_seconds, after_game_hours and/or conditions.");
            if (hasConds)
            {
                foreach (var c in conds.Arr)
                {
                    string t = c?.GetString("type");
                    if (t == null || !ConditionTypes.Contains(t)) return ToolResult.Fail("invalid_args", "Unknown condition type '" + t + "'. Known: " + string.Join(", ", ConditionTypes));
                    string err = WakeupEngine.Validate(c);
                    if (err != null) return ToolResult.Fail("invalid_args", err);
                    err = WakeupEngine.Bind(c, ctx?.Map ?? Find.CurrentMap);
                    if (err != null) return ToolResult.Fail("invalid_args", err);
                }
            }
            if (comp.wakeups.Count >= MaxWakeups) return ToolResult.Fail("limit", "You already have " + MaxWakeups + " wake-ups. Cancel one first. " + ListText(comp));
            int now = 0;
            try { now = Find.TickManager.TicksGame; } catch { }
            var w = new SavedWakeup
            {
                id = ++comp.wakeupSeq,
                reason = BrainText.OneLine(a?.GetString("reason") ?? "", 200),
                conditionsJson = hasConds ? conds.ToJson() : "",
                mode = string.Equals(a?.GetString("mode"), "all", StringComparison.OrdinalIgnoreCase) ? "all" : "any",
                secondsLeft = secs > 0 ? Math.Max(10f, Math.Min(3600f, secs)) : -1f,
                dueTick = hours > 0 ? now + (int)(Math.Max(0.1f, Math.Min(240f, hours)) * 2500f) : -1,
                createdTick = now,
                mapId = (ctx?.Map ?? Find.CurrentMap)?.uniqueID ?? -1
            };
            // Already true now? Then the model should act now, not later.
            if (hasConds && WakeupEngine.Check(w, out string met))
                return ToolResult.NoChange("Condition already satisfied (" + met + "). No wake-up scheduled; act now instead of waiting.");
            comp.wakeups.Add(w);
            if (a != null && a.GetBool("quiet_until")) WakeupEngine.QuietUntil = true;
            return ToolResult.Success("Wake-up w" + w.id + " set: " + Describe(w) + (WakeupEngine.QuietUntil ? " Regular checks are paused until a wake-up fires (max 15 min)." : ""));
        }

        internal static string Describe(SavedWakeup w)
        {
            var parts = new List<string>();
            if (w.secondsLeft > 0) parts.Add("in " + (int)w.secondsLeft + " s of play");
            if (w.dueTick > 0)
            {
                int left = 0;
                try { left = w.dueTick - Find.TickManager.TicksGame; } catch { }
                parts.Add("in " + BrainText.Inv(Math.Max(0, left) / 2500f, "0.#") + " game hours");
            }
            if (!string.IsNullOrEmpty(w.conditionsJson))
            {
                var arr = JsonValue.ParseOrNull(w.conditionsJson);
                if (arr != null && arr.IsArray)
                    parts.Add("when " + string.Join(w.mode == "all" ? " and " : " or ", arr.Arr.Select(WakeupEngine.CondText).ToArray()));
            }
            string s = string.Join(", or ", parts.ToArray());
            if (!string.IsNullOrEmpty(w.reason)) s += " -> " + w.reason;
            return s;
        }

        static string ListText(GameComponent_Rimling comp)
        {
            if (comp.wakeups.Count == 0) return "No wake-ups scheduled.";
            var sb = new StringBuilder("Wake-ups:");
            foreach (var w in comp.wakeups) sb.Append("\n- w").Append(w.id).Append(": ").Append(Describe(w));
            return sb.ToString();
        }

        internal static string ContextLine(GameComponent_Rimling comp)
        {
            if (comp == null || comp.wakeups.Count == 0) return null;
            return "Your scheduled wake-ups: " + string.Join("; ", comp.wakeups.Select(w => "w" + w.id + " " + Describe(w)).ToArray());
        }
    }

    // Evaluates the scheduled wake-ups (MAIN THREAD, from BrainModes.SlowUpdate while an autopilot runs).
    internal static class WakeupEngine
    {
        public static bool QuietUntil;         // the model asked to skip regular cycles until a wake-up fires
        public static float QuietSeconds;      // how long the quiet phase already lasts (max 15 min)
        static float checkAccum;
        static bool legacyBound;
        public static void Reset() { checkAccum = 0; QuietUntil = false; QuietSeconds = 0; legacyBound = false; }

        // Returns the trigger text of the first due wake-up (and removes it), or null.
        public static string Poll(GameComponent_Rimling comp, float dt, bool unpaused)
        {
            if (comp == null || comp.wakeups == null || comp.wakeups.Count == 0) { QuietUntil = false; return null; }
            if (!legacyBound) { legacyBound = true; BindLegacy(comp); }
            if (unpaused)
                foreach (var w in comp.wakeups) if (w.secondsLeft > 0) w.secondsLeft = Math.Max(0.01f, w.secondsLeft - dt);
            checkAccum += dt;
            if (checkAccum < 2f) return null;
            checkAccum = 0f;
            int now = 0;
            try { now = Find.TickManager.TicksGame; } catch { }
            foreach (var w in comp.wakeups)
            {
                string why = null;
                if (w.secondsLeft > 0 && w.secondsLeft <= 0.02f) why = "time is up";
                else if (w.dueTick > 0 && now >= w.dueTick) why = "time is up";
                else if (!string.IsNullOrEmpty(w.conditionsJson) && Check(w, out string met)) why = met;
                if (why == null) continue;
                comp.wakeups.Remove(w);
                // The WAKEUP trigger itself delivers this; the inbox only keeps it listed for that turn.
                ColonyOperations.MarkDelivered(ColonyOperations.Enqueue(comp, "wakeup:" + w.id, (w.reason ?? "") + " (" + why + ")", w.mapId, 1), "wakeup_trigger");
                QuietUntil = false;
                QuietSeconds = 0f;
                return "WAKEUP w" + w.id + " (" + why + ")" + (string.IsNullOrEmpty(w.reason) ? "" : ": you wanted to " + w.reason);
            }
            return null;
        }

        public static string Validate(JsonValue c)
        {
            string t = c.GetString("type");
            switch (t)
            {
                case "mood_below": case "food_days_below": case "hour_is": case "outdoor_temp_below": case "outdoor_temp_above":
                    if (!c.Has("value")) return t + " needs value.";
                    break;
                case "item_below": case "item_above":
                    if (!c.Has("value") || string.IsNullOrEmpty(c.GetString("def"))) return t + " needs def and value.";
                    if (FindThingDef(c.GetString("def")) == null) return "Unknown thing '" + c.GetString("def") + "' (use a defName, see list_defs).";
                    break;
                case "pawn_idle":
                    if (string.IsNullOrEmpty(c.GetString("pawn"))) return "pawn_idle needs pawn.";
                    break;
                case "construction_done":
                    if (!string.IsNullOrEmpty(c.GetString("def")) && FindBuildable(c.GetString("def")) == null) return "Unknown building '" + c.GetString("def") + "'.";
                    break;
                case "research_done":
                    if (!string.IsNullOrEmpty(c.GetString("def")) && FindResearch(c.GetString("def")) == null) return "Unknown research project '" + c.GetString("def") + "'.";
                    break;
            }
            return null;
        }

        // Saves from before bound conditions hold construction_done without sites or research_done without def; those
        // never fire now. Bind them once to the current project/sites of their map. Nothing left to bind means the
        // old condition (no pending construction / no current project) already holds, so it fires as it used to.
        static void BindLegacy(GameComponent_Rimling comp)
        {
            foreach (var w in comp.wakeups)
            {
                var arr = JsonValue.ParseOrNull(w.conditionsJson);
                if (arr == null || !arr.IsArray) continue;
                var map = w.mapId < 0 ? Find.CurrentMap : Find.Maps.FirstOrDefault(m => m.uniqueID == w.mapId);
                bool changed = false;
                foreach (var c in arr.Arr)
                {
                    string type = c?.GetString("type");
                    if (!(type == "construction_done" && c["sites"]?.IsArray != true) && !(type == "research_done" && string.IsNullOrEmpty(c.GetString("def")))) continue;
                    changed = true;
                    string err = null;
                    try { err = Bind(c, map); } catch (Exception e) { err = e.GetType().Name; }
                    if (err != null) c.Set("legacy_done", true);
                }
                if (!changed) continue;
                w.conditionsJson = arr.ToJson();
                if (w.mapId < 0 && map != null) w.mapId = map.uniqueID;
            }
        }

        // Bind a condition to the actual project/map/build sites NOW. A later auto-selected research
        // project or a cancelled blueprint must not masquerade as the completion we wanted to see.
        public static string Bind(JsonValue c, Map map)
        {
            if (map == null) return "Condition needs a loaded map.";
            string type = c.GetString("type");
            if (type == "research_done" && string.IsNullOrEmpty(c.GetString("def")))
            {
                var project = Find.ResearchManager?.GetProject();
                if (project == null) return "No current research project; supply a specific def.";
                c.Set("def", project.defName);
            }
            if (type == "construction_done")
            {
                string def = c.GetString("def");
                var target = string.IsNullOrEmpty(def) ? null : FindBuildable(def);
                var sites = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint)
                    .Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                    .Where(t => t.Faction == Faction.OfPlayer && t.def.entityDefToBuild is ThingDef &&
                        (target == null || t.def.entityDefToBuild == target)).ToList();
                if (sites.Count == 0) return "No matching construction sites to track. Check the building itself or use colony_tasks building_at.";
                var bound = JsonValue.NewArray();
                foreach (var site in sites) bound.Add(JsonValue.NewObject().Set("def", site.def.entityDefToBuild.defName)
                    .Set("x", site.Position.x).Set("z", site.Position.z));
                c.Set("sites", bound);
            }
            return null;
        }

        public static string CondText(JsonValue c)
        {
            if (c == null) return "?";
            string t = c.GetString("type") ?? "?";
            string s = t;
            if (c.Has("pawn")) s += " " + c.GetString("pawn");
            if (c.Has("def")) s += " " + c.GetString("def");
            if (c.Has("value")) s += " " + BrainText.Inv((float)c.GetDouble("value"), "0.#");
            return s;
        }

        public static bool Check(SavedWakeup w, out string met)
        {
            met = null;
            var arr = JsonValue.ParseOrNull(w.conditionsJson);
            if (arr == null || !arr.IsArray || arr.Arr.Count == 0) return false;
            // Old unscoped wake-ups remain on the current map; new ones are never silently retargeted.
            var map = w.mapId < 0 ? Find.CurrentMap : Find.Maps.FirstOrDefault(m => m.uniqueID == w.mapId);
            if (map == null) return false;
            bool all = w.mode == "all";
            var mets = new List<string>();
            foreach (var c in arr.Arr)
            {
                bool ok;
                try { ok = Eval(c, map); } catch { ok = false; }
                if (ok) { mets.Add(CondText(c)); if (!all) { met = mets[0]; return true; } }
                else if (all) return false;
            }
            if (all && mets.Count > 0) { met = string.Join(" and ", mets.ToArray()); return true; }
            return false;
        }

        static IEnumerable<Pawn> Colonists(Map map) => map.mapPawns.FreeColonistsSpawned.Where(p => p != null && !p.Dead);

        static bool Matches(Pawn p, string q)
        {
            if (p == null || string.IsNullOrEmpty(q)) return false;
            q = q.Trim();
            try
            {
                if (string.Equals(p.ThingID, q, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(p.LabelShort, q, StringComparison.OrdinalIgnoreCase)) return true;
                if (p.Name != null && (string.Equals(p.Name.ToStringShort, q, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name.ToStringFull, q, StringComparison.OrdinalIgnoreCase))) return true;
            }
            catch { }
            return false;
        }

        static bool Eval(JsonValue c, Map map)
        {
            string t = c.GetString("type");
            float v = (float)c.GetDouble("value", 0);
            string pawn = c.GetString("pawn");
            string def = c.GetString("def");
            switch (t)
            {
                case "mood_below":
                {
                    float lim = v > 1f ? v / 100f : v;
                    return Colonists(map).Any(p => (string.IsNullOrEmpty(pawn) || Matches(p, pawn)) && p.needs?.mood != null && p.needs.mood.CurLevelPercentage < lim);
                }
                case "idle_colonists":
                    return Colonists(map).Count(p => !p.Drafted && p.mindState != null && p.mindState.IsIdle) >= Math.Max(1, (int)v);
                case "pawn_idle":
                    return Colonists(map).Any(p => Matches(p, pawn) && !p.Drafted && p.mindState != null && p.mindState.IsIdle);
                case "construction_done":
                {
                    if (c.GetBool("legacy_done")) return true; // see BindLegacy
                    var sites = c["sites"];
                    if (sites?.IsArray != true || sites.Arr.Count == 0) return false; // legacy unbound outcome is unknown
                    return sites.Arr.All(site =>
                    {
                        var pos = new IntVec3(site.GetInt("x"), 0, site.GetInt("z"));
                        return pos.InBounds(map) && pos.GetThingList(map).Any(th => th is Building && th.Faction == Faction.OfPlayer && th.def.defName == site.GetString("def"));
                    });
                }
                case "research_done":
                {
                    var rm = Find.ResearchManager;
                    if (c.GetBool("legacy_done")) return true; // see BindLegacy
                    if (!string.IsNullOrEmpty(def)) { var p = FindResearch(def); return p != null && p.IsFinished; }
                    return false; // legacy unbound research is unknown, never infer completion from an empty queue
                }
                case "food_days_below":
                {
                    float d = PromptBuilder.FoodDays(map);
                    return d >= 0f && d < v;
                }
                case "item_below":
                case "item_above":
                {
                    var td = FindThingDef(def);
                    if (td == null) return false;
                    int n = CountOf(map, td);
                    return t == "item_below" ? n < v : n > v;
                }
                case "colonist_downed":
                    return Colonists(map).Any(p => p.Downed) || map.mapPawns.FreeColonists.Any(p => p.Spawned && p.Downed);
                case "mental_break":
                    return map.mapPawns.FreeColonistsSpawned.Any(p => p.InMentalState);
                case "enemies_gone":
                    return !GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out _);
                case "enemies_present":
                    return GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out _);
                case "hour_is":
                    return GenLocalDate.HourOfDay(map) == (int)v;
                case "outdoor_temp_below":
                    return map.mapTemperature.OutdoorTemp < v;
                case "outdoor_temp_above":
                    return map.mapTemperature.OutdoorTemp > v;
            }
            return false;
        }

        static int CountOf(Map map, ThingDef td)
        {
            try { if (td.CountAsResource) return map.resourceCounter.GetCount(td); } catch { }
            int n = 0;
            foreach (var th in map.listerThings.ThingsOfDef(td)) if (!th.IsForbidden(Faction.OfPlayer)) n += th.stackCount;
            return n;
        }

        static ThingDef FindThingDef(string q)
        {
            if (string.IsNullOrEmpty(q)) return null;
            var d = DefDatabase<ThingDef>.GetNamedSilentFail(q.Trim());
            if (d != null) return d;
            return DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(x => string.Equals(x.label, q.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        static ThingDef FindBuildable(string q)
        {
            var d = FindThingDef(q);
            return d != null && d.BuildableByPlayer ? d : (d?.entityDefToBuild as ThingDef) ?? (d != null && d.category == ThingCategory.Building ? d : null);
        }

        static ResearchProjectDef FindResearch(string q)
        {
            if (string.IsNullOrEmpty(q)) return null;
            var d = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(q.Trim());
            if (d != null) return d;
            return DefDatabase<ResearchProjectDef>.AllDefsListForReading.FirstOrDefault(x => string.Equals(x.label, q.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }
}
