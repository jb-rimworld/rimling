using System.Collections.Generic;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Any OpenAI-compatible transcription server (OpenAI Whisper, faster-whisper-server, LocalAI, …):
    // multipart POST {base}/audio/transcriptions with file/model/language/response_format=json.
    // Accepts {"text":…} or a plain-text body.
    public sealed class CustomStt : SttEngineBase
    {
        const int TimeoutMs = 90000;
        readonly string url, key, model;

        public override string Id => "custom";

        CustomStt(string url, string key, string model) { this.url = url; this.key = key; this.model = model; }

        // MAIN THREAD
        public static CustomStt FromSettings(RimlingSettings s)
        {
            var e = new CustomStt(
                OpenRouterAudio.Endpoint(s.customSttBaseUrl, "audio/transcriptions"),
                (s.customSttKey ?? "").Trim(),
                string.IsNullOrWhiteSpace(s.customSttModel) ? "whisper-1" : s.customSttModel.Trim());
            e.DisplayName = "Rimling.Voice.Engine.CustomStt".Translate();
            return e;
        }

        public override string LogName => "own speech-recognition server " + OpenRouterAudio.HostOf(url) + " (model " + model + ")";

        public override bool IsReady(out string whyNot)
        {
            if (string.IsNullOrEmpty(url)) { whyNot = "Rimling.Voice.Tts.NoCustom".Translate(); return false; }
            whyNot = null; return true;
        }

        public override SttResult Transcribe(byte[] wav16kMono, string languageCode)
        {
            LastErrorKind = VoiceErrorKind.None; LastErrorDetail = null;
            if (string.IsNullOrEmpty(url)) return Fail(VoiceErrorKind.NotConfigured, "no server address");
            if (wav16kMono == null || wav16kMono.Length < 64) return Fail(VoiceErrorKind.NoAudio, "no audio");
            var fields = new Dictionary<string, string> { { "model", model }, { "response_format", "json" } };
            if (!string.IsNullOrEmpty(languageCode)) fields["language"] = languageCode;
            var r = VoiceHttp.PostMultipart(url, wav16kMono, "speech.wav", "audio/wav", fields, OpenRouterAudio.Headers(key, false), TimeoutMs, Cancel);
            if (!r.Ok)
            {
                var kind = VoiceErrors.Classify(r, out var detail);
                return Fail(kind, detail);
            }
            string body = (r.Body ?? "").Trim();
            string text;
            var j = body.StartsWith("{") ? JsonValue.ParseOrNull(body) : null;
            if (j != null && j.IsObject)
            {
                if (j.Has("error") && !j.Has("text")) return Fail(VoiceErrorKind.Provider, VoiceErrors.ExtractMessage(body));
                text = j.GetString("text", "") ?? "";
            }
            else text = body;
            return new SttResult { Ok = true, Text = text.Trim(), CostUsd = 0 };
        }
    }
}
