using System;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Speech-to-text via OpenRouter POST /api/v1/audio/transcriptions, JSON variant:
    // {"model","input_audio":{"data":<base64 wav>,"format":"wav"},"language"[,"provider":{"zdr":true}]}
    // → {"text":…, "usage":{"seconds":…, "cost":…}}. Verified live 24.09.2026 (with and without zdr).
    // We use JSON instead of multipart because (a) only a JSON body can carry the provider/ZDR routing object and
    // (b) System.Net.Http's multipart format is rejected by OpenRouter (see VoiceHttp).
    public sealed class OpenRouterStt : SttEngineBase
    {
        public const string DefaultModel = "qwen/qwen3-asr-1.7b";
        const int TimeoutMs = 60000;

        readonly string key;
        readonly bool zdr;
        readonly string model, fallbackModel;
        readonly ModelInfo infoMain, infoFallback;

        public override string Id => "openrouter";
        public override bool IsPaid => true;

        OpenRouterStt(string key, bool zdr, string model, string fallback, ModelInfo im, ModelInfo ifb)
        {
            this.key = key; this.zdr = zdr; this.model = model; this.fallbackModel = fallback; infoMain = im; infoFallback = ifb;
        }

        // Model choice from the settings (any thread), same rules as OpenRouterTts.EffectiveModel.
        public static string EffectiveModel(RimlingSettings s, out string fallback)
        {
            string main = !string.IsNullOrWhiteSpace(s?.orSttModel) ? s.orSttModel.Trim()
                : !string.IsNullOrWhiteSpace(s?.orSttFallback) ? s.orSttFallback.Trim() : DefaultModel;
            fallback = null;
            if (!string.IsNullOrWhiteSpace(s?.orSttModel) && !string.IsNullOrWhiteSpace(s.orSttFallback) && s.orSttFallback.Trim() != main)
                fallback = s.orSttFallback.Trim();
            else if (main != DefaultModel)
                fallback = DefaultModel;
            return main;
        }

        // MAIN THREAD
        public static OpenRouterStt FromSettings(RimlingSettings s)
        {
            string main = EffectiveModel(s, out var fb);
            ModelInfo im = null, ifb = null;
            try { im = RimlingServices.Catalog?.Find(main); if (fb != null) ifb = RimlingServices.Catalog?.Find(fb); } catch { }
            var e = new OpenRouterStt(s.openRouterKey, s.privacyZdr, main, fb, im, ifb);
            e.DisplayName = "Rimling.Voice.Engine.OpenRouterStt".Translate().Formatted(OpenRouterAudio.ModelLabel(main, im));
            return e;
        }

        public override string LogName =>
            "OpenRouter speech recognition " + model + (fallbackModel != null ? " (fallback " + fallbackModel + ")" : "") + (zdr ? " [privacy mode]" : "");

        public override bool IsReady(out string whyNot)
        {
            if (string.IsNullOrWhiteSpace(key)) { whyNot = "Rimling.Voice.Tts.NoKey".Translate(); return false; }
            whyNot = null; return true;
        }

        public override SttResult Transcribe(byte[] wav16kMono, string languageCode)
        {
            LastErrorKind = VoiceErrorKind.None; LastErrorDetail = null;
            if (string.IsNullOrWhiteSpace(key)) return Fail(VoiceErrorKind.NotConfigured, "no OpenRouter key");
            if (wav16kMono == null || wav16kMono.Length < 64) return Fail(VoiceErrorKind.NoAudio, "no audio");
            var res = TryModel(model, infoMain, wav16kMono, languageCode);
            if (res.Ok || fallbackModel == null || Cancel.IsCancellationRequested || !VoiceErrors.WorthFallback(LastErrorKind)) return res;
            VoiceLog.Warn("stt-or-fallback", "STT with " + model + " failed (" + LastErrorKind + ": " + LastErrorDetail + "), retrying once with " + fallbackModel);
            return TryModel(fallbackModel, infoFallback, wav16kMono, languageCode);
        }

        SttResult TryModel(string m, ModelInfo info, byte[] wav, string lang)
        {
            var body = JsonValue.NewObject()
                .Set("model", m)
                .Set("input_audio", JsonValue.NewObject().Set("data", Convert.ToBase64String(wav)).Set("format", "wav"));
            if (!string.IsNullOrEmpty(lang)) body.Set("language", lang);
            if (zdr) body.Set("provider", JsonValue.NewObject().Set("zdr", true));
            var r = Http.PostJson(OpenRouterAudio.BaseUrl + "/audio/transcriptions", body.ToJson(), OpenRouterAudio.Headers(key, true), TimeoutMs, cancel: Cancel);
            if (!r.Ok)
            {
                var kind = VoiceErrors.Classify(r, out var detail);
                return Fail(kind, m + ": " + detail);
            }
            var j = JsonValue.ParseOrNull(r.Body);
            if (j == null || !j.IsObject) return Fail(VoiceErrorKind.Provider, m + ": unreadable answer");
            if (j.Has("error")) return Fail(VoiceErrorKind.Provider, m + ": " + VoiceErrors.ExtractMessage(r.Body));
            string text = j.GetString("text", "") ?? "";
            var usage = j["usage"];
            double seconds = usage != null ? usage.GetDouble("seconds", 0) : 0;
            if (seconds <= 0) seconds = Math.Max(0, (wav.Length - 44) / 32000.0);
            double cost = usage != null && usage.Has("cost") ? usage.GetDouble("cost", 0) : OpenRouterAudio.EstimateSttCost(info, seconds);
            VoiceLog.Debug("stt " + m + " " + (int)r.LatencyMs + " ms, " + seconds.ToString("0.0") + " s audio, $" + cost.ToString("0.#######"));
            return new SttResult { Ok = true, Text = text.Trim(), CostUsd = cost };
        }
    }
}
