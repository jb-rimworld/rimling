using System;

namespace Rimling.Core
{
    public static class ToolArguments
    {
        // Normalize only representations that legacy native tools already accept. Never invent targets.
        public static JsonValue Normalize(ToolDef def, JsonValue a)
        {
            if (a == null) return JsonValue.NewObject();
            if (!a.IsObject || def == null) return a;
            NormalizeValue(JsonValue.ParseOrNull(def.ParametersSchema), a);
            return a;
        }
        static void NormalizeValue(JsonValue schema, JsonValue value)
        {
            if (schema == null || value == null) return;
            if (value.IsString && schema["enum"]?.IsArray == true)
                foreach (var option in schema["enum"].Arr)
                    if (string.Equals(option.AsString(),value.Str,StringComparison.OrdinalIgnoreCase)) { value.Str=option.AsString(); break; }
            if (value.IsObject && schema["properties"]?.Obj != null)
                foreach (var kv in schema["properties"].Obj)
                {
                    var child = value[kv.Key]; if (child == null || child.IsNull) continue;
                    if (kv.Value.GetString("type") == "array" && !child.IsArray)
                    { var list = JsonValue.NewArray(); list.Add(child); value[kv.Key] = child = list; }
                    if (child.IsString && kv.Value["enum"]?.IsArray == true)
                        foreach (var option in kv.Value["enum"].Arr)
                            if (string.Equals(option.AsString(),child.AsString(),StringComparison.OrdinalIgnoreCase)) { value[kv.Key] = child = JsonValue.Of(option.AsString()); break; }
                    NormalizeValue(kv.Value, child);
                }
            else if (value.IsArray) foreach (var child in value.Arr) NormalizeValue(schema["items"], child);
        }
        public static string Validate(ToolDef def, JsonValue args)
        {
            if (args?.IsObject != true) return "Arguments must be an object.";
            return Check(JsonValue.ParseOrNull(ToolRegistry.SchemaWithReserved(def)), args, "$", 0);
        }
        static string Check(JsonValue schema, JsonValue value, string path, int depth)
        {
            if (depth > 32) return path + ": arguments are too deeply nested.";
            if (schema == null) return null;
            string type = schema.GetString("type");
            bool valid = type == null || type == "object" && value?.IsObject == true || type == "array" && value?.IsArray == true ||
                type == "string" && (value?.IsString == true || value?.IsNumber == true || value?.IsBool == true) ||
                type == "boolean" && value?.IsBool == true || type == "number" && value?.IsNumber == true ||
                type == "integer" && value?.IsNumber == true && value.Number == Math.Truncate(value.Number);
            if (!valid) return path + ": expected " + type + ".";
            if (schema["enum"]?.IsArray == true)
            {
                bool found = false;
                foreach (var e in schema["enum"].Arr) if (string.Equals(e.AsString(), value?.AsString(), StringComparison.Ordinal)) { found = true; break; }
                if (!found) return path + ": choose one of " + schema["enum"].ToJson() + ".";
            }
            if (value?.IsNumber == true)
            {
                if (double.IsNaN(value.Number) || double.IsInfinity(value.Number)) return path + ": expected a finite number.";
                if (schema.Has("minimum") && value.Number < schema.GetDouble("minimum")) return path + ": below minimum " + schema.GetDouble("minimum") + ".";
                if (schema.Has("maximum") && value.Number > schema.GetDouble("maximum")) return path + ": above maximum " + schema.GetDouble("maximum") + ".";
            }
            if (value?.IsObject == true)
            {
                if (schema["required"]?.IsArray == true)
                    foreach (var key in schema["required"].Arr) if (!value.Has(key.AsString()) || value[key.AsString()].IsNull) return path + ": missing required " + key.AsString() + ".";
                if (schema["additionalProperties"]?.IsBool == true && !schema["additionalProperties"].Bool && schema["properties"]?.Obj == null && value.Count > 0) return path + ": no additional arguments allowed.";
                if (schema["properties"]?.Obj != null)
                    foreach (var kv in value.Obj)
                    {
                        if (schema["additionalProperties"]?.IsBool == true && !schema["additionalProperties"].Bool && !schema["properties"].Has(kv.Key)) return path + "." + kv.Key + ": unknown argument.";
                        string error = Check(schema["properties"][kv.Key], kv.Value, path + "." + kv.Key, depth + 1); if (error != null) return error;
                    }
            }
            if (value?.IsArray == true)
            {
                if (schema.Has("maxItems") && value.Count > schema.GetInt("maxItems")) return path + ": exceeds maxItems " + schema.GetInt("maxItems") + ".";
                if (schema.Has("minItems") && value.Count < schema.GetInt("minItems")) return path + ": fewer than minItems " + schema.GetInt("minItems") + ".";
                for (int i = 0; i < value.Count; i++) { string error = Check(schema["items"], value[i], path + "[" + i + "]", depth + 1); if (error != null) return error; }
            }
            return null;
        }
    }
}
