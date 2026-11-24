using System;
using System.Collections.Generic;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // What Rimling speaks and listens with right now:
    //  - short translated labels for the settings summary ("Thinking: X · Listening: Y · Speaking: Z"),
    //    e.g. "OpenRouter · Gemini 3.8 Flash Lite TTS" or "Computer voice (free)";
    //  - one log line whenever the engine in use (or the reason for it) changes;
    //  - a throttled, plain-language message when the AI voice fails and Rimling babbles instead, so a failing
    //    voice is never silent.
    // MAIN THREAD. Labels are recomputed at most once per second and only when a relevant setting, the language
    // or the model list changed; off the main thread the last value is returned.
    internal static class VoiceStatus
    {
        const float RecheckSeconds = 1f;
        const float NoticeGapSeconds = 600f;

        static float nextCheck = -1f;
        static string speechSig, hearingSig;
        static string speechBase = "", speechLabel = "", hearingLabel = "";
        static bool speechPaid, capShown;
        static string lastSpeechLog, lastHearingLog;
        static readonly Dictionary<string, float> lastNotice = new Dictionary<string, float>();

        public static string SpeechLabel { get { Refresh(); return speechLabel; } }
        public static string HearingLabel { get { Refresh(); return hearingLabel; } }

        public static void Invalidate() { nextCheck = -1f; speechSig = null; hearingSig = null; }

        static void Refresh()
        {
            if (!RimlingMainThread.IsMainThread) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextCheck) return;
            nextCheck = now + RecheckSeconds;
            try
            {
                var s = RimlingMod.Settings;
                string common = LanguageKey() + "|" + CatalogStamp();
                string sig = SpeechSignature(s) + "|" + common;
                bool baseChanged = false;
                if (sig != speechSig)
                {
                    speechSig = sig;
                    speechBase = BuildSpeechLabel(s, out speechPaid);
                    baseChanged = true;
                }
                bool cap = speechPaid && VoiceService.OverCapNow(s);
                if (baseChanged || cap != capShown)
                {
                    capShown = cap;
                    speechLabel = cap ? (string)"Rimling.Voice.Label.CapBabble".Translate().Formatted(speechBase) : speechBase;
                }
                sig = HearingSignature(s) + "|" + common;
                if (sig != hearingSig)
                {
                    hearingSig = sig;
                    hearingLabel = BuildHearingLabel(s);
                }
            }
            catch (Exception e) { VoiceLog.Exception("status", "voice status label", e); }
        }

        static string LanguageKey()
        {
            try { return LanguageDatabase.activeLanguage?.folderName ?? ""; } catch { return ""; }
        }

        static long CatalogStamp()
        {
            try { return RimlingServices.Catalog?.LoadedAtUnix ?? 0; } catch { return 0; }
        }

        static string SpeechSignature(RimlingSettings s)
        {
            if (s == null) return "-";
            return (int)s.voiceOutput + "|" + (int)s.speechProvider + "|" + (int)s.billingPath + "|" + s.HasOpenRouterKey + "|"
                + !string.IsNullOrWhiteSpace(s.customTtsBaseUrl) + "|" + s.orTtsModel + "|" + s.orTtsFallback;
        }

        static string HearingSignature(RimlingSettings s)
        {
            if (s == null) return "-";
            return VoiceService.MicSupported + "|" + s.voiceInputEnabled + "|" + s.micUnavailable + "|" + (int)s.hearingProvider + "|"
                + (int)s.billingPath + "|" + s.HasOpenRouterKey + "|" + !string.IsNullOrWhiteSpace(s.customSttBaseUrl) + "|" + s.orSttModel + "|" + s.orSttFallback;
        }

        static string BuildSpeechLabel(RimlingSettings s, out bool paid)
        {
            paid = false;
            if (s == null || s.voiceOutput == VoiceOutput.Off) return "Rimling.Voice.Label.Off".Translate();
            if (s.voiceOutput == VoiceOutput.Babble) return "Rimling.Voice.Label.Babble".Translate();
            switch (VoiceEngines.SpeechRoute(s, out _))
            {
                case VoiceRoute.OpenRouter:
                {
                    paid = true;
                    string model = OpenRouterTts.EffectiveModel(s, out _);
                    return "Rimling.Voice.Label.OpenRouter".Translate().Formatted(OpenRouterAudio.ModelLabel(model, FindModel(model)));
                }
                case VoiceRoute.Custom:
                    return "Rimling.Voice.Label.Custom".Translate();
                case VoiceRoute.System:
                    return (SystemTts.Available() ? "Rimling.Voice.Label.System" : "Rimling.Voice.Label.NoVoice").Translate();
                default:
                    return "Rimling.Voice.Label.NoVoice".Translate();
            }
        }

        static string BuildHearingLabel(RimlingSettings s)
        {
            if (!VoiceService.MicSupported) return (VoiceService.MicBlockedByGameEngine ? "Rimling.Voice.Label.HearEngine" : "Rimling.Voice.Label.HearMac").Translate();
            if (s == null || !s.voiceInputEnabled || s.hearingProvider == HearingProvider.Off) return "Rimling.Voice.Label.HearOff".Translate();
            if (s.micUnavailable) return "Rimling.Voice.Label.HearMicSilent".Translate();
            switch (VoiceEngines.HearingRoute(s, out _))
            {
                case VoiceRoute.OpenRouter:
                {
                    string model = OpenRouterStt.EffectiveModel(s, out _);
                    return "Rimling.Voice.Label.OpenRouter".Translate().Formatted(OpenRouterAudio.ModelLabel(model, FindModel(model)));
                }
                case VoiceRoute.Custom:
                    return "Rimling.Voice.Label.HearCustom".Translate();
                default:
                    return "Rimling.Voice.Label.HearNotSetUp".Translate();
            }
        }

        static ModelInfo FindModel(string id)
        {
            try { return RimlingServices.Catalog?.Find(id); } catch { return null; }
        }

        // ---------- log: which engine is used and why (once per change) ----------

        public static void LogSpeech(string what, string reason)
        {
            string line = what + " – " + (reason ?? "");
            if (line == lastSpeechLog) return;
            lastSpeechLog = line;
            RLog.Msg("[Voice] speaking with " + RLog.Redact(line));
        }

        public static void LogHearing(string what, string reason)
        {
            string line = what + " – " + (reason ?? "");
            if (line == lastHearingLog) return;
            lastHearingLog = line;
            RLog.Msg("[Voice] listening with " + RLog.Redact(line));
        }

        // MAIN THREAD, once at start-up: what would be used, so the log answers "why the computer voice?" even
        // before Rimling said anything.
        public static void LogStartup(RimlingSettings s)
        {
            try
            {
                if (s == null) return;
                if (s.voiceOutput == VoiceOutput.Off) LogSpeech("nothing", "voice output is off");
                else if (s.voiceOutput == VoiceOutput.Babble) LogSpeech("babble sounds", "voice output is set to babble");
                else
                {
                    var engine = VoiceEngines.ResolveTts(s, LanguageCodes.CurrentLocale(), out _, out var reason);
                    LogSpeech(engine != null ? engine.LogName : "babble sounds (no voice available)", reason);
                }
                if (!VoiceService.MicSupported) LogHearing("nothing", VoiceService.MicBlockedByGameEngine ? "no microphone support in this game version" : "no microphone on macOS");
                else if (!s.voiceInputEnabled) LogHearing("nothing", "voice input is off");
                else
                {
                    var stt = VoiceEngines.ResolveStt(s, out _, out var why);
                    LogHearing(stt != null ? stt.LogName : "nothing", why);
                }
            }
            catch (Exception e) { VoiceLog.Exception("status-log", "voice start-up summary", e); }
        }

        // ---------- player notices ----------

        // Shows text as a RimWorld message (not the creature's bubble, which may be showing the reply that is being
        // spoken) at most once per 10 minutes per key.
        public static void Notice(string key, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            float now = Time.realtimeSinceStartup;
            if (lastNotice.TryGetValue(key ?? "", out var t) && now - t < NoticeGapSeconds && now >= t) return;
            lastNotice[key ?? ""] = now;
            try
            {
                var type = MessageTypeDefOf.CautionInput ?? MessageTypeDefOf.SilentInput;
                if (type != null) Messages.Message(text, type, false);
            }
            catch (Exception e) { VoiceLog.Exception("notice", "showing voice notice", e); }
        }
    }
}
