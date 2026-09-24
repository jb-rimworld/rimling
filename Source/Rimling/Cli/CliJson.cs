using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Cli
{
    // Tiny builders on top of Core.JsonValue for protocol messages.
    internal static class CliJson
    {
        // Obj("a", 1, "b", "x", "c", JsonValue) — keys at even positions.
        public static JsonValue Obj(params object[] kv)
        {
            var o = JsonValue.NewObject();
            if (kv != null)
                for (int i = 0; i + 1 < kv.Length; i += 2)
                    o[(string)kv[i]] = Val(kv[i + 1]);
            return o;
        }

        public static JsonValue Arr(params object[] items)
        {
            var a = JsonValue.NewArray();
            if (items != null) foreach (var it in items) a.Add(Val(it));
            return a;
        }

        public static JsonValue Val(object v)
        {
            switch (v)
            {
                case null: return JsonValue.Null();
                case JsonValue j: return j;
                case string s: return JsonValue.Of(s);
                case bool b: return JsonValue.Of(b);
                case int i: return JsonValue.Of(i);
                case long l: return JsonValue.Of((double)l);
                case double d: return JsonValue.Of(d);
                case float f: return JsonValue.Of((double)f);
                case IEnumerable<string> list: return JsonValue.ArrayOf(list);
                default: return JsonValue.Of(v.ToString());
            }
        }

        public static string Str(JsonValue v, string key)
        {
            if (v == null) return null;
            var x = v[key];
            if (x == null || x.IsNull) return null;
            return x.IsString || x.IsNumber || x.IsBool ? x.AsString() : x.ToJson();
        }

        public static JsonValue Path(JsonValue v, params string[] keys)
        {
            foreach (var k in keys) { if (v == null) return null; v = v[k]; }
            return v;
        }
    }
}
