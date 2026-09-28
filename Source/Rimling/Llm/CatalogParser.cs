using System;
using System.Collections.Generic;
using System.Globalization;
using Rimling.Core;

namespace Rimling.Llm
{
    // One entry of GET /api/v1/models, reduced to what Rimling needs.
    public sealed class RawModel
    {
        public string Id, Name;
        public long Created;
        public int Context, MaxOutputTokens;
        public double? Prompt, Completion, CacheRead;
        public List<string> Params = new List<string>();
        public List<string> OutModalities = new List<string>();
        public List<string> InModalities = new List<string>();
        public List<string> Voices = new List<string>();
        public List<string> Efforts = new List<string>();
    }

    // Parsing, eligibility filters and the price-per-standard-use normalization.
    public static class CatalogParser
    {
        public const int WindowDays = 90;
        public const int WideWindowDays = 365;
        public const int MinCandidates = 4;
        public const int MinTextContext = 64000;
        public const double MaxSttUsdPerSecond = 0.01;   // plausibility cap (1 ct per second of audio)

        public static List<RawModel> Parse(string body)
        {
            var res = new List<RawModel>();
            var j = JsonValue.Parse(body);
            var data = j?["data"];
            if (data == null || !data.IsArray) return res;
            foreach (var m in data.Arr)
            {
                if (m == null || !m.IsObject) continue;
                string id = m.GetString("id");
                if (string.IsNullOrEmpty(id)) continue;
                var r = new RawModel
                {
                    Id = id.Trim(),
                    Name = m.GetString("name", id),
                    Created = (long)m.GetDouble("created", 0),
                    Context = m.GetInt("context_length", 0),
                    MaxOutputTokens = m["top_provider"]?.GetInt("max_completion_tokens", 0) ?? 0,
                };
                var pr = m["pricing"];
                r.Prompt = Price(pr?["prompt"]);
                r.Completion = Price(pr?["completion"]);
                r.CacheRead = Price(pr?["input_cache_read"]);
                r.Params = m.GetStringList("supported_parameters");
                var arch = m["architecture"];
                r.OutModalities = arch?.GetStringList("output_modalities") ?? new List<string>();
                r.InModalities = arch?.GetStringList("input_modalities") ?? new List<string>();
                // Older/other listings only carry "modality": "text+image->text".
                if (r.InModalities.Count == 0)
                {
                    string modality = arch?.GetString("modality") ?? "";
                    int arrow = modality.IndexOf("->", StringComparison.Ordinal);
                    string input = arrow >= 0 ? modality.Substring(0, arrow) : "";
                    foreach (var part in input.Split('+'))
                        if (part.Trim().Length > 0) r.InModalities.Add(part.Trim().ToLowerInvariant());
                }
                r.Voices = m.GetStringList("supported_voices");
                var rs = m["reasoning"];
                r.Efforts = rs?.GetStringList("supported_efforts") ?? new List<string>();
                // Models that only take a reasoning token budget: OpenRouter maps "effort" onto that budget
                // (verified live: qwen3.7-flash tool call 4.4 s → 1.5 s with effort "low").
                if (r.Efforts.Count == 0 && rs != null && rs.GetBool("supports_max_tokens"))
                    r.Efforts = rs.GetBool("mandatory")
                        ? new List<string> { "minimal", "low", "medium", "high" }
                        : new List<string> { "none", "minimal", "low", "medium", "high" };
                if (r.Efforts.Count == 0 && (r.Params.Contains("reasoning") || r.Params.Contains("reasoning_effort")))
                    r.Efforts = new List<string> { "low", "medium", "high" }; // OpenRouter maps standard levels; no unsupported off/max guess
                res.Add(r);
            }
            return res;
        }

        // Missing, unparsable or negative (-1 = "variable", used by routers) prices count as unknown.
        static double? Price(JsonValue v)
        {
            if (v == null || v.IsNull) return null;
            double d;
            if (v.IsNumber) d = v.Number;
            else if (!(v.IsString && double.TryParse(v.Str, NumberStyles.Float, CultureInfo.InvariantCulture, out d))) return null;
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0) return null;
            return d;
        }

