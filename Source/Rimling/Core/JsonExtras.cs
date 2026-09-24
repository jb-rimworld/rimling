using System.Collections.Generic;
using System.Globalization;

namespace Rimling.Core
{
    // Convenience accessors/builders on top of the minimal JSON type.
    public partial class JsonValue
    {
        public static JsonValue Null() => new JsonValue { Type = JsonType.Null };
        public bool IsNull => Type == JsonType.Null;
        public bool IsString => Type == JsonType.String;
        public bool IsNumber => Type == JsonType.Number;
        public bool IsBool => Type == JsonType.Bool;

        public bool Has(string key) => Type == JsonType.Object && Obj != null && Obj.ContainsKey(key) && Obj[key] != null && Obj[key].Type != JsonType.Null;
        public IEnumerable<string> Keys => Type == JsonType.Object && Obj != null ? (IEnumerable<string>)Obj.Keys : new string[0];
        public bool Remove(string key) => Type == JsonType.Object && Obj != null && Obj.Remove(key);

        public string GetString(string key, string fallback = null) { var v = this[key]; return v == null || v.IsNull ? fallback : v.AsString(fallback); }
        public int GetInt(string key, int fallback = 0) { var v = this[key]; return v == null || v.IsNull ? fallback : v.AsInt(fallback); }
        public double GetDouble(string key, double fallback = 0) { var v = this[key]; return v == null || v.IsNull ? fallback : v.AsDouble(fallback); }
        public float GetFloat(string key, float fallback = 0f) => (float)GetDouble(key, fallback);
        public bool GetBool(string key, bool fallback = false) { var v = this[key]; return v == null || v.IsNull ? fallback : v.AsBool(fallback); }
        public List<string> GetStringList(string key)
        {
            var res = new List<string>();
            var v = this[key];
            if (v == null) return res;
            if (v.IsArray) { foreach (var e in v.Arr) { var s = e?.AsString(); if (!string.IsNullOrEmpty(s)) res.Add(s); } }
            else if (v.IsString && !string.IsNullOrEmpty(v.Str)) res.Add(v.Str);
            return res;
        }

        // Fluent setters: obj.Set("a", 1).Set("b", "x")
        public JsonValue Set(string key, JsonValue v) { this[key] = v; return this; }
        public JsonValue Set(string key, string v) { this[key] = Of(v); return this; }
        public JsonValue Set(string key, int v) { this[key] = Of(v); return this; }
        public JsonValue Set(string key, double v) { this[key] = Of(v); return this; }
        public JsonValue Set(string key, float v) { this[key] = Of((double)v); return this; }
        public JsonValue Set(string key, bool v) { this[key] = Of(v); return this; }
        public JsonValue Set(string key, long v) { this[key] = Of((double)v); return this; }

        public static JsonValue ArrayOf(IEnumerable<string> items)
        {
            var a = NewArray();
            if (items != null) foreach (var s in items) a.Add(Of(s));
            return a;
        }

        public static JsonValue ParseOrNull(string text)
        {
            try { return Parse(StripFences(text)); } catch { return null; }
        }

        // Removes ```json … ``` fences and surrounding prose that models sometimes add.
        public static string StripFences(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var t = text.Trim();
            if (t.StartsWith("```"))
            {
                int nl = t.IndexOf('\n');
                t = nl >= 0 ? t.Substring(nl + 1) : t.Substring(3);
                int end = t.LastIndexOf("```", System.StringComparison.Ordinal);
                if (end >= 0) t = t.Substring(0, end);
                t = t.Trim();
            }
            return t;
        }

        public override string ToString() => ToJson();

        public static string F(double d, string fmt = "0.##") => d.ToString(fmt, CultureInfo.InvariantCulture);
    }
}
