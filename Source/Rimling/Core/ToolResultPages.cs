using System;
using System.Collections.Generic;
using System.Linq;

namespace Rimling.Core
{
    // Transport-size protection, not an agent action limit. Full results stay available by cursor;
    // truncation never damages JSON and never drops the execution status.
    public static class ToolResultPages
    {
        sealed class Entry { public string Id; public JsonValue Data; public DateTime Time; public int Generation; public int Size; }
        static readonly object gate = new object();
        static readonly LinkedList<Entry> entries = new LinkedList<Entry>();
        const int MaxBytes = 8 * 1024 * 1024;
        static void Prune()
        {
            // Preserve the newest result even when one observation alone exceeds the soft cache
            // budget; otherwise we would return a cursor that was already evicted by Store.
            while (entries.First != null && (DateTime.UtcNow - entries.First.Value.Time > TimeSpan.FromMinutes(30) ||
                entries.Count > 1 && (entries.Count > 64 || entries.Sum(e => (long)e.Size) > MaxBytes))) entries.RemoveFirst();
        }
        public static string Store(JsonValue full)
        {
            if (full == null) full = JsonValue.NewObject();
            var id = Guid.NewGuid().ToString("N");
            lock (gate)
            {
                entries.AddLast(new Entry { Id = id, Data = full, Time = DateTime.UtcNow, Generation = AgentTurnContext.GameGeneration, Size = full.ToJson().Length * 2 });
                Prune();
            }
            return id;
        }
        public static string Store(string jsonOrText) => Store(StrictJson.Parse(jsonOrText) ?? JsonValue.Of(jsonOrText));
        public static string Compact(JsonValue full, int maxChars)
        {
            var raw = full.ToJson();
            var id = Store(full);
            var o = JsonValue.NewObject().Set("ok", full.GetBool("ok")).Set("changed", full.GetBool("changed"))
                .Set("truncated", true).Set("total_chars", raw.Length).Set("result_id", id).Set("evidence_hash",ObservationFingerprint.Content(raw))
                .Set("next", "get_tool_result with result_id and optional path (e.g. /data), offset, limit. Result expires after 30 min or cache pressure.");
            foreach (var key in new[] { "status", "error", "errorClass" }) if (full.Has(key)) o[key] = full[key];
            string text = full.GetString("result", "");
            int cap = Math.Max(0, Math.Min(2000, maxChars - o.ToJson().Length - 100));
            o.Set("result", text.Length <= cap ? text : text.Substring(0, cap));
            if (full["data"]?.IsObject == true)
            {
                var shape = JsonValue.NewObject();
                foreach (var kv in full["data"].Obj.Take(12)) shape.Set(kv.Key, kv.Value.Type + (kv.Value.IsArray || kv.Value.IsObject ? " (" + kv.Value.Count + ")" : ""));
                o["data_shape"] = shape;
            }
            else if (full["data"]?.IsArray == true) o.Set("data_items", full["data"].Count);
            while (o.ToJson().Length > Math.Max(512,maxChars) && o.GetString("result", "").Length > 0)
            { string current = o.GetString("result"); o.Set("result", current.Substring(0,current.Length/2)); }
            if (o.ToJson().Length > Math.Max(512,maxChars)) o.Remove("data_shape");
            return o.ToJson();
        }
        public static ToolResult Read(JsonValue args)
        {
            Entry e;
            lock (gate) { Prune(); e = entries.FirstOrDefault(x => x.Id == args.GetString("result_id") && x.Generation == AgentTurnContext.GameGeneration); }
            if (e == null) return ToolResult.Fail("not_found", "Result expired or belongs to another loaded game. Repeat the original observation with narrower filters.");
            var value = e.Data;
            string path = args.GetString("path", "");
            if (path.Length > 0 && !path.StartsWith("/",StringComparison.Ordinal)) return ToolResult.Fail("invalid_args","A JSON pointer is empty or begins with /. Use ~1 for / and ~0 for ~ in keys.");
            foreach (var part in path.Length == 0 ? new string[0] : path.Substring(1).Split('/'))
            {
                string key = part.Replace("~1", "/").Replace("~0", "~");
                if (value?.IsObject == true) value = value[key];
                else if (value?.IsArray == true && int.TryParse(key, out int index)) value = value[index];
                else value = null;
                if (value == null) return ToolResult.Fail("not_found", "No value at JSON pointer " + path + ".");
            }
            int offset = Math.Max(0, args.GetInt("offset"));
            int limit = Math.Max(1, Math.Min(100, args.GetInt("limit", 20)));
            JsonValue data; int total, returned;
            if (value.IsArray) { total = value.Count; data = JsonValue.NewArray(); foreach (var x in value.Arr.Skip(offset).Take(limit)) data.Add(x); returned = data.Count; }
            else if (value.IsObject) { total = value.Count; data = JsonValue.NewObject(); foreach (var x in value.Obj.Skip(offset).Take(limit)) data[x.Key] = x.Value; returned = data.Count; }
            else if (value.IsString) { total = value.Str.Length; int n = Math.Min(Math.Max(0, total - offset), limit * 80); data = JsonValue.Of(offset >= total ? "" : value.Str.Substring(offset, n)); returned = n; }
            else { total = 1; returned = offset == 0 ? 1 : 0; data = offset == 0 ? value : JsonValue.NewArray(); }
            var page = JsonValue.NewObject().Set("result_id", e.Id).Set("path", path).Set("offset", offset).Set("total", total).Set("returned", returned);
            page["value"] = data;
            if (offset + returned < total) page.Set("next_offset", offset + returned);
            return ToolResult.NoChange("Stored result page. Follow /key or /index in path to inspect a large nested value.", page);
        }
    }
}
