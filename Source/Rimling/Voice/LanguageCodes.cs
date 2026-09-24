using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Rimling.Core;

namespace Rimling.Voice
{
    // Maps language names ("German", "Deutsch", "German (Deutsch)", "de", "de-DE") to locales ("de_DE")
    // and ISO-639-1 codes ("de"). Pure functions (worker-safe) except Current*, which read settings/Verse.
    public static class LanguageCodes
    {
        static readonly Dictionary<string, string> byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "english", "en_US" }, { "german", "de_DE" }, { "deutsch", "de_DE" },
            { "french", "fr_FR" }, { "français", "fr_FR" }, { "francais", "fr_FR" },
            { "spanish", "es_ES" }, { "español", "es_ES" }, { "espanol", "es_ES" }, { "españolcastellano", "es_ES" },
            { "spanishlatin", "es_MX" }, { "españollatinoamérica", "es_MX" },
            { "italian", "it_IT" }, { "italiano", "it_IT" },
            { "portuguese", "pt_PT" }, { "português", "pt_PT" }, { "portugues", "pt_PT" },
            { "portuguesebrazilian", "pt_BR" }, { "portuguêsbrasileiro", "pt_BR" }, { "brazilian", "pt_BR" },
            { "dutch", "nl_NL" }, { "nederlands", "nl_NL" },
            { "polish", "pl_PL" }, { "polski", "pl_PL" },
            { "russian", "ru_RU" }, { "русский", "ru_RU" },
            { "ukrainian", "uk_UA" }, { "українська", "uk_UA" },
            { "japanese", "ja_JP" }, { "日本語", "ja_JP" },
            { "korean", "ko_KR" }, { "한국어", "ko_KR" },
            { "chinese", "zh_CN" }, { "chinesesimplified", "zh_CN" }, { "简体中文", "zh_CN" },
            { "chinesetraditional", "zh_TW" }, { "繁體中文", "zh_TW" },
            { "czech", "cs_CZ" }, { "čeština", "cs_CZ" },
            { "danish", "da_DK" }, { "dansk", "da_DK" },
            { "finnish", "fi_FI" }, { "suomi", "fi_FI" },
            { "hungarian", "hu_HU" }, { "magyar", "hu_HU" },
            { "norwegian", "nb_NO" }, { "norsk", "nb_NO" }, { "norskbokmål", "nb_NO" },
            { "swedish", "sv_SE" }, { "svenska", "sv_SE" },
            { "turkish", "tr_TR" }, { "türkçe", "tr_TR" },
            { "romanian", "ro_RO" }, { "română", "ro_RO" },
            { "greek", "el_GR" }, { "ελληνικά", "el_GR" },
            { "catalan", "ca_ES" }, { "català", "ca_ES" },
            { "estonian", "et_EE" }, { "eesti", "et_EE" },
            { "slovak", "sk_SK" }, { "slovenčina", "sk_SK" },
            { "vietnamese", "vi_VN" }, { "tiếngviệt", "vi_VN" },
        };

        // Default region when only an ISO code is given.
        static readonly Dictionary<string, string> defaultRegion = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "en", "US" }, { "de", "DE" }, { "fr", "FR" }, { "es", "ES" }, { "it", "IT" }, { "pt", "BR" }, { "nl", "NL" },
            { "pl", "PL" }, { "ru", "RU" }, { "uk", "UA" }, { "ja", "JP" }, { "ko", "KR" }, { "zh", "CN" }, { "cs", "CZ" },
            { "da", "DK" }, { "fi", "FI" }, { "hu", "HU" }, { "nb", "NO" }, { "no", "NO" }, { "sv", "SE" }, { "tr", "TR" },
            { "ro", "RO" }, { "el", "GR" }, { "ca", "ES" }, { "et", "EE" }, { "sk", "SK" }, { "vi", "VN" },
        };

        // English language names as used by some TTS voice ids (e.g. MiniMax "German_…").
        static readonly Dictionary<string, string> englishName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "en", "English" }, { "de", "German" }, { "fr", "French" }, { "es", "Spanish" }, { "it", "Italian" },
            { "pt", "Portuguese" }, { "nl", "Dutch" }, { "pl", "Polish" }, { "ru", "Russian" }, { "uk", "Ukrainian" },
            { "ja", "Japanese" }, { "ko", "Korean" }, { "zh", "Chinese" }, { "cs", "Czech" }, { "da", "Danish" },
            { "fi", "Finnish" }, { "hu", "Hungarian" }, { "nb", "Norwegian" }, { "sv", "Swedish" }, { "tr", "Turkish" },
            { "ro", "Romanian" }, { "el", "Greek" }, { "ca", "Catalan" }, { "et", "Estonian" }, { "sk", "Slovak" }, { "vi", "Vietnamese" },
        };

        static readonly Regex isoLike = new Regex(@"^([A-Za-z]{2,3})(?:[-_]([A-Za-z0-9]{2,4}))?$");

        // "German (Deutsch)" → "de_DE". Unknown → "en_US".
        public static string Locale(string languageName)
        {
            if (string.IsNullOrWhiteSpace(languageName)) return "en_US";
            string s = languageName.Trim();
            var m = isoLike.Match(s);
            if (m.Success && s.Length <= 7 && !byName.ContainsKey(s))
            {
                string lang = m.Groups[1].Value.ToLowerInvariant();
                string region = m.Groups[2].Success ? m.Groups[2].Value.ToUpperInvariant() : (defaultRegion.TryGetValue(lang, out var r) ? r : lang.ToUpperInvariant());
                return lang + "_" + region;
            }
            if (TryName(s, out var loc)) return loc;
            int p = s.IndexOf('(');
            if (p > 0)
            {
                if (TryName(s.Substring(0, p), out loc)) return loc;
                int q = s.LastIndexOf(')');
                if (q > p && TryName(s.Substring(p + 1, q - p - 1), out loc)) return loc;
            }
            return "en_US";
        }

        static bool TryName(string s, out string locale)
        {
            string key = Regex.Replace(s ?? "", @"[\s\(\)]", "");
            return byName.TryGetValue(key, out locale);
        }

        public static string Iso(string languageName)
        {
            string loc = Locale(languageName);
            int i = loc.IndexOf('_');
            return i > 0 ? loc.Substring(0, i) : loc;
        }

        public static string IsoOfLocale(string locale)
        {
            if (string.IsNullOrEmpty(locale)) return "en";
            int i = locale.IndexOfAny(new[] { '_', '-' });
            return (i > 0 ? locale.Substring(0, i) : locale).ToLowerInvariant();
        }

        public static string EnglishName(string iso)
        {
            return iso != null && englishName.TryGetValue(iso, out var n) ? n : "English";
        }

        // MAIN THREAD (reads settings + the active game language).
        public static string CurrentLocale()
        {
            var s = RimlingMod.Settings;
            try { return Locale(s != null ? s.EffectiveLanguageName() : "English"); }
            catch { return "en_US"; }
        }

        public static string CurrentIso() => IsoOfLocale(CurrentLocale());
    }
}
