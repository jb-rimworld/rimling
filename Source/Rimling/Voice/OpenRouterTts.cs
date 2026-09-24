using System;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Text-to-speech via OpenRouter POST /api/v1/audio/speech.
    // Verified facts (research/openrouter-audio-billing.md): response_format accepts only "pcm" or "mp3" (never
    // "wav"); Gemini TTS models are pcm-only; pcm = raw 16-bit signed LE, mono, 24 kHz with Content-Type
    // "audio/pcm;rate=24000;channels=1" (we parse rate/channels from it). Billing is per token/character.
    public sealed class OpenRouterTts : TtsEngineBase
    {
        public const string DefaultModel = "google/gemini-3.8-flash-lite-tts";
        const int TimeoutMs = 45000;

        readonly string key;
        readonly bool zdr;
        readonly string model, fallbackModel;
        readonly string autoVoiceMain, voiceFallback;
        readonly ModelInfo infoMain, infoFallback;
        string voiceMain;
        bool fallbackOnly;      // main model failed permanently for this utterance → go straight to the fallback

        public override string Id => "openrouter";
        public override bool IsPaid => true;
        public string Model => model;
        public string Voice => voiceMain;

        OpenRouterTts(string key, bool zdr, string model, string fallback, string voiceMain, string autoVoiceMain, string voiceFallback, ModelInfo infoMain, ModelInfo infoFallback)
        {
            this.key = key; this.zdr = zdr; this.model = model; this.fallbackModel = fallback;
            this.voiceMain = voiceMain; this.autoVoiceMain = autoVoiceMain; this.voiceFallback = voiceFallback;
            this.infoMain = infoMain; this.infoFallback = infoFallback;
        }

        // Model choice from the settings (any thread): the configured model, else the configured fallback, else the
        // verified default. The fallback is the configured one, or the verified default as a safety net.
        public static string EffectiveModel(RimlingSettings s, out string fallback)
        {
            string main = !string.IsNullOrWhiteSpace(s?.orTtsModel) ? s.orTtsModel.Trim()
                : !string.IsNullOrWhiteSpace(s?.orTtsFallback) ? s.orTtsFallback.Trim() : DefaultModel;
            fallback = null;
            if (!string.IsNullOrWhiteSpace(s?.orTtsModel) && !string.IsNullOrWhiteSpace(s.orTtsFallback) && s.orTtsFallback.Trim() != main)
                fallback = s.orTtsFallback.Trim();
            else if (main != DefaultModel)
                fallback = DefaultModel;   // safety net: the verified default model
            return main;
        }

        // MAIN THREAD: snapshot settings + catalog (voices, prices) for one utterance.
        public static OpenRouterTts FromSettings(RimlingSettings s, string iso)
        {
            string main = EffectiveModel(s, out var fb);

            ModelInfo im = null, ifb = null;
            try { im = RimlingServices.Catalog?.Find(main); if (fb != null) ifb = RimlingServices.Catalog?.Find(fb); } catch { }

            string vMain = ChooseVoice(main, im, s.orTtsVoice, iso, trustUnknown: true);
            string vAuto = OpenRouterAudio.PickVoice(main, im?.Voices, iso);
            // The configured voice belongs to the main model; reuse it for the fallback only if the catalog confirms it.
            string vFb = fb == null ? null : ChooseVoice(fb, ifb, s.orTtsVoice, iso, trustUnknown: false);
            var e = new OpenRouterTts(s.openRouterKey, s.privacyZdr, main, fb, vMain, vAuto, vFb, im, ifb);
            e.DisplayName = "Rimling.Voice.Engine.OpenRouter".Translate().Formatted(OpenRouterAudio.ModelLabel(main, im));
            return e;
        }

        public override string LogName =>
            "OpenRouter TTS " + model + " (voice " + (string.IsNullOrEmpty(voiceMain) ? "auto" : voiceMain)
            + (fallbackModel != null ? ", fallback " + fallbackModel : "") + (zdr ? ", privacy mode" : "") + ")";

        static string ChooseVoice(string model, ModelInfo info, string configured, string iso, bool trustUnknown)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                configured = configured.Trim();
                bool listKnown = info != null && info.Voices != null && info.Voices.Count > 0;
                // Use the configured voice when the catalog lists it, or (main model only) when the catalog doesn't know.
                if (listKnown ? info.Voices.Contains(configured) : trustUnknown) return configured;
                if (listKnown) VoiceLog.Debug("configured voice '" + configured + "' not offered by " + model + "; choosing automatically");
            }
            return OpenRouterAudio.PickVoice(model, info?.Voices, iso);
        }

        public override bool IsReady(out string whyNot)
        {
            if (string.IsNullOrWhiteSpace(key)) { whyNot = "Rimling.Voice.Tts.NoKey".Translate(); return false; }
            whyNot = null; return true;
        }

        public override TtsAudio Synthesize(string text, string voice, string languageCode)
        {
            ClearError();
            if (string.IsNullOrWhiteSpace(key)) return Fail(VoiceErrorKind.NotConfigured, "no OpenRouter key");
            if (string.IsNullOrWhiteSpace(text)) return Fail(VoiceErrorKind.NoAudio, "empty text");
            if (!fallbackOnly)
            {
                var a = TryModel(model, string.IsNullOrEmpty(voice) ? voiceMain : voice, infoMain, text);
                if (a != null || Cancel.IsCancellationRequested) return a;
                if (LastErrorKind == VoiceErrorKind.BadVoice && string.IsNullOrEmpty(voice) && !string.IsNullOrEmpty(autoVoiceMain) && autoVoiceMain != voiceMain)
                {
                    VoiceLog.Warn("tts-or-badvoice", "voice '" + voiceMain + "' was rejected by " + model + ", using '" + autoVoiceMain + "' instead");
                    voiceMain = autoVoiceMain;
                    a = TryModel(model, voiceMain, infoMain, text);
                    if (a != null || Cancel.IsCancellationRequested) return a;
                }
                if (fallbackModel == null || !VoiceErrors.WorthFallback(LastErrorKind)) return null;
                if (IsPermanent(LastErrorKind)) fallbackOnly = true;
                VoiceLog.Warn("tts-or-fallback", "TTS with " + model + " failed (" + LastErrorKind + ": " + LastErrorDetail + "), retrying with " + fallbackModel);
            }
            if (fallbackModel == null) return null;
            return TryModel(fallbackModel, voiceFallback, infoFallback, text);
        }

        static bool IsPermanent(VoiceErrorKind k) =>
            k == VoiceErrorKind.BadModel || k == VoiceErrorKind.BadVoice || k == VoiceErrorKind.Privacy || k == VoiceErrorKind.Unsupported;

        TtsAudio TryModel(string m, string v, ModelInfo info, string text)
        {
            var body = JsonValue.NewObject()
                .Set("model", m)
                .Set("input", text)
                .Set("response_format", "pcm");
            if (!string.IsNullOrEmpty(v)) body.Set("voice", v);
            if (zdr) body.Set("provider", JsonValue.NewObject().Set("zdr", true));

            var r = Http.PostJson(OpenRouterAudio.BaseUrl + "/audio/speech", body.ToJson(), OpenRouterAudio.Headers(key, true), TimeoutMs, binary: true, cancel: Cancel);
            if (!r.Ok)
            {
                var kind = VoiceErrors.Classify(r, out var detail);
                return Fail(kind, m + ": " + detail);
            }
            var audio = OpenRouterAudio.DecodeSpeech(r, out var dk, out var derr);
            if (audio == null) return Fail(dk == VoiceErrorKind.None ? VoiceErrorKind.NoAudio : dk, m + ": " + derr);
            audio.CostUsd = OpenRouterAudio.EstimateTtsCost(info, m, text.Length, OpenRouterAudio.Seconds(audio));
            VoiceLog.Debug("tts " + m + " voice=" + (v ?? "-") + " chars=" + text.Length + " " + (int)r.LatencyMs + " ms, ~$" + audio.CostUsd.ToString("0.#####"));
            return audio;
        }
    }
}
