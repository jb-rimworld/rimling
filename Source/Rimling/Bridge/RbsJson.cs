using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Rimling.Core;

namespace Rimling.Bridge
{
    // Converts RimBridgeServer payloads (anonymous objects, DTOs, dictionaries, lists, Newtonsoft JTokens)
    // into Rimling's JsonValue without a compile-time Newtonsoft reference.
    // Primary path: Newtonsoft.Json.JsonConvert.SerializeObject(object) resolved by reflection from the copy
    // RimBridgeServer itself binds to (RBS always ships Newtonsoft). Fallback: a small reflective walker.
    // Thread-safe; called on worker threads.
    internal static class RbsJson
    {
        const int MaxDepth = 14;
        const int MaxItems = 2000;
        static readonly object gate = new object();
        static bool resolved;
        static MethodInfo serializeObject;   // static string SerializeObject(object)

        public static JsonValue ToJsonValue(object raw)
        {
            if (raw == null) return JsonValue.Null();
            if (raw is string s)
            {
                // Some tools return pre-serialized JSON; keep plain strings as strings.
                var t = s.TrimStart();
                if (t.StartsWith("{") || t.StartsWith("["))
                {
                    var parsed = JsonValue.ParseOrNull(s);
                    if (parsed != null && (parsed.IsObject || parsed.IsArray)) return parsed;
                }
                return JsonValue.Of(s);
            }
            var ser = ResolveSerializer();
            if (ser != null)
            {
                try
                {
                    var json = ser.Invoke(null, new[] { raw }) as string;
                    if (!string.IsNullOrEmpty(json))
                    {
                        var v = JsonValue.ParseOrNull(json);
                        if (v != null && !(v.IsNull && json.Trim() != "null")) return v;
                    }
                }
                catch (Exception e) { BridgeLog.Warn("json-newtonsoft", "Newtonsoft serialization failed, using fallback: " + (e.InnerException ?? e).Message); }
            }
            return Walk(raw, 0);
        }

        static MethodInfo ResolveSerializer()
        {
            if (resolved) return serializeObject;
            lock (gate)
            {
                if (resolved) return serializeObject;
                try
                {
                    Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                    Version wanted = null;
                    foreach (var a in asms)
                    {
                        try
                        {
                            if (a.GetName().Name != "RimBridgeServer") continue;
                            foreach (var r in a.GetReferencedAssemblies()) if (r.Name == "Newtonsoft.Json") wanted = r.Version;
                        }
                        catch { }
                    }
                    Assembly best = null;
                    foreach (var a in asms)
                    {
                        AssemblyName n;
                        try { n = a.GetName(); } catch { continue; }
                        if (n.Name != "Newtonsoft.Json") continue;
                        if (best == null) { best = a; continue; }
                        var bv = best.GetName().Version;
                        bool aMatches = wanted != null && n.Version == wanted, bestMatches = wanted != null && bv == wanted;
                        if ((aMatches && !bestMatches) || (aMatches == bestMatches && n.Version > bv)) best = a;
                    }
                    var jc = best?.GetType("Newtonsoft.Json.JsonConvert", false);
                    serializeObject = jc?.GetMethod("SerializeObject", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null);
                }
                catch (Exception e) { BridgeLog.Warn("json-resolve", "Newtonsoft lookup failed: " + e.Message); serializeObject = null; }
                resolved = true;
                return serializeObject;
            }
        }

        // Fallback serializer: primitives, enums, dictionaries, lists and public instance properties.
        static JsonValue Walk(object o, int depth)
        {
            if (o == null) return JsonValue.Null();
            if (depth > MaxDepth) return JsonValue.Of("…");
            switch (o)
            {
                case string s: return JsonValue.Of(s);
                case bool b: return JsonValue.Of(b);
                case char c: return JsonValue.Of(c.ToString());
                case Enum e: return JsonValue.Of(e.ToString());
                case DateTime dt: return JsonValue.Of(dt.ToString("o", CultureInfo.InvariantCulture));
                case DateTimeOffset dto: return JsonValue.Of(dto.ToString("o", CultureInfo.InvariantCulture));
                case Guid g: return JsonValue.Of(g.ToString("N"));
            }
            if (o is IConvertible conv && IsNumeric(o))
            {
                double d;
                try { d = conv.ToDouble(CultureInfo.InvariantCulture); } catch { return JsonValue.Null(); }
                if (double.IsNaN(d) || double.IsInfinity(d)) return JsonValue.Null();
                return JsonValue.Of(d);
            }
            var type = o.GetType();
            string fullName = type.FullName ?? "";
            if (fullName.StartsWith("Newtonsoft.Json.Linq.", StringComparison.Ordinal))
            {
                if (fullName == "Newtonsoft.Json.Linq.JValue")
                    return Walk(SafeGet(type.GetProperty("Value"), o), depth + 1);
                var parsed = JsonValue.ParseOrNull(o.ToString());
                return parsed ?? JsonValue.Null();
            }
            if (o is IDictionary dict)
            {
                var obj = JsonValue.NewObject();
                int n = 0;
                foreach (DictionaryEntry kv in dict)
                {
                    if (++n > MaxItems) break;
                    obj[kv.Key?.ToString() ?? "null"] = Walk(kv.Value, depth + 1);
                }
                return obj;
            }
            if (o is IEnumerable seq)
            {
                var arr = JsonValue.NewArray();
                int n = 0;
                foreach (var item in seq)
                {
                    if (++n > MaxItems) break;
                    arr.Add(Walk(item, depth + 1));
                }
                return arr;
            }
            var res = JsonValue.NewObject();
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
                res[CamelCase(p.Name)] = Walk(SafeGet(p, o), depth + 1);
            }
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                object v;
                try { v = f.GetValue(o); } catch { continue; }
                res[CamelCase(f.Name)] = Walk(v, depth + 1);
            }
            return res;
        }

        static object SafeGet(PropertyInfo p, object o)
        {
            if (p == null) return null;
            try { return p.GetValue(o, null); } catch { return null; }
        }

        static bool IsNumeric(object o) =>
            o is byte || o is sbyte || o is short || o is ushort || o is int || o is uint || o is long || o is ulong
            || o is float || o is double || o is decimal;

        // Anonymous types already use camelCase; DTO properties (PascalCase) are lowered to match RBS's JSON.
        static string CamelCase(string name) =>
            string.IsNullOrEmpty(name) || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}
