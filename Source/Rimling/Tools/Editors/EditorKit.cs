using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Rimling.Core;
using Verse;

namespace Rimling.Tools.Editors
{
    // Small shared helpers for the pre-game editor tools: registration, translation, argument parsing,
    // paging and forgiving def lookup ("Optimist", "optimist", "Natural mood" all work).
    internal static class Kit
    {
        public const string Category = "editor";

        public static void Reg(ToolDef d)
        {
            d.Category = Category;
            if (d.Preview != null)
            {
                var inner = d.Preview; var name = d.Name;
                d.Preview = (ctx, a) =>
                {
                    try { return inner(ctx, a); }
                    catch (Exception e) { RLog.Debug("preview " + name + ": " + e.Message); return T("Rimling.Editors.Preview.Generic"); }
                };
            }
            ToolRegistry.Register(d);
        }

        static bool EnglishActive
        {
            get { try { return LanguageDatabase.activeLanguage == null || LanguageDatabase.activeLanguage == LanguageDatabase.defaultLanguage; } catch { return true; } }
        }

        // Plan-card line for a step that cannot run. The reason is English (model-facing), so it is only
        // shown to players who play in English; others see a translated hint (the chat explains details).
        public static string Blocked(string reason) => EnglishActive && !string.IsNullOrEmpty(reason) ? T("Rimling.Editors.Preview.BlockedWhy", reason) : T("Rimling.Editors.Preview.Blocked");

        // Plan-card note about a problem. localized = the text already comes translated from the game.
        public static string Problem(string reason, bool localized = false) => (localized || EnglishActive) && !string.IsNullOrEmpty(reason) ? T("Rimling.Editors.Preview.Problem", reason) : T("Rimling.Editors.Preview.ProblemGeneric");

        // Schemas are written with single quotes for readability; descriptions must not contain apostrophes.
        public static string J(string singleQuoted) => singleQuoted.Replace('\'', '"');

        // Player-visible text (change lines, previews, undo labels). Falls back to the key on error.
        public static string T(string key, params object[] args)
        {
            try
            {
                if (args == null || args.Length == 0) return key.Translate().Resolve();
                var na = new NamedArgument[args.Length];
                for (int i = 0; i < args.Length; i++) na[i] = new NamedArgument(args[i] ?? "", null);
                return key.Translate(na).Resolve();
            }
            catch { return key; }
        }

