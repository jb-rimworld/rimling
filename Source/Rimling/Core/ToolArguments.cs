namespace Rimling.Core
{
    public static class ToolArguments
    {
        // Only normalize an explicit scalar into a schema-declared list. Never infer an omitted target/scope.
        public static JsonValue Normalize(ToolDef def, JsonValue a)
        {
            if (a == null) return JsonValue.NewObject();
            if (!a.IsObject || def == null) return a;
            var props = JsonValue.ParseOrNull(def.ParametersSchema)?["properties"];
            if (props?.Obj == null) return a;
            foreach (var kv in props.Obj)
            {
                var v = a[kv.Key];
                if (kv.Value.GetString("type") == "array" && v != null && !v.IsNull && !v.IsArray)
                {
                    var list = JsonValue.NewArray(); list.Add(v); a[kv.Key] = list;
                }
            }
            return a;
        }

    }
}
