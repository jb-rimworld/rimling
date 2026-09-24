using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    // Tier-based scoring: price (log-normalized), speed (live probe latency) and maker familiarity.
    public static class ModelRanker
    {
        public static readonly HashSet<string> KnownAuthors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "openai", "anthropic", "google", "deepseek", "qwen", "mistralai", "x-ai", "moonshotai", "minimax", "z-ai",
            "meta", "meta-llama", "deepgram", "microsoft", "nvidia", "fireworks", "cohere", "amazon", "fish-audio",
            "assemblyai", "inclusionai",
        };

        public static bool IsKnown(ModelInfo m) => m?.Author != null && KnownAuthors.Contains(m.Author);
        static double Brand(ModelInfo m) => IsKnown(m) ? 1.0 : 0.3;

        static void Weights(ModelTier tier, out double price, out double speed, out double brand)
        {
            switch (tier)
            {
                case ModelTier.Thrifty: price = 0.7; speed = 0.2; brand = 0.1; break;
                case ModelTier.Best: price = 0.15; speed = 0.25; brand = 0.6; break;
                default: price = 0.45; speed = 0.3; brand = 0.25; break;
            }
        }

        // Scores for every model in the pool (normalization over the pool).
        public static Dictionary<ModelInfo, double> Score(IList<ModelInfo> pool, ModelTier tier)
        {
            Weights(tier, out double wp, out double ws, out double wb);
            double lo = double.MaxValue, hi = double.MinValue, fast = double.MaxValue, slow = double.MinValue;
            foreach (var m in pool)
            {
                if (m.CostPerUse > 0) { double l = Math.Log(m.CostPerUse); lo = Math.Min(lo, l); hi = Math.Max(hi, l); }
                if (m.ProbePassed == true && m.ProbeLatencyMs.HasValue) { fast = Math.Min(fast, m.ProbeLatencyMs.Value); slow = Math.Max(slow, m.ProbeLatencyMs.Value); }
            }
            var res = new Dictionary<ModelInfo, double>();
            foreach (var m in pool)
            {
                double p = m.CostPerUse <= 0 ? 1.0 : (hi - lo) < 1e-9 ? 1.0 : 1.0 - (Math.Log(m.CostPerUse) - lo) / (hi - lo);
                double s = 0.5;
                if (m.ProbePassed == true && m.ProbeLatencyMs.HasValue)
                    s = (slow - fast) < 1 ? 1.0 : 1.0 - (m.ProbeLatencyMs.Value - fast) / (slow - fast);
                res[m] = wp * p + ws * s + wb * Brand(m);
            }
            return res;
        }

        // Everything that did not fail a live test (untested counts as usable).
        public static List<ModelInfo> NonFailed(IList<ModelInfo> visible)
        {
            var pool = new List<ModelInfo>();
            foreach (var m in visible) if (m != null && m.ProbePassed != false) pool.Add(m);
            return pool;
        }

        // Models a tier may choose from. Failed probes never qualify. Text tiers filter further.
        public static List<ModelInfo> Eligible(IList<ModelInfo> visible, ModelKind kind, ModelTier tier)
        {
            var pool = NonFailed(visible);
            if (kind != ModelKind.Text || tier == ModelTier.Thrifty || pool.Count == 0) return pool;

            var byCost = new List<ModelInfo>(pool);
            byCost.Sort((a, b) => a.CostPerUse.CompareTo(b.CostPerUse));
            var res = new List<ModelInfo>();
            if (tier == ModelTier.Balanced)
            {
                int cut = (int)Math.Floor(byCost.Count * 0.15);
                for (int i = cut; i < byCost.Count; i++) if (IsKnown(byCost[i])) res.Add(byCost[i]);
            }
            else
            {
                double median = byCost[byCost.Count / 2].CostPerUse;
                if (byCost.Count % 2 == 0) median = (byCost[byCost.Count / 2 - 1].CostPerUse + median) / 2;
                foreach (var m in byCost) if (IsKnown(m) && m.CostPerUse >= median) res.Add(m);
                if (res.Count == 0) foreach (var m in byCost) if (IsKnown(m)) res.Add(m);
            }
            return res.Count > 0 ? res : pool;
        }

        public static List<ModelInfo> Ranked(IList<ModelInfo> visible, ModelKind kind, ModelTier tier)
        {
            var scores = Score(NonFailed(visible), tier);   // normalized over every usable model of the kind
            var eligible = Eligible(visible, kind, tier);
            eligible.Sort((a, b) =>
            {
                scores.TryGetValue(a, out double sa); scores.TryGetValue(b, out double sb);
                int c = sb.CompareTo(sa);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });
            return eligible;
        }

        // Up to n models worth a live test: the tier's best, with at least one other maker included.
        public static List<ModelInfo> ProbeSet(IList<ModelInfo> visible, ModelKind kind, ModelTier tier, int n)
        {
            var ranked = Ranked(visible, kind, tier);
            var res = new List<ModelInfo>();
            for (int i = 0; i < ranked.Count && res.Count < n; i++) res.Add(ranked[i]);
            if (res.Count > 0 && res.TrueForAll(m => m.Author == res[0].Author))
            {
                var other = ranked.Find(m => m.Author != res[0].Author)
                            ?? Ranked(visible, kind, ModelTier.Thrifty).Find(m => m.Author != res[0].Author);
                if (other != null) { if (res.Count >= n) res[res.Count - 1] = other; else res.Add(other); }
            }
            return res;
        }

        public static ModelSuggestion Suggest(IList<ModelInfo> visible, ModelKind kind, ModelTier tier, bool widened)
        {
            var sug = new ModelSuggestion { Kind = kind };
            var ranked = Ranked(visible, kind, tier);
            if (ranked.Count == 0)
            {
                sug.Explanation = LlmText.Get("Rimling.Llm.Explain.None");
                return sug;
            }
            sug.Main = ranked[0];
            sug.Fallback = ranked.Find(m => m.Author != sug.Main.Author)
                           ?? Ranked(visible, kind, ModelTier.Thrifty).Find(m => m.Author != sug.Main.Author);
            sug.Explanation = Explain(sug, tier, widened);
            return sug;
        }

        static string Explain(ModelSuggestion s, ModelTier tier, bool widened)
        {
            var parts = new List<string>();
            string unit = LlmText.UnitLabel(s.Kind);
            parts.Add(LlmText.Get("Rimling.Llm.Explain.Main", s.Main.Name ?? s.Main.Id, LlmText.Cents(s.Main.CostPerUse), unit));
            if (s.Main.ProbePassed == true && s.Main.ProbeLatencyMs.HasValue)
                parts.Add(LlmText.Get("Rimling.Llm.Explain.Tested", LlmText.Seconds(s.Main.ProbeLatencyMs.Value)));
            parts.Add(LlmText.Get("Rimling.Llm.Explain.Tier." + tier));
            if (s.Fallback != null)
                parts.Add(LlmText.Get("Rimling.Llm.Explain.Fallback", s.Fallback.Name ?? s.Fallback.Id, LlmText.Cents(s.Fallback.CostPerUse), unit));
            else parts.Add(LlmText.Get("Rimling.Llm.Explain.NoFallback"));
            if (s.Main.IsFree) parts.Add(LlmText.Get("Rimling.Llm.Explain.Free"));
            if (widened) parts.Add(LlmText.Get("Rimling.Llm.Explain.Widened"));
            return string.Join(" ", parts);
        }
    }
}