        // Routers, aliases, batch variants and stealth models are unsuitable for a real-time companion.
        public static bool IdAllowed(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (id.StartsWith("~", StringComparison.Ordinal) || id.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("stealth/", StringComparison.OrdinalIgnoreCase)) return false;
            if (id.EndsWith(":batch", StringComparison.OrdinalIgnoreCase)) return false;
            if (id.EndsWith("-contributor", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        // The model takes image input (OpenRouter architecture.input_modalities contains "image").
        public static bool AcceptsImages(RawModel r)
        {
            if (r?.InModalities == null) return false;
            foreach (var m in r.InModalities)
                if (string.Equals(m, "image", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool IsFree(RawModel r)
        {
            if (r.Id.EndsWith(":free", StringComparison.OrdinalIgnoreCase)) return true;
            return r.Prompt == 0 && r.Completion == 0 && (r.CacheRead ?? 0) == 0;
        }

        // USD per standard use: text = one thinking step (3k fresh + 5k cached input, 700 output tokens);
        // TTS = one 300-character spoken reply; STT = one 8-second utterance. False = unit unknown.
        public static bool TryCostPerUse(RawModel r, ModelKind kind, out double cost)
        {
            cost = 0;
            if (r.Prompt == null || r.Completion == null) return false;
            double p = r.Prompt.Value, c = r.Completion.Value;
            switch (kind)
            {
                case ModelKind.Text:
                    cost = 3000 * p + 5000 * (r.CacheRead ?? p) + 700 * c;
                    return true;
                case ModelKind.Tts:
                    if (c == 0) { cost = p * 300; return true; }           // priced per character
                    // Token-priced (e.g. Gemini TTS). Measured: 58 chars → 15 prompt + 123 completion tokens.
                    cost = 78 * p + 640 * c;
                    return true;
                case ModelKind.Stt:
                    if (c != 0) return false;                               // token-priced STT: unit unclear
                    if (p > MaxSttUsdPerSecond) return false;               // implausible (e.g. $0.10/s)
                    cost = p * 8;                                           // prompt = USD per audio second
                    return true;
            }
            return false;
        }

        // Full ModelInfo without eligibility filters (for lookups of any slug). Cost 0 when unknown.
        public static ModelInfo ToInfo(RawModel r, ModelKind kind)
        {
            TryCostPerUse(r, kind, out double cost);
            var mi = new ModelInfo
            {
                Id = r.Id,
                Name = string.IsNullOrEmpty(r.Name) ? r.Id : r.Name,
                Kind = kind,
                CreatedUnix = r.Created,
                UnitPriceIn = r.Prompt ?? 0,
                UnitPriceOut = r.Completion ?? 0,
                UnitPriceCacheRead = r.CacheRead ?? r.Prompt ?? 0,
                CostPerUse = cost,
                CostUnitLabel = LlmText.UnitLabel(kind),
                ContextLength = r.Context,
                MaxOutputTokens = r.MaxOutputTokens,
                SupportsTools = r.Params.Contains("tools"),
                SupportsImages = AcceptsImages(r),
                IsFree = IsFree(r),
            };
            if (kind == ModelKind.Tts) mi.Voices.AddRange(r.Voices);
            return mi;
        }

        // Eligibility for the picker (free models stay in; they are hidden later unless allowed).
        public static ModelInfo Candidate(RawModel r, ModelKind kind, long nowUnix, int maxAgeDays)
        {
            if (!IdAllowed(r.Id)) return null;
            if (r.Created <= 0 || nowUnix - r.Created > (long)maxAgeDays * 86400L) return null;
            if (r.Prompt == null || r.Completion == null) return null;
            if (kind == ModelKind.Text)
            {
                if (!r.Params.Contains("tools")) return null;
                if (r.Context < MinTextContext) return null;
                if (r.OutModalities.Count > 0 && !r.OutModalities.Contains("text")) return null;
            }
            if (!TryCostPerUse(r, kind, out _)) return null;
            return ToInfo(r, kind);
        }

        // Candidates of one kind within 90 days; widened to 365 days if fewer than 4 usable ones remain.
        public static List<ModelInfo> Candidates(List<RawModel> raws, ModelKind kind, long nowUnix, bool allowFree, out bool widened)
        {
            widened = false;
            var list = Collect(raws, kind, nowUnix, WindowDays);
            if (CountVisible(list, allowFree) < MinCandidates)
            {
                var wide = Collect(raws, kind, nowUnix, WideWindowDays);
                if (wide.Count > list.Count) { list = wide; widened = true; }
            }
            return list;
        }

        static List<ModelInfo> Collect(List<RawModel> raws, ModelKind kind, long nowUnix, int days)
        {
            var res = new List<ModelInfo>();
            var seen = new HashSet<string>();
            foreach (var r in raws)
            {
                var mi = Candidate(r, kind, nowUnix, days);
                if (mi != null && seen.Add(mi.Id)) res.Add(mi);
            }
            return res;
        }

        public static int CountVisible(List<ModelInfo> list, bool allowFree)
        {
            int n = 0;
            foreach (var m in list) if (allowFree || !m.IsFree) n++;
            return n;
        }
    }
}
