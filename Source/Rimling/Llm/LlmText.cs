using System;
using System.Collections.Concurrent;
using System.Globalization;
using Rimling.Core;
using Verse;

namespace Rimling.Llm
{
    // Player-visible text for the Llm module, usable from ANY thread.
    // Translations are read on the main thread (warm-up at Init + language-change check) and cached;
    // worker threads only read the cache. Placeholders use RimWorld's {0}, {1} … style.
    public static class LlmText
    {
        const string Prefix = "Rimling.Llm.";
        static readonly ConcurrentDictionary<string, string> cache = new ConcurrentDictionary<string, string>();
        static object lastLanguage;

        // MAIN THREAD. Pre-translates every Rimling.Llm.* key of the active and the default language.
        public static void Warm()
        {
            try
            {
                cache.Clear();
                var active = LanguageDatabase.activeLanguage;
                var fallback = LanguageDatabase.defaultLanguage;
                lastLanguage = active;
                // Force both languages to load their keyed data now (on the main thread).
                "Rimling.Llm.Backend.OpenRouter".Translate();
                fallback?.TryGetTextFromKey("Rimling.Llm.Backend.OpenRouter", out _);
                foreach (var lang in new[] { active, fallback })
                {
                    if (lang?.keyedReplacements == null) continue;
                    foreach (var key in lang.keyedReplacements.Keys)
                        if (key != null && key.StartsWith(Prefix, StringComparison.Ordinal) && !cache.ContainsKey(key))
                            cache[key] = key.Translate().RawText ?? key;
                }
            }
            catch (Exception e) { RLog.Exception("Llm text warm-up", e); }
        }

        // MAIN THREAD, cheap. Rebuilds the cache when the player switched the game language.
        public static void CheckLanguageChanged()
        {
            try { if (!ReferenceEquals(LanguageDatabase.activeLanguage, lastLanguage)) Warm(); } catch { }
        }

        public static string Get(string key, params object[] args)
        {
            if (string.IsNullOrEmpty(key)) return "";
            if (!cache.TryGetValue(key, out var tpl))
            {
                // Rare: key not warmed. Translate() is a plain dictionary read once data is loaded.
                try { tpl = key.Translate().RawText; } catch { tpl = key; }
                if (string.IsNullOrEmpty(tpl)) tpl = key;
                cache[key] = tpl;
            }
            if (args == null || args.Length == 0) return tpl;
            string s = tpl;
            for (int i = 0; i < args.Length; i++)
                s = s.Replace("{" + i + "}", Convert.ToString(args[i], CultureInfo.InvariantCulture) ?? "");
            return s;
        }

        // Text of the same key in the game's default language (English), or null. MAIN THREAD preferred.
        public static string GetDefaultLanguage(string key)
        {
            try
            {
                var d = LanguageDatabase.defaultLanguage;
                if (d != null && d.TryGetTextFromKey(key, out var t)) return t.RawText;
            }
            catch { }
            return null;
        }

        // ---------- number formatting (plain language, localized decimal separator) ----------
        public static string Num(double v, string format)
        {
            string s = v.ToString(format, CultureInfo.InvariantCulture);
            string sep = Get("Rimling.Llm.DecimalSeparator");
            if (!string.IsNullOrEmpty(sep) && sep != "." && sep.Length <= 2) s = s.Replace(".", sep);
            return s;
        }

        public static string Usd(double usd)
        {
            if (double.IsNaN(usd) || double.IsInfinity(usd)) usd = 0;
            usd = Math.Round(usd, 6);   // float caps like 0.01f would otherwise print as 0.010
            string fmt = usd == 0 || usd >= 0.01 ? "0.00" : usd >= 0.001 ? "0.000" : "0.0000";
            return Get("Rimling.Llm.UsdFormat", Num(usd, fmt));
        }

        // "0.02 cents" style amounts for model prices.
        public static string Cents(double usd)
        {
            double c = Math.Max(0, usd * 100.0);
            string num;
            if (c == 0) num = "0";
            else if (c >= 10) num = Num(c, "0");
            else if (c >= 1) num = Num(c, "0.#");
            else if (c >= 0.1) num = Num(c, "0.##");
            else if (c >= 0.01) num = Num(c, "0.###");
            else if (c >= 0.0001) num = Num(c, "0.####");
            else return Get("Rimling.Llm.CentsTiny");
            return Get("Rimling.Llm.CentsFormat", num);
        }

        public static string Seconds(double ms) => Num(Math.Max(0, ms) / 1000.0, ms >= 10000 ? "0" : "0.0");

        public static string Ago(long unix)
        {
            if (unix <= 0) return Get("Rimling.Llm.Ago.Never");
            double mins = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix) / 60.0;
            if (mins < 2) return Get("Rimling.Llm.Ago.JustNow");
            if (mins < 120) return Get("Rimling.Llm.Ago.Minutes", (int)mins);
            if (mins < 48 * 60) return Get("Rimling.Llm.Ago.Hours", (int)(mins / 60));
            return Get("Rimling.Llm.Ago.Days", (int)(mins / 1440));
        }

        public static string KindName(ModelKind kind)
        {
            switch (kind)
            {
                case ModelKind.Tts: return Get("Rimling.Llm.Kind.Tts");
                case ModelKind.Stt: return Get("Rimling.Llm.Kind.Stt");
                default: return Get("Rimling.Llm.Kind.Text");
            }
        }

        public static string UnitLabel(ModelKind kind)
        {
            switch (kind)
            {
                case ModelKind.Tts: return Get("Rimling.Llm.Unit.Tts");
                case ModelKind.Stt: return Get("Rimling.Llm.Unit.Stt");
                default: return Get("Rimling.Llm.Unit.Text");
            }
        }

        public static string Trunc(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }
    }
}
