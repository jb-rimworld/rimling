using System;
using Rimling.Core;
using Verse;

namespace Rimling.Cli
{
    // Translation helper that is safe to call from worker threads. RimWorld's Translate(args)
    // formatter uses shared static buffers, so lookups are marshalled to the main thread when
    // possible and {0}, {1}, ... placeholders are filled in here.
    public static class CliText
    {
        public static string T(string key, params object[] args)
        {
            string raw = Lookup(key);
            if (args != null)
                for (int i = 0; i < args.Length; i++)
                    raw = raw.Replace("{" + i + "}", args[i] == null ? "" : args[i].ToString());
            return raw;
        }

        static string Lookup(string key)
        {
            if (RimlingMainThread.IsMainThread) return LookupDirect(key);
            try { return RimlingMainThread.Run(() => LookupDirect(key), 2000); }
            catch (Exception) { return LookupDirect(key); }
        }

        static string LookupDirect(string key)
        {
            try
            {
                if (key.TryTranslate(out TaggedString t)) return t.RawText;
                var def = LanguageDatabase.defaultLanguage;
                if (def != null && def.TryGetTextFromKey(key, out TaggedString d)) return d.RawText;
            }
            catch (Exception) { }
            return key;
        }
    }
}
