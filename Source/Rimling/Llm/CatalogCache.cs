using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    // Parsed catalog + probe results as compact JSON for settings.catalogCacheJson (TTL 24 h).
    public static class CatalogCache
    {
        // 2: adds "img" (image input). A version-1 cache is still read, but marked for a background refresh
        // (it does not know which models can see images).
        const int Version = 3;
        const int OldestReadable = 1;
        public const long TtlSeconds = 24 * 3600;

        public static string Serialize(CatalogSnapshot snap, ICollection<string> extraIds)
        {
            var root = JsonValue.NewObject().Set("v", Version).Set("at", snap.LoadedAtUnix);
            var widened = JsonValue.NewArray();
            foreach (var k in snap.Widened) widened.Add(JsonValue.Of((int)k));
            root["widened"] = widened;
            var models = JsonValue.NewArray();
            var written = new HashSet<string>();
            foreach (ModelKind kind in new[] { ModelKind.Text, ModelKind.Tts, ModelKind.Stt })
                foreach (var m in snap.Of(kind))
                    if (written.Add(m.Id)) models.Add(Write(m, snap, false));
            if (extraIds != null)
                foreach (var id in extraIds)
                    if (!string.IsNullOrEmpty(id) && !written.Contains(id) && snap.ById.TryGetValue(id, out var m) && written.Add(id))
                        models.Add(Write(m, snap, true));
            root["models"] = models;
            return root.ToJson();
        }

        static JsonValue Write(ModelInfo m, CatalogSnapshot snap, bool extra)
        {
            var o = JsonValue.NewObject()
                .Set("id", m.Id).Set("n", m.Name ?? m.Id).Set("k", (int)m.Kind).Set("c", m.CreatedUnix)
                .Set("pi", m.UnitPriceIn).Set("po", m.UnitPriceOut).Set("pc", m.UnitPriceCacheRead)
                .Set("u", m.CostPerUse).Set("ctx", m.ContextLength).Set("maxout", m.MaxOutputTokens).Set("t", m.SupportsTools).Set("f", m.IsFree);
            if (m.SupportsImages) o.Set("img", true);
            if (extra) o.Set("x", true);
            if (m.Voices.Count > 0) o["vo"] = JsonValue.ArrayOf(m.Voices);
            if (m.ProbePassed.HasValue) o.Set("pp", m.ProbePassed.Value);
            if (m.ProbeLatencyMs.HasValue) o.Set("pl", Math.Round(m.ProbeLatencyMs.Value));
            if (snap.Efforts.TryGetValue(m.Id, out var eff) && eff.Count > 0) o["ef"] = JsonValue.ArrayOf(eff);
            return o;
        }

        public static CatalogSnapshot Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var root = JsonValue.Parse(json);
            if (root == null || !root.IsObject) return null;
            int v = root.GetInt("v");
            if (v < OldestReadable || v > Version) return null;
            var snap = new CatalogSnapshot { LoadedAtUnix = (long)root.GetDouble("at"), NeedsRefresh = v < Version };
            var widened = root["widened"];
            if (widened != null && widened.IsArray) foreach (var w in widened.Arr) snap.Widened.Add((ModelKind)w.AsInt());
            var models = root["models"];
            if (models == null || !models.IsArray) return null;
            foreach (var o in models.Arr)
            {
                string id = o?.GetString("id");
                if (string.IsNullOrEmpty(id)) continue;
                var m = new ModelInfo
                {
                    Id = id,
                    Name = o.GetString("n", id),
                    Kind = (ModelKind)o.GetInt("k"),
                    CreatedUnix = (long)o.GetDouble("c"),
                    UnitPriceIn = o.GetDouble("pi"),
                    UnitPriceOut = o.GetDouble("po"),
                    UnitPriceCacheRead = o.GetDouble("pc"),
                    CostPerUse = o.GetDouble("u"),
                    CostUnitLabel = LlmText.UnitLabel((ModelKind)o.GetInt("k")),
                    ContextLength = o.GetInt("ctx"),
                    MaxOutputTokens = o.GetInt("maxout"),
                    SupportsTools = o.GetBool("t"),
                    SupportsImages = o.GetBool("img"),
                    IsFree = o.GetBool("f"),
                };
                m.Voices.AddRange(o.GetStringList("vo"));
                if (o.Has("pp")) m.ProbePassed = o.GetBool("pp");
                if (o.Has("pl")) m.ProbeLatencyMs = o.GetDouble("pl");
                var eff = o.GetStringList("ef");
                if (eff.Count > 0) snap.Efforts[id] = eff;
                snap.ById[id] = m;
                if (!o.GetBool("x")) snap.Of(m.Kind).Add(m);
            }
            return snap;
        }
    }
}
