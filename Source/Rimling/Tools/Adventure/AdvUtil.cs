using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Adventure
{
    // Shared helpers for the adventure tool set (trade, quests, caravans, operations, combat): translation, guards,
    // argument parsing, pawn references and formatting. Everything here runs on the MAIN THREAD (tool delegates).
    internal static class AdvUtil
    {
        public const string KeyPrefix = "Rimling.Adventure.";
        public const string Category = "adventure";    // tools that change the game
        public const string ReadCategory = "observe";  // read-only helpers

        // ---------- translation (player-visible strings: previews, change lines, undo labels) ----------
        public static string Tx(string key, params NamedArgument[] args)
        {
            try { return (KeyPrefix + key).Translate(args).Resolve(); }
            catch { return key; }
        }

        // ---------- logging (one line per key per minute) ----------
        static readonly Dictionary<string, DateTime> lastLog = new Dictionary<string, DateTime>();
        public static void LogOnce(string where, Exception e)
        {
            try
            {
                var now = DateTime.UtcNow;
                lock (lastLog)
                {
                    if (lastLog.TryGetValue(where, out var t) && (now - t).TotalSeconds < 60) return;
                    lastLog[where] = now;
                }
                RLog.Exception("adventure tools: " + where, e);
            }
            catch { }
        }

        // ---------- guards ----------
        public static bool RequireGame(out ToolResult fail)
        {
            fail = null;
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Find.World == null)
            {
                fail = ToolResult.Fail("unavailable", "No colony is loaded right now (main menu or loading screen).");
                return false;
            }
            return true;
        }

        public static bool RequireMap(out Map map, out ToolResult fail)
        {
            map = null;
            if (!RequireGame(out fail)) return false;
            map = MapContext.Current;
            if (map == null)
            {
                fail = ToolResult.Fail("unavailable", "No map is open (the player is on the world map). Ask them to open a colony map first.");
                return false;
            }
            return true;
        }

        public static ToolResult Invalid(string msg) => ToolResult.Fail("invalid_args", msg);
        public static ToolResult NotFound(string msg) => ToolResult.Fail(msg?.IndexOf("ambiguous", StringComparison.OrdinalIgnoreCase) >= 0 ? "ambiguous" : "not_found", msg);
        public static ToolResult Unavailable(string msg) => ToolResult.Fail("unavailable", msg);

        // Wraps "validate → plan" into the plan-card preview text.
        public static string PreviewOrProblem(ToolResult validationError, Func<string> describe)
        {
            if (validationError != null) return Problem(validationError.Text);
            try { return describe(); }
            catch (Exception e) { LogOnce("preview", e); return Problem(e.Message); }
        }

        // The reason is model-facing English: only English players see it, everyone else gets a translated hint.
        public static string Problem(string reason) =>
            EnglishActive && !string.IsNullOrEmpty(reason) ? Tx("PreviewProblem", Strip(reason)) : Tx("PreviewProblemGeneric");

        static bool EnglishActive
        {
            get { try { return LanguageDatabase.activeLanguage == null || LanguageDatabase.activeLanguage == LanguageDatabase.defaultLanguage; } catch { return true; } }
        }

        // ---------- argument parsing ----------
        public static List<JsonValue> Items(JsonValue v)
        {
            var res = new List<JsonValue>();
            if (v == null || v.IsNull) return res;
            if (v.IsArray) { foreach (var e in v.Arr) if (e != null && !e.IsNull) res.Add(e); }
            else res.Add(v);
            return res;
        }

        public static string Str(JsonValue v) => v == null || v.IsNull ? null : v.AsString()?.Trim();

        public static bool HasAll(JsonValue v)
        {
            foreach (var it in Items(v))
                if (string.Equals(Str(it), "all", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool TryGetInt(JsonValue args, string key, out int value)
        {
            value = 0;
            var v = args?[key];
            return TryInt(v, out value);
        }

        public static bool TryInt(JsonValue v, out int value)
        {
            value = 0;
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { value = (int)Math.Round(v.Number); return true; }
            if (v.IsString)
            {
                var s = v.Str.Trim();
                if (s.StartsWith("#")) s = s.Substring(1).Trim();
                return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }
            return false;
        }

        public static bool TryReadCell(JsonValue obj, Map map, out IntVec3 cell, out string error)
        {
            cell = IntVec3.Invalid;
            error = null;
            if (obj == null || !TryGetInt(obj, "x", out int x) || !TryGetInt(obj, "z", out int z))
            {
                error = "Give a map cell as x and z (numbers).";
                return false;
            }
            cell = new IntVec3(x, 0, z);
            if (map != null && !cell.InBounds(map))
            {
                error = "Cell (" + x + ", " + z + ") is outside the map (size " + map.Size.x + " x " + map.Size.z + ").";
                return false;
            }
            return true;
        }

        // Keeps model-facing payloads below ToolResult.ToModelString's cap (so JSON is never cut in half).
        public const int DataBudget = 9000;
        public static bool AddWithBudget(JsonValue arr, JsonValue item, ref int used, int budget = DataBudget)
        {
            int len = item.ToJson().Length + 1;
            if (used + len > budget && arr.Count > 0) return false;
            arr.Add(item);
            used += len;
            return true;
        }

        // ---------- formatting ----------
        public static JsonValue Pos(IntVec3 c)
        {
            var a = JsonValue.NewArray();
            a.Add(JsonValue.Of(c.x));
            a.Add(JsonValue.Of(c.z));
            return a;
        }

        public static string CellText(IntVec3 c) => "(" + c.x + ", " + c.z + ")";
        public static int Pct(float f) => (int)Math.Round(f * 100f);
        public static string F1(float f) => f.ToString("0.#", CultureInfo.InvariantCulture);

        public static string Trunc(string s, int n)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= n) return s;
            return s.Substring(0, Math.Max(0, n - 1)) + "…";
        }

        // Removes rich-text tags and collapses whitespace (for model-facing text).
        public static string Strip(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            try { s = s.StripTags(); } catch { }
            var sb = new StringBuilder(s.Length);
            bool ws = false;
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c)) { if (!ws) sb.Append(' '); ws = true; }
                else { sb.Append(c); ws = false; }
            }
            return sb.ToString().Trim();
        }

        public static string Label(Def d) => d == null ? "?" : (string.IsNullOrEmpty(d.label) ? d.defName : Strip(d.LabelCap.Resolve()));

        public static string Label(Thing t)
        {
            if (t == null) return "?";
            try { return Strip(t is Pawn p ? p.LabelShortCap : t.LabelCap); } catch { return t.def?.defName ?? "?"; }
        }

        public static string Describe(Thing t)
        {
            if (t == null) return "?";
            var s = Label(t) + " (id " + t.thingIDNumber;
            if (t.Spawned) s += ", at " + t.Position.x + "," + t.Position.z;
            return s + ")";
        }

        // "a, b, c and 3 more" (player visible, translated).
        public static string JoinLimited(IList<string> items, int max = 4)
        {
            if (items == null || items.Count == 0) return "";
            if (items.Count <= max) return string.Join(", ", items);
            var head = new List<string>();
            for (int i = 0; i < max; i++) head.Add(items[i]);
            return Tx("ListMore", string.Join(", ", head), (items.Count - max).ToString(CultureInfo.InvariantCulture));
        }

        public static string CountOf(int count, string label) => Tx("CountOf", count.ToString(CultureInfo.InvariantCulture), label);

        public static string Hours(int ticks) => F1(ticks / 2500f);
        public static string Days(int ticks) => F1(ticks / 60000f);

        public static bool Matches(string name, string q, bool partial)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(q)) return false;
            name = name.Trim();
            if (!partial) return string.Equals(name, q, StringComparison.OrdinalIgnoreCase);
            return q.Length >= 2 && name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Exact matches first, then unique partial matches. Returns the hits of the first pass that finds any.
        public static List<T> MatchByNames<T>(IEnumerable<T> pool, string q, Func<T, IEnumerable<string>> names)
        {
            var list = pool.ToList();
            for (int pass = 0; pass < 2; pass++)
            {
                var hits = list.Where(x => names(x).Any(n => Matches(n, q, pass == 1))).Distinct().ToList();
                if (hits.Count > 0) return hits;
            }
            return new List<T>();
        }

        // Finds a def by defName or label (case-insensitive); unique partial match as fallback.
        public static T FindDef<T>(string q, Func<T, bool> filter, out string error, string what) where T : Def
        {
            error = null;
            if (string.IsNullOrEmpty(q)) { error = what + " is required."; return null; }
            q = q.Trim();
            var exact = DefDatabase<T>.GetNamedSilentFail(q);
            if (exact != null && (filter == null || filter(exact))) return exact;
            var all = DefDatabase<T>.AllDefsListForReading.Where(d => filter == null || filter(d)).ToList();
            var hits = MatchByNames(all, q, d => new[] { d.defName, d.label });
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1)
            {
                error = "'" + q + "' matches several " + what + ": " + string.Join(", ", hits.Take(10).Select(d => d.defName + (d.label != null ? " (" + d.label + ")" : ""))) + (hits.Count > 10 ? ", …" : "") + ". Use the exact defName.";
                return null;
            }
            error = "Unknown " + what + " '" + q + "'.";
            return null;
        }
    }

    // Tiny fluent builder for JSON-Schema parameter objects.
    internal sealed class AdvSchema
    {
        readonly JsonValue props = JsonValue.NewObject();
        readonly List<string> required = new List<string>();

        public static AdvSchema Object() => new AdvSchema();

        public AdvSchema Prop(string name, JsonValue schema, bool isRequired = false)
        {
            props[name] = schema;
            if (isRequired) required.Add(name);
            return this;
        }

        public JsonValue Build()
        {
            var o = JsonValue.NewObject().Set("type", "object");
            o["properties"] = props;
            if (required.Count > 0) o["required"] = JsonValue.ArrayOf(required);
            return o;
        }

        public string ToJson() => Build().ToJson();

        public static JsonValue String(string desc) => JsonValue.NewObject().Set("type", "string").Set("description", desc);

        public static JsonValue Integer(string desc, int? min = null, int? max = null)
        {
            var o = JsonValue.NewObject().Set("type", "integer").Set("description", desc);
            if (min.HasValue) o.Set("minimum", min.Value);
            if (max.HasValue) o.Set("maximum", max.Value);
            return o;
        }

        public static JsonValue Boolean(string desc) => JsonValue.NewObject().Set("type", "boolean").Set("description", desc);

        public static JsonValue Enum(string desc, params string[] values)
        {
            var o = JsonValue.NewObject().Set("type", "string").Set("description", desc);
            o["enum"] = JsonValue.ArrayOf(values);
            return o;
        }

        public static JsonValue Array(JsonValue items, string desc, int? maxItems = null)
        {
            var o = JsonValue.NewObject().Set("type", "array").Set("description", desc);
            o["items"] = items;
            if (maxItems.HasValue) o.Set("maxItems", maxItems.Value);
            return o;
        }

        // Pawn/thing reference: id number (preferred) or name. Declared as string for provider compatibility.
        public static JsonValue Ref(string what) =>
            String(what + ": the id number from a read tool (preferred, e.g. \"1234\") or a unique name.");

        public static JsonValue Pawns(string what, int max = 30) =>
            Array(Ref(what), what + " (ids or names). \"all\" = every colonist on the current map who can take the order.", max);
    }

    // Resolves pawn / thing references on one map: thingIDNumber (preferred), "Thing_…" load id or a unique name.
    internal sealed class AdvRefs
    {
        public readonly Map Map;
        Dictionary<int, Thing> index;

        public AdvRefs(Map map) { Map = map; }

        public static bool TryParseId(JsonValue v, out int id, out string loadId)
        {
            id = -1;
            loadId = null;
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { id = (int)Math.Round(v.Number); return id >= 0; }
            var s = v.AsString()?.Trim();
            if (string.IsNullOrEmpty(s)) return false;
            if (s.StartsWith("#")) s = s.Substring(1).Trim();
            if (s.StartsWith("Thing_", StringComparison.Ordinal)) { loadId = s; return true; }
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id >= 0;
        }

        void BuildIndex()
        {
            index = new Dictionary<int, Thing>();
            if (Map == null) return;
            foreach (var p in Map.mapPawns.AllPawns.ToList())
                if (p != null && !index.ContainsKey(p.thingIDNumber)) index[p.thingIDNumber] = p;
            var all = Map.listerThings.AllThings;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t != null && t.thingIDNumber >= 0 && !index.ContainsKey(t.thingIDNumber)) index[t.thingIDNumber] = t;
            }
        }

        public Thing ThingById(int id)
        {
            if (index == null) BuildIndex();
            return index.TryGetValue(id, out var t) && t != null && !t.Destroyed ? t : null;
        }

        Thing ThingByLoadId(string loadId)
        {
            if (Map == null) return null;
            foreach (var p in Map.mapPawns.AllPawns) if (p.GetUniqueLoadID() == loadId) return p;
            foreach (var t in Map.listerThings.AllThings) if (t.GetUniqueLoadID() == loadId) return t;
            return null;
        }

        public static IEnumerable<string> PawnNames(Pawn p)
        {
            yield return p.LabelShort;
            if (p.Name != null)
            {
                yield return p.Name.ToStringShort;
                yield return p.Name.ToStringFull;
                if (p.Name is NameTriple nt)
                {
                    yield return nt.First;
                    yield return nt.Last;
                    yield return nt.Nick;
                }
            }
            else
            {
                if (p.kindDef != null) yield return p.kindDef.label;
                yield return p.def?.label;
            }
        }

        public static string Candidates(IEnumerable<Thing> list, int max = 8)
        {
            var l = list.Take(max + 1).ToList();
            var s = string.Join("; ", l.Take(max).Select(AdvUtil.Describe));
            if (l.Count > max) s += "; …";
            return s;
        }

        // pool: which pawns count (e.g. controllable colonists). poolName is used in error messages.
        public bool TryPawn(JsonValue r, Func<Pawn, bool> pool, string poolName, out Pawn pawn, out string error)
        {
            pawn = null;
            error = null;
            var raw = AdvUtil.Str(r);
            if (string.IsNullOrEmpty(raw)) { error = "A pawn reference (id or name) is required."; return false; }
            if (Map == null) { error = "No map is open."; return false; }
            if (TryParseId(r, out int id, out string loadId))
            {
                Thing t = loadId != null ? ThingByLoadId(loadId) : ThingById(id);
                pawn = t as Pawn;
                if (pawn == null) { error = t != null ? "Id " + raw + " is " + AdvUtil.Describe(t) + ", not a pawn." : "No pawn with id " + raw + " on the current map."; return false; }
                if (pool != null && !pool(pawn)) { error = AdvUtil.Describe(pawn) + " is not one of " + poolName + "."; pawn = null; return false; }
                return true;
            }
            var candidates = Map.mapPawns.AllPawns.Where(p => p != null && !p.Destroyed && (pool == null || pool(p))).ToList();
            var hits = AdvUtil.MatchByNames(candidates, raw, PawnNames);
            if (hits.Count == 1) { pawn = hits[0]; return true; }
            if (hits.Count > 1) { error = "Several pawns match '" + raw + "': " + Candidates(hits.Cast<Thing>()) + ". Use the id number."; return false; }
            error = "No pawn called '" + raw + "' among " + poolName + " on the current map.";
            return false;
        }

        // Array (or single value) of pawn refs. "all" adds every pawn of allPool (defaults to pool).
        public bool TryPawns(JsonValue list, Func<Pawn, bool> pool, string poolName, List<Pawn> result, out string error, Func<Pawn, bool> allPool = null)
        {
            error = null;
            var items = AdvUtil.Items(list);
            if (items.Count == 0) { error = "At least one pawn is required."; return false; }
            foreach (var it in items)
            {
                if (string.Equals(AdvUtil.Str(it), "all", StringComparison.OrdinalIgnoreCase))
                {
                    if (Map == null) continue;
                    foreach (var p in Map.mapPawns.AllPawnsSpawned.ToList())
                        if (p != null && (allPool ?? pool)(p) && !result.Contains(p)) result.Add(p);
                    continue;
                }
                if (!TryPawn(it, pool, poolName, out var pawn, out error)) return false;
                if (!result.Contains(pawn)) result.Add(pawn);
            }
            if (result.Count == 0) { error = "No matching pawns (" + poolName + ")."; return false; }
            return true;
        }

        // Any visible thing on the map (pawn, turret, building) by id or pawn name among the given pool.
        public bool TryTarget(JsonValue r, Func<Pawn, bool> pawnPool, out Thing thing, out string error)
        {
            thing = null;
            error = null;
            var raw = AdvUtil.Str(r);
            if (string.IsNullOrEmpty(raw)) { error = "A target (id or name) is required."; return false; }
            if (Map == null) { error = "No map is open."; return false; }
            if (TryParseId(r, out int id, out string loadId))
            {
                thing = loadId != null ? ThingByLoadId(loadId) : ThingById(id);
                if (thing == null || !thing.Spawned) { error = "Nothing with id " + raw + " is on the current map."; thing = null; return false; }
                if (thing.Position.Fogged(Map)) { error = "Id " + raw + " is in an unexplored (fogged) area."; thing = null; return false; }
                return true;
            }
            if (TryPawn(r, p => p.Spawned && !p.Position.Fogged(Map) && (pawnPool == null || pawnPool(p)), "the visible targets", out var pawn, out error)) { thing = pawn; return true; }
            return false;
        }
    }
}
