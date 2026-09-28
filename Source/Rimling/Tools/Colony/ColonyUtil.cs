using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Colony
{
    // Shared helpers for the colony tool set: translation, map guards, argument parsing, formatting.
    // Everything here runs on the MAIN THREAD (tool Execute/Preview delegates).
    internal static class ColonyUtil
    {
        public const string KeyPrefix = "Rimling.Colony.";
        public const string Category = "colony";        // tools that change the game
        public const string ReadCategory = "observe";   // read-only helpers

        // ---------- translation (player-visible strings: previews, change lines, undo labels) ----------
        public static string Tx(string key, params NamedArgument[] args)
        {
            try { return (KeyPrefix + key).Translate(args).Resolve(); }
            catch { return key; }
        }

        // ---------- logging (never spam: one line per key per minute) ----------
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
                RLog.Exception("colony tools: " + where, e);
            }
            catch { }
        }

        // ---------- guards ----------
        public static bool RequireMap(out Map map, out ToolResult fail)
        {
            map = null;
            fail = null;
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            {
                fail = ToolResult.Fail("unavailable", "No colony is loaded right now (main menu or loading screen).");
                return false;
            }
            map = MapContext.Current;
            if (map == null)
            {
                fail = ToolResult.Fail("unavailable", "No map is open (the player may be on the world map). Ask them to open a colony map first.");
                return false;
            }
            return true;
        }

        public static bool GodModeBlocks(out ToolResult fail)
        {
            fail = null;
            if (!DebugSettings.godMode) return false;
            fail = ToolResult.Fail("unavailable", "God mode is on: this order would complete instantly instead of being done by colonists. Ask the player to turn god mode off first.");
            return true;
        }

        public static ToolResult Invalid(string msg) => ToolResult.Fail("invalid_args", msg);
        public static ToolResult NotFound(string msg) => ToolResult.Fail(msg?.IndexOf("ambiguous", StringComparison.OrdinalIgnoreCase) >= 0 ? "ambiguous" : "not_found", msg);

        // Wraps "validate → plan" into the preview text (plan card) used when confirmation is on.
        public static string PreviewOrProblem(ToolResult validationError, Func<string> describe)
        {
            if (validationError != null) return Problem(validationError.Text);
            try { return describe(); }
            catch (Exception e) { LogOnce("preview", e); return Problem(e.Message); }
        }

        // Plan-card line for a step that cannot run. The reason is model-facing English, so only players who play in
        // English see it; everyone else gets a translated hint (the chat explains the details).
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

        // True when a pawn list (or single value) contains the keyword "all".
        public static bool HasAll(JsonValue v)
        {
            foreach (var it in Items(v))
                if (string.Equals(it.AsString()?.Trim(), "all", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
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

        public static bool TryGetInt(JsonValue args, string key, out int value)
        {
            value = 0;
            var v = args?[key];
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { value = (int)Math.Round(v.Number); return true; }
            if (v.IsString && int.TryParse(v.Str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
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

        // Accepts {"x1":..,"z1":..,"x2":..,"z2":..}, [x1,z1,x2,z2] or {"x":..,"z":..,"width":..,"height":..}.
        public static bool TryReadRect(JsonValue v, Map map, out CellRect rect, out string error)
        {
            rect = default(CellRect);
            error = null;
            if (v == null || v.IsNull) { error = "A rectangle is required: {\"x1\":..,\"z1\":..,\"x2\":..,\"z2\":..} (corners, inclusive)."; return false; }
            int x1, z1, x2, z2;
            if (v.IsArray && v.Count >= 4)
            {
                x1 = v[0].AsInt(); z1 = v[1].AsInt(); x2 = v[2].AsInt(); z2 = v[3].AsInt();
            }
            else if (v.IsObject && TryGetInt(v, "x1", out x1) && TryGetInt(v, "z1", out z1) && TryGetInt(v, "x2", out x2) && TryGetInt(v, "z2", out z2))
            {
            }
            else if (v.IsObject && TryGetInt(v, "x", out x1) && TryGetInt(v, "z", out z1) && TryGetInt(v, "width", out int w) && TryGetInt(v, "height", out int h))
            {
                if (w < 1 || h < 1) { error = "width and height must be at least 1."; return false; }
                x2 = x1 + w - 1; z2 = z1 + h - 1;
            }
            else { error = "Could not read the rectangle. Use {\"x1\":..,\"z1\":..,\"x2\":..,\"z2\":..} (corners, inclusive)."; return false; }

            var raw = CellRect.FromLimits(Math.Min(x1, x2), Math.Min(z1, z2), Math.Max(x1, x2), Math.Max(z1, z2));
            if (map != null)
            {
                if (!raw.Overlaps(CellRect.WholeMap(map)))
                {
                    error = "The rectangle is completely outside the map (size " + map.Size.x + " x " + map.Size.z + ").";
                    return false;
                }
                var clipped = raw;
                clipped.ClipInsideMap(map);   // mutates the local copy
                rect = clipped;
            }
            else rect = raw;
            return true;
        }

        // Parses the rect from "rect" or from top-level x1/z1/x2/z2.
        public static bool TryReadRectArg(JsonValue args, Map map, out CellRect rect, out string error)
        {
            var r = args?["rect"];
            if (r != null && !r.IsNull) return TryReadRect(r, map, out rect, out error);
            if (args != null && args.Has("x1")) return TryReadRect(args, map, out rect, out error);
            rect = default(CellRect);
            error = "A rectangle is required: rect {\"x1\":..,\"z1\":..,\"x2\":..,\"z2\":..}.";
            return false;
        }

        public static bool TryParseRot(string s, Rot4 fallback, out Rot4 rot)
        {
            rot = fallback;
            if (string.IsNullOrEmpty(s)) return true;
            switch (s.Trim().ToLowerInvariant())
            {
                case "n": case "north": case "up": case "0": rot = Rot4.North; return true;
                case "e": case "east": case "right": case "1": rot = Rot4.East; return true;
                case "s": case "south": case "down": case "2": rot = Rot4.South; return true;
                case "w": case "west": case "left": case "3": rot = Rot4.West; return true;
            }
            return false;
        }

        public static string RotName(Rot4 r) => r == Rot4.North ? "north" : r == Rot4.East ? "east" : r == Rot4.South ? "south" : "west";
        public static string RotLabel(Rot4 r) => Tx(r == Rot4.North ? "DirNorth" : r == Rot4.East ? "DirEast" : r == Rot4.South ? "DirSouth" : "DirWest");

        // ---------- formatting ----------
        public static JsonValue Pos(IntVec3 c)
        {
            var a = JsonValue.NewArray();
            a.Add(JsonValue.Of(c.x));
            a.Add(JsonValue.Of(c.z));
            return a;
        }

        public static JsonValue RectJson(CellRect r)
        {
            var a = JsonValue.NewArray();
            a.Add(JsonValue.Of(r.minX)); a.Add(JsonValue.Of(r.minZ)); a.Add(JsonValue.Of(r.maxX)); a.Add(JsonValue.Of(r.maxZ));
            return a;
        }

        public static string CellText(IntVec3 c) => "(" + c.x + ", " + c.z + ")";
        public static string RectText(CellRect r) => "(" + r.minX + ", " + r.minZ + ")-(" + r.maxX + ", " + r.maxZ + ")";

        public static int Pct(float f) => (int)Math.Round(f * 100f);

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

        public static string Label(Def d) => d == null ? "?" : (string.IsNullOrEmpty(d.label) ? d.defName : d.LabelCap.Resolve());

        public static string Label(Thing t)
        {
            if (t == null) return "?";
            try { return Strip(t is Pawn p ? p.LabelShortCap : t.LabelCap); } catch { return t.def?.defName ?? "?"; }
        }

        // "a, b, c and 3 more" (player visible, translated).
        public static string JoinLimited(IList<string> items, int max = 4)
        {
            if (items == null || items.Count == 0) return "";
            if (items.Count <= max) return string.Join(", ", items);
            var head = new List<string>();
            for (int i = 0; i < max; i++) head.Add(items[i]);
            return Tx("ListMore", string.Join(", ", head), items.Count - max);
        }

        public static JsonValue StrArray(IEnumerable<string> items) => JsonValue.ArrayOf(items);

        public static string F1(float f) => f.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
