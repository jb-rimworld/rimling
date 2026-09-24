using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Any OpenAI-compatible speech server (OpenAI, a local Kokoro/Piper/openedai-speech server, …):
    // POST {base}/audio/speech {model, input, voice, response_format:"pcm"}. A RIFF answer is parsed as WAV,
    // anything else as raw 16-bit PCM (24 kHz mono unless the Content-Type says otherwise). If the server
    // rejects "pcm" we retry once with "wav".
    public sealed class CustomTts : TtsEngineBase
    {
        const int TimeoutMs = 60000;
        readonly string url, key, model, voice;

        public override string Id => "custom";

        CustomTts(string url, string key, string model, string voice) { this.url = url; this.key = key; this.model = model; this.voice = voice; }

        // MAIN THREAD
        public static CustomTts FromSettings(RimlingSettings s)
        {
            var e = new CustomTts(
                OpenRouterAudio.Endpoint(s.customTtsBaseUrl, "audio/speech"),
                (s.customTtsKey ?? "").Trim(),
                string.IsNullOrWhiteSpace(s.customTtsModel) ? "tts-1" : s.customTtsModel.Trim(),
                string.IsNullOrWhiteSpace(s.customTtsVoice) ? "alloy" : s.customTtsVoice.Trim());
            e.DisplayName = "Rimling.Voice.Engine.Custom".Translate();
            return e;
        }

        public override string LogName => "own voice server " + OpenRouterAudio.HostOf(url) + " (model " + model + ", voice " + voice + ")";

        public override bool IsReady(out string whyNot)
        {
            if (string.IsNullOrEmpty(url)) { whyNot = "Rimling.Voice.Tts.NoCustom".Translate(); return false; }
            whyNot = null; return true;
        }

        public override TtsAudio Synthesize(string text, string voiceOverride, string languageCode)
        {
            ClearError();
            if (string.IsNullOrEmpty(url)) return Fail(VoiceErrorKind.NotConfigured, "no server address");
            if (string.IsNullOrWhiteSpace(text)) return Fail(VoiceErrorKind.NoAudio, "empty text");
            string v = string.IsNullOrEmpty(voiceOverride) ? voice : voiceOverride;
            var a = Request(text, v, "pcm");
            if (a != null || Cancel.IsCancellationRequested) return a;
            if (LastErrorKind == VoiceErrorKind.Unsupported || LastErrorKind == VoiceErrorKind.Provider)
            {
                VoiceLog.Debug("custom TTS: 'pcm' failed (" + LastErrorDetail + "), retrying with 'wav'");
                return Request(text, v, "wav");
            }
            return null;
        }

        TtsAudio Request(string text, string v, string format)
        {
            var body = JsonValue.NewObject()
                .Set("model", model)
                .Set("input", text)
                .Set("voice", v)
                .Set("response_format", format);
            var r = Http.PostJson(url, body.ToJson(), OpenRouterAudio.Headers(key, false), TimeoutMs, binary: true, cancel: Cancel);
            if (!r.Ok)
            {
                var kind = VoiceErrors.Classify(r, out var detail);
                if (r.Status == 400 || r.Status == 422) kind = kind == VoiceErrorKind.BadVoice ? kind : VoiceErrorKind.Unsupported;
                return Fail(kind, detail);
            }
            var audio = OpenRouterAudio.DecodeSpeech(r, out var dk, out var derr);
            if (audio == null) return Fail(dk == VoiceErrorKind.None ? VoiceErrorKind.NoAudio : dk, derr);
            audio.CostUsd = 0;   // unknown pricing (often a local server); not counted against the caps
            return audio;
        }
    }
}