        public static string Cap(string s) => string.IsNullOrEmpty(s) ? s ?? "" : char.ToUpperInvariant(s[0]) + s.Substring(1);
        public static string Label(Def d) => d == null ? "" : (string.IsNullOrEmpty(d.label) ? d.defName : Cap(d.label));
        public static string Trunc(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s ?? "" : s.Substring(0, n) + "...";
        public static string Join(IEnumerable<string> xs, string sep = ", ") => xs == null ? "" : string.Join(sep, xs.Where(x => !string.IsNullOrEmpty(x)));

        public static string OneLine(string s, int max = 300)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool ws = false;
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c)) { if (!ws) sb.Append(' '); ws = true; }
                else { sb.Append(c); ws = false; }
            }
            return Trunc(StripTags(sb.ToString().Trim()), max);
        }

        // Removes RimWorld rich-text tags (<color=...>, <b>, (*Name) ...) from descriptions for the model.
        public static string StripTags(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            try { return System.Text.RegularExpressions.Regex.Replace(s, "<[^>]{1,40}>", ""); } catch { return s; }
        }

        // ---------- args ----------
        public static void Paging(JsonValue a, int defLimit, int maxLimit, out int offset, out int limit)
        {
            offset = Math.Max(0, a?.GetInt("offset", 0) ?? 0);
            limit = a?.GetInt("limit", defLimit) ?? defLimit;
            if (limit <= 0) limit = defLimit;
            if (limit > maxLimit) limit = maxLimit;
        }

        public static bool TryInt(JsonValue a, string key, out int value)
        {
            value = 0;
            var v = a?[key];
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { value = (int)Math.Round(v.Number); return true; }
            if (v.IsString && int.TryParse(v.Str.Trim(), out var i)) { value = i; return true; }
            return false;
        }

        public static bool TryFloat(JsonValue a, string key, out float value)
        {
            value = 0f;
            var v = a?[key];
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { value = (float)v.Number; return true; }
            if (v.IsString && float.TryParse(v.Str.Trim().TrimEnd('%'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f))
            {
                value = v.Str.Trim().EndsWith("%") ? f / 100f : f;
                return true;
            }
            return false;
        }

        public static bool? OptBool(JsonValue a, string key)
        {
            var v = a?[key];
            if (v == null || v.IsNull) return null;
            return v.AsBool();
        }

        // Accepts an array of strings or a single string; returns trimmed non-empty entries.
        public static List<string> StrList(JsonValue a, string key) => a == null ? new List<string>() : a.GetStringList(key).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        public static List<JsonValue> Items(JsonValue a, string key)
        {
            var v = a?[key];
            if (v == null || v.IsNull) return new List<JsonValue>();
            if (v.IsArray) return v.Arr.Where(x => x != null && !x.IsNull).ToList();
            return new List<JsonValue> { v };
        }

        public static JsonValue StrArr(IEnumerable<string> xs) => JsonValue.ArrayOf(xs ?? Enumerable.Empty<string>());

        // ---------- lookup ----------
        public static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        // Finds one item by any of its names: exact, case-insensitive, normalized, then unique substring.
        // On failure error explains and suggests close matches.
        public static T Find<T>(IEnumerable<T> pool, string query, Func<T, IEnumerable<string>> names, Func<T, string> display, string what, out string error) where T : class
        {
            error = null;
            if (string.IsNullOrWhiteSpace(query)) { error = "Missing " + what + "."; return null; }
            string q = query.Trim(), nq = Norm(q);
            var list = pool.Where(x => x != null).ToList();
            foreach (var x in list) foreach (var n in names(x)) if (n != null && n == q) return x;
            foreach (var x in list) foreach (var n in names(x)) if (n != null && string.Equals(n, q, StringComparison.OrdinalIgnoreCase)) return x;
            if (nq.Length == 0) { error = "Unknown " + what + " '" + q + "'."; return null; }
            var norm = list.Where(x => names(x).Any(n => Norm(n) == nq)).Distinct().ToList();
            if (norm.Count == 1) return norm[0];
            var sub = list.Where(x => names(x).Any(n => { var nn = Norm(n); return nn.Length > 0 && (nn.Contains(nq) || (nq.Length >= 5 && nq.Contains(nn) && nn.Length >= 4)); })).Distinct().ToList();
            if (norm.Count == 0 && sub.Count == 1) return sub[0];
            var cands = (norm.Count > 1 ? norm : sub).Take(8).Select(display).ToList();
            if (cands.Count > 0) { error = "'" + q + "' is ambiguous or unknown as " + what + ". Candidates: " + Join(cands) + "."; return null; }
            var near = list.Where(x => names(x).Any(n => { var nn = Norm(n); return nn.Length >= 3 && nq.Length >= 3 && nn.Substring(0, 3) == nq.Substring(0, Math.Min(3, nq.Length)); }))
                           .Take(8).Select(display).ToList();
            error = "Unknown " + what + " '" + q + "'." + (near.Count > 0 ? " Similar: " + Join(near) + "." : "");
            return null;
        }

        public static T FindDef<T>(string query, string what, out string error, Func<T, bool> filter = null) where T : Def
        {
            IEnumerable<T> pool = DefDatabase<T>.AllDefsListForReading;
            if (filter != null) pool = pool.Where(filter);
            return Find(pool, query, d => new[] { d.defName, d.label }, d => d.defName + (string.IsNullOrEmpty(d.label) ? "" : " (" + d.label + ")"), what, out error);
        }

        // Standard plain-English error for tools that need a specific setup page.
        public static ToolResult WrongStage(string need, SetupStage stage) =>
            ToolResult.Fail("unavailable", need + " Current screen: " + PreGame.StageId(stage) + ". " + PreGame.StageHint(stage));
    }
}
