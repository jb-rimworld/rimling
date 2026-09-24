using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Rimling.Core
{
    // Minimal, dependency-free JSON. Tolerant parser + correct writer.
    // Used for all provider requests/responses (RimWorld ships no general JSON lib).
    public enum JsonType { Null, Bool, Number, String, Array, Object }

    public partial class JsonValue
    {
        public JsonType Type = JsonType.Null;
        public bool Bool;
        public double Number;
        public string Str;
        public List<JsonValue> Arr;
        public Dictionary<string, JsonValue> Obj;

        public static JsonValue NewObject() => new JsonValue { Type = JsonType.Object, Obj = new Dictionary<string, JsonValue>() };
        public static JsonValue NewArray() => new JsonValue { Type = JsonType.Array, Arr = new List<JsonValue>() };
        public static JsonValue Of(string s) => s == null ? new JsonValue { Type = JsonType.Null } : new JsonValue { Type = JsonType.String, Str = s };
        public static JsonValue Of(double d) => new JsonValue { Type = JsonType.Number, Number = d };
        public static JsonValue Of(int d) => new JsonValue { Type = JsonType.Number, Number = d };
        public static JsonValue Of(bool b) => new JsonValue { Type = JsonType.Bool, Bool = b };

        public bool IsObject => Type == JsonType.Object;
        public bool IsArray => Type == JsonType.Array;

        public JsonValue this[string key]
        {
            get
            {
                if (Type == JsonType.Object && Obj != null && Obj.TryGetValue(key, out var v)) return v;
                return null;
            }
            set
            {
                if (Type != JsonType.Object) { Type = JsonType.Object; Obj = new Dictionary<string, JsonValue>(); }
                Obj[key] = value ?? new JsonValue { Type = JsonType.Null };
            }
        }

        public JsonValue this[int i]
        {
            get { return (Type == JsonType.Array && Arr != null && i >= 0 && i < Arr.Count) ? Arr[i] : null; }
        }

        public void Add(JsonValue v)
        {
            if (Type != JsonType.Array) { Type = JsonType.Array; Arr = new List<JsonValue>(); }
            Arr.Add(v ?? new JsonValue { Type = JsonType.Null });
        }

        public int Count => Type == JsonType.Array ? (Arr?.Count ?? 0) : (Type == JsonType.Object ? (Obj?.Count ?? 0) : 0);

        public string AsString(string fallback = null)
        {
            if (Type == JsonType.String) return Str;
            if (Type == JsonType.Number) return Number.ToString(CultureInfo.InvariantCulture);
            if (Type == JsonType.Bool) return Bool ? "true" : "false";
            return fallback;
        }
        public double AsDouble(double fallback = 0)
        {
            if (Type == JsonType.Number) return Number;
            if (Type == JsonType.String && double.TryParse(Str, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
            return fallback;
        }
        public int AsInt(int fallback = 0) => (int)Math.Round(AsDouble(fallback));
        public bool AsBool(bool fallback = false) => Type == JsonType.Bool ? Bool : Type == JsonType.Number ? Number != 0 : Type == JsonType.String ? (Str == "true" || Str == "1" || Str == "yes") : fallback;

        // ---------- writer ----------
        public string ToJson()
        {
            var sb = new StringBuilder(256);
            Write(sb);
            return sb.ToString();
        }
        void Write(StringBuilder sb)
        {
            switch (Type)
            {
                case JsonType.Null: sb.Append("null"); break;
                case JsonType.Bool: sb.Append(Bool ? "true" : "false"); break;
                case JsonType.Number:
                    if (Number == Math.Floor(Number) && !double.IsInfinity(Number) && Math.Abs(Number) < 1e15)
                        sb.Append(((long)Number).ToString(CultureInfo.InvariantCulture));
                    else sb.Append(Number.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case JsonType.String: WriteString(sb, Str); break;
                case JsonType.Array:
                    sb.Append('[');
                    for (int i = 0; i < Arr.Count; i++) { if (i > 0) sb.Append(','); Arr[i].Write(sb); }
                    sb.Append(']');
                    break;
                case JsonType.Object:
                    sb.Append('{');
                    bool first = true;
                    foreach (var kv in Obj)
                    {
                        if (!first) sb.Append(','); first = false;
                        WriteString(sb, kv.Key); sb.Append(':'); kv.Value.Write(sb);
                    }
                    sb.Append('}');
                    break;
            }
        }
        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s != null)
            {
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        // ---------- parser ----------
        public static JsonValue Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return new JsonValue { Type = JsonType.Null };
            int pos = 0;
            depth = 0;
            try
            {
                var v = ParseValue(text, ref pos);
                return v ?? new JsonValue { Type = JsonType.Null };
            }
            catch
            {
                return new JsonValue { Type = JsonType.Null };
            }
        }

        [ThreadStatic] static int depth;
        const int MaxDepth = 128;   // stack-overflow guard (uncatchable in Mono) for hostile/deep input

        static void SkipWs(string s, ref int p) { while (p < s.Length && char.IsWhiteSpace(s[p])) p++; }

        static JsonValue ParseValue(string s, ref int p)
        {
            SkipWs(s, ref p);
            if (p >= s.Length) return null;
            char c = s[p];
            switch (c)
            {
                case '{': if (++depth > MaxDepth) { depth = 0; throw new FormatException("JSON nested too deeply"); } try { return ParseObject(s, ref p); } finally { depth--; }
                case '[': if (++depth > MaxDepth) { depth = 0; throw new FormatException("JSON nested too deeply"); } try { return ParseArray(s, ref p); } finally { depth--; }
                case '"': return new JsonValue { Type = JsonType.String, Str = ParseString(s, ref p) };
                case 't': p += 4; return Of(true);
                case 'f': p += 5; return Of(false);
                case 'n': p += 4; return new JsonValue { Type = JsonType.Null };
                default: return ParseNumber(s, ref p);
            }
        }

        static JsonValue ParseObject(string s, ref int p)
        {
            var o = NewObject(); p++; // {
            SkipWs(s, ref p);
            if (p < s.Length && s[p] == '}') { p++; return o; }
            while (p < s.Length)
            {
                SkipWs(s, ref p);
                string key = ParseString(s, ref p);
                SkipWs(s, ref p);
                if (p < s.Length && s[p] == ':') p++;
                var val = ParseValue(s, ref p);
                o.Obj[key] = val ?? new JsonValue { Type = JsonType.Null };
                SkipWs(s, ref p);
                if (p < s.Length && s[p] == ',') { p++; continue; }
                if (p < s.Length && s[p] == '}') { p++; break; }
                break;
            }
            return o;
        }

        static JsonValue ParseArray(string s, ref int p)
        {
            var a = NewArray(); p++; // [
            SkipWs(s, ref p);
            if (p < s.Length && s[p] == ']') { p++; return a; }
            while (p < s.Length)
            {
                var val = ParseValue(s, ref p);
                a.Arr.Add(val ?? new JsonValue { Type = JsonType.Null });
                SkipWs(s, ref p);
                if (p < s.Length && s[p] == ',') { p++; continue; }
                if (p < s.Length && s[p] == ']') { p++; break; }
                break;
            }
            return a;
        }

        static string ParseString(string s, ref int p)
        {
            var sb = new StringBuilder();
            if (p < s.Length && s[p] == '"') p++;
            while (p < s.Length)
            {
                char c = s[p++];
                if (c == '"') break;
                if (c == '\\' && p < s.Length)
                {
                    char e = s[p++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (p + 4 <= s.Length)
                            {
                                int code = int.Parse(s.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                                sb.Append((char)code); p += 4;
                            }
                            break;
                        default: sb.Append(e); break;
                    }
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static JsonValue ParseNumber(string s, ref int p)
        {
            int start = p;
            while (p < s.Length && (char.IsDigit(s[p]) || s[p] == '-' || s[p] == '+' || s[p] == '.' || s[p] == 'e' || s[p] == 'E')) p++;
            string num = s.Substring(start, p - start);
            double.TryParse(num, NumberStyles.Any, CultureInfo.InvariantCulture, out double d);
            return Of(d);
        }
    }
}
