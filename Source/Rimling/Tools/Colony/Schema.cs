using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Tools.Colony
{
    // Tiny fluent builder for JSON-Schema parameter objects (keeps tool definitions readable).
    internal sealed class Schema
    {
        readonly JsonValue props = JsonValue.NewObject();
        readonly List<string> required = new List<string>();

        public static Schema Object() => new Schema();

        public Schema Prop(string name, JsonValue schema, bool isRequired = false)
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

        // ---------- leaf schemas ----------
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

        // Pawn/thing reference: id number (preferred) or name. Declared as string for maximum model/provider compatibility;
        // plain numbers are accepted too.
        public static JsonValue Ref(string what) =>
            String(what + ": the id number from a read tool (preferred, e.g. \"1234\") or a unique name.");

        public static JsonValue Rect(string desc) =>
            Object()
                .Prop("x1", Integer("first corner x"), true)
                .Prop("z1", Integer("first corner z"), true)
                .Prop("x2", Integer("opposite corner x (inclusive)"), true)
                .Prop("z2", Integer("opposite corner z (inclusive)"), true)
                .Build().Set("description", desc);
    }
}
