using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Chooses the speech (TTS) and hearing (STT) engines from the settings. MAIN THREAD: engines snapshot the
    // settings/catalog and translate their display names when created. Each call returns a fresh instance.
    //
    // Speech, speechProvider = Auto: OpenRouter when billing path is OpenRouter and a key is set → custom server
    //   when configured → the computer's own voice (free) → none.
    // Hearing, hearingProvider = Auto: OpenRouter when a key is set → custom server when configured → none.
    public static class VoiceEngines
    {
        public static TtsEngineBase ResolveTts(RimlingSettings s, string locale, out string whyNot)
        {
            whyNot = null;
            if (s == null) { whyNot = "Rimling.Voice.Tts.Off".Translate(); return null; }
            string iso = LanguageCodes.IsoOfLocale(locale);
            bool hasKey = !string.IsNullOrWhiteSpace(s.openRouterKey);
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customTtsBaseUrl);
            switch (s.speechProvider)
            {
                case SpeechProvider.Off:
                    whyNot = "Rimling.Voice.Tts.Off".Translate();
                    return null;
                case SpeechProvider.OpenRouter:
                    if (!hasKey) { whyNot = "Rimling.Voice.Tts.NoKey".Translate(); return null; }
                    return OpenRouterTts.FromSettings(s, iso);
                case SpeechProvider.Custom:
                    if (!hasCustom) { whyNot = "Rimling.Voice.Tts.NoCustom".Translate(); return null; }
                    return CustomTts.FromSettings(s);
                case SpeechProvider.System:
                    return SystemIfAvailable(locale, out whyNot);
                default: // Auto
                    if (s.billingPath == BillingPath.OpenRouter && hasKey) return OpenRouterTts.FromSettings(s, iso);
                    if (hasCustom) return CustomTts.FromSettings(s);
                    return SystemIfAvailable(locale, out whyNot);
            }
        }

        static TtsEngineBase SystemIfAvailable(string locale, out string whyNot)
        {
            var e = SystemTts.Create(locale);
            if (e.IsReady(out whyNot)) return e;
            return null;
        }

        public static SttEngineBase ResolveStt(RimlingSettings s, out string whyNot)
        {
            whyNot = null;
            if (s == null) { whyNot = "Rimling.Voice.Why.NoStt".Translate(); return null; }
            bool hasKey = !string.IsNullOrWhiteSpace(s.openRouterKey);
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customSttBaseUrl);
            switch (s.hearingProvider)
            {
                case HearingProvider.Off:
                    whyNot = "Rimling.Voice.Why.SttOff".Translate();
                    return null;
                case HearingProvider.OpenRouter:
                    if (!hasKey) { whyNot = "Rimling.Voice.Why.NoStt".Translate(); return null; }
                    return OpenRouterStt.FromSettings(s);
                case HearingProvider.Custom:
                    if (!hasCustom) { whyNot = "Rimling.Voice.Why.NoStt".Translate(); return null; }
                    return CustomStt.FromSettings(s);
                default: // Auto
                    if (hasKey) return OpenRouterStt.FromSettings(s);
                    if (hasCustom) return CustomStt.FromSettings(s);
                    whyNot = "Rimling.Voice.Why.NoStt".Translate();
                    return null;
            }
        }

        // Cheap check without allocating an engine (for per-frame UI calls).
        public static bool HasStt(RimlingSettings s, out bool explicitlyOff)
        {
            explicitlyOff = s != null && s.hearingProvider == HearingProvider.Off;
            if (s == null || explicitlyOff) return false;
            bool hasKey = !string.IsNullOrWhiteSpace(s.openRouterKey);
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customSttBaseUrl);
            switch (s.hearingProvider)
            {
                case HearingProvider.OpenRouter: return hasKey;
                case HearingProvider.Custom: return hasCustom;
                default: return hasKey || hasCustom;
            }
        }
    }
}
