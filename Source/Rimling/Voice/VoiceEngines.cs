using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Where speech output / speech recognition goes, decided from the settings alone (no engine created).
    public enum VoiceRoute { None, OpenRouter, Custom, System }

    // Chooses the speech (TTS) and hearing (STT) engines from the settings. MAIN THREAD: engines snapshot the
    // settings/catalog and translate their display names when created. Each call returns a fresh instance.
    //
    // Speech, speechProvider = Auto (round 2 fix: no longer tied to the billing path, so players who think via a
    // CLI subscription and only added an OpenRouter key for the voice get the AI voice):
    //   own voice server when text also runs on the own server (billing path Custom) and one is set
    //   → OpenRouter whenever a key is set → own voice server when set → the computer's own voice (free) → none.
    // Hearing, hearingProvider = Auto: same order with the own speech-recognition server (this also matches what
    //   the microphone consent dialog tells the player about where the audio goes).
    public static class VoiceEngines
    {
        // Pure settings decision, safe on any thread. reason = short English text for the log (never a secret).
        public static VoiceRoute SpeechRoute(RimlingSettings s, out string reason)
        {
            if (s == null) { reason = "no settings"; return VoiceRoute.None; }
            bool hasKey = s.HasOpenRouterKey;
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customTtsBaseUrl);
            switch (s.speechProvider)
            {
                case SpeechProvider.Off:
                    reason = "voice source is set to off";
                    return VoiceRoute.None;
                case SpeechProvider.OpenRouter:
                    reason = hasKey ? "voice source is set to OpenRouter" : "voice source is set to OpenRouter, but no OpenRouter key is set";
                    return hasKey ? VoiceRoute.OpenRouter : VoiceRoute.None;
                case SpeechProvider.Custom:
                    reason = hasCustom ? "voice source is set to the own voice server" : "voice source is set to the own voice server, but it has no address";
                    return hasCustom ? VoiceRoute.Custom : VoiceRoute.None;
                case SpeechProvider.System:
                    reason = "voice source is set to the computer voice";
                    return VoiceRoute.System;
                default: // Auto
                    if (hasCustom && s.billingPath == BillingPath.Custom)
                    {
                        reason = "Auto: text runs on the own server and an own voice server is set";
                        return VoiceRoute.Custom;
                    }
                    if (hasKey)
                    {
                        reason = "Auto: an OpenRouter key is set (thinking via " + s.billingPath + ")";
                        return VoiceRoute.OpenRouter;
                    }
                    if (hasCustom)
                    {
                        reason = "Auto: no OpenRouter key, own voice server is set";
                        return VoiceRoute.Custom;
                    }
                    reason = "Auto: no OpenRouter key and no own voice server";
                    return VoiceRoute.System;
            }
        }

        // Pure settings decision, safe on any thread. reason = short English text for the log.
        public static VoiceRoute HearingRoute(RimlingSettings s, out string reason)
        {
            if (s == null) { reason = "no settings"; return VoiceRoute.None; }
            bool hasKey = s.HasOpenRouterKey;
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customSttBaseUrl);
            switch (s.hearingProvider)
            {
                case HearingProvider.Off:
                    reason = "speech recognition is set to off";
                    return VoiceRoute.None;
                case HearingProvider.OpenRouter:
                    reason = hasKey ? "speech recognition is set to OpenRouter" : "speech recognition is set to OpenRouter, but no OpenRouter key is set";
                    return hasKey ? VoiceRoute.OpenRouter : VoiceRoute.None;
                case HearingProvider.Custom:
                    reason = hasCustom ? "speech recognition is set to the own server" : "speech recognition is set to the own server, but it has no address";
                    return hasCustom ? VoiceRoute.Custom : VoiceRoute.None;
                default: // Auto
                    if (hasCustom && s.billingPath == BillingPath.Custom)
                    {
                        reason = "Auto: text runs on the own server and an own speech-recognition server is set";
                        return VoiceRoute.Custom;
                    }
                    if (hasKey) { reason = "Auto: an OpenRouter key is set"; return VoiceRoute.OpenRouter; }
                    if (hasCustom) { reason = "Auto: no OpenRouter key, own speech-recognition server is set"; return VoiceRoute.Custom; }
                    reason = "Auto: no OpenRouter key and no own speech-recognition server";
                    return VoiceRoute.None;
            }
        }

        public static TtsEngineBase ResolveTts(RimlingSettings s, string locale, out string whyNot) => ResolveTts(s, locale, out whyNot, out _);

        // MAIN THREAD. whyNot = player-facing sentence when null is returned; reason = English log text.
        public static TtsEngineBase ResolveTts(RimlingSettings s, string locale, out string whyNot, out string reason)
        {
            whyNot = null;
            var route = SpeechRoute(s, out reason);
            switch (route)
            {
                case VoiceRoute.OpenRouter:
                    return OpenRouterTts.FromSettings(s, LanguageCodes.IsoOfLocale(locale));
                case VoiceRoute.Custom:
                    return CustomTts.FromSettings(s);
                case VoiceRoute.System:
                {
                    var e = SystemIfAvailable(locale, out whyNot);
                    if (e == null) reason += "; the computer voice is not available";
                    return e;
                }
                default:
                    if (s == null || s.speechProvider == SpeechProvider.Off) whyNot = "Rimling.Voice.Tts.Off".Translate();
                    else if (s.speechProvider == SpeechProvider.Custom) whyNot = "Rimling.Voice.Tts.NoCustom".Translate();
                    else whyNot = "Rimling.Voice.Tts.NoKey".Translate();
                    return null;
            }
        }

        static TtsEngineBase SystemIfAvailable(string locale, out string whyNot)
        {
            var e = SystemTts.Create(locale);
            if (e.IsReady(out whyNot)) return e;
            return null;
        }

        public static SttEngineBase ResolveStt(RimlingSettings s, out string whyNot) => ResolveStt(s, out whyNot, out _);

        // MAIN THREAD. whyNot = player-facing sentence when null is returned; reason = English log text.
        public static SttEngineBase ResolveStt(RimlingSettings s, out string whyNot, out string reason)
        {
            whyNot = null;
            switch (HearingRoute(s, out reason))
            {
                case VoiceRoute.OpenRouter: return OpenRouterStt.FromSettings(s);
                case VoiceRoute.Custom: return CustomStt.FromSettings(s);
                default:
                    whyNot = (s != null && s.hearingProvider == HearingProvider.Off ? "Rimling.Voice.Why.SttOff" : "Rimling.Voice.Why.NoStt").Translate();
                    return null;
            }
        }

        // Cheap check without allocating an engine (for per-frame UI calls).
        public static bool HasStt(RimlingSettings s, out bool explicitlyOff)
        {
            explicitlyOff = s != null && s.hearingProvider == HearingProvider.Off;
            if (s == null || explicitlyOff) return false;
            return HearingRoute(s, out _) != VoiceRoute.None;
        }
    }
}
