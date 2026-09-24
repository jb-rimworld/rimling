using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Rimling.Core;

namespace Rimling.Voice
{
    // Shared bits for OpenRouter / OpenAI-compatible audio endpoints: headers, URLs, PCM response decoding,
    // voice selection per language, cost estimation. Worker-safe unless noted.
    public static class OpenRouterAudio
    {
        public const string BaseUrl = "https://openrouter.ai/api/v1";
        public const string Referer = "https://github.com/juliusberger00/rimling";
        public const string Title = "Rimling";

        static readonly Regex rateRx = new Regex(@"rate\s*=\s*(\d+)", RegexOptions.IgnoreCase);
        static readonly Regex channelsRx = new Regex(@"channels\s*=\s*(\d+)", RegexOptions.IgnoreCase);

        public static Dictionary<string, string> Headers(string apiKey, bool openRouter)
        {
            var h = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(apiKey)) h["Authorization"] = "Bearer " + apiKey.Trim();
            if (openRouter)
            {
                h["HTTP-Referer"] = Referer;
                h["X-Title"] = Title;
            }
            return h;
        }

        // Accepts "http://host:port/v1", "host:port/v1/", or the full ".../audio/speech" URL.
        public static string Endpoint(string baseUrl, string path)
        {
            string b = (baseUrl ?? "").Trim().TrimEnd('/');
            if (b.Length == 0) return null;
            if (!b.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !b.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                b = (b.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || b.StartsWith("127.") ? "http://" : "https://") + b;
            if (b.EndsWith("/" + path, StringComparison.OrdinalIgnoreCase)) return b;
            return b + "/" + path;
        }

        // Host part of a server address for logs ("http://127.0.0.1:8880/v1" → "127.0.0.1:8880"); never the path,
        // query or user info, which could carry a token.
        public static string HostOf(string url)
        {
            try
            {
                if (Uri.TryCreate(url ?? "", UriKind.Absolute, out var u)) return u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port;
            }
            catch { }
            return "(address)";
        }

        // Decodes a TTS response body: WAV (RIFF) or raw 16-bit LE PCM (rate/channels from Content-Type,
        // default 24 kHz mono = OpenRouter/OpenAI "pcm"). Returns null + error for MP3/Opus/JSON.
        public static TtsAudio DecodeSpeech(HttpResult r, out VoiceErrorKind kind, out string error)
        {
            kind = VoiceErrorKind.None; error = null;
            var bytes = r?.Bytes;
            string ct = null;
            if (r != null) r.Headers.TryGetValue("Content-Type", out ct);
            if (string.IsNullOrEmpty(ct)) ct = r?.ContentType ?? "";
            if (bytes == null || bytes.Length < 4)
            {
                kind = VoiceErrorKind.NoAudio;
                error = string.IsNullOrEmpty(r?.Body) ? "empty response" : VoiceErrors.ExtractMessage(r.Body);
                return null;
            }
            if (AudioUtil.LooksLikeWav(bytes))
            {
                if (AudioUtil.TryDecodeWav(bytes, out var s, out int rate, out int ch, out var err))
                    return new TtsAudio { Samples = s, SampleRate = rate, Channels = ch };
                kind = VoiceErrorKind.Unsupported; error = "WAV: " + err;
                return null;
            }
            string low = ct.ToLowerInvariant();
            // Frame-sync sniffing only when the server sent no content type (raw PCM can start with 0xFF 0xFF too).
            bool id3 = bytes[0] == 'I' && bytes[1] == 'D' && bytes[2] == '3';
            bool oggMagic = bytes[0] == 'O' && bytes[1] == 'g' && bytes[2] == 'g' && bytes[3] == 'S';
            bool frameSync = low.Length == 0 && bytes[0] == 0xFF && (bytes[1] & 0xE6) == 0xE2 && (bytes[2] >> 4) != 0xF && (bytes[2] >> 4) != 0;
            if (low.Contains("mpeg") || low.Contains("mp3") || low.Contains("ogg") || low.Contains("opus") || low.Contains("aac") || low.Contains("flac")
                || id3 || oggMagic || frameSync)
            {
                kind = VoiceErrorKind.Unsupported; error = "compressed audio (" + (ct.Length > 0 ? ct : "mp3") + ") – use pcm or wav";
                return null;
            }
            int sampleRate = 24000, channels = 1;
            var m = rateRx.Match(ct); if (m.Success && int.TryParse(m.Groups[1].Value, out int rr) && rr >= 4000 && rr <= 192000) sampleRate = rr;
            m = channelsRx.Match(ct); if (m.Success && int.TryParse(m.Groups[1].Value, out int cc) && cc >= 1 && cc <= 8) channels = cc;
            var samples = AudioUtil.Pcm16ToFloat(bytes, 0, bytes.Length - (bytes.Length & 1));
            int whole = samples.Length - samples.Length % channels;
            if (whole != samples.Length) Array.Resize(ref samples, whole);
            if (samples.Length == 0) { kind = VoiceErrorKind.NoAudio; error = "no samples"; return null; }
            return new TtsAudio { Samples = samples, SampleRate = sampleRate, Channels = channels };
        }

        public static double Seconds(TtsAudio a) => a == null || a.SampleRate <= 0 ? 0 : a.Samples.Length / (double)Math.Max(1, a.Channels) / a.SampleRate;

        // Known-good voices per model family and language (used when the catalog has no voice list yet).
        static readonly Dictionary<string, string> preferred = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "aura-2|de", "aura-2-aurelia-de" }, { "aura-2|en", "aura-2-thalia-en" }, { "aura-2|fr", "aura-2-agathe-fr" },
            { "aura-2|es", "aura-2-agustina-es" }, { "aura-2|it", "aura-2-livia-it" }, { "aura-2|nl", "aura-2-rhea-nl" },
            { "aura-2|ja", "aura-2-ama-ja" },
            { "mai-voice|de", "de-DE-Klaus:MAI-Voice-2" }, { "mai-voice|en", "en-US-Harper:MAI-Voice-2" },
            { "mai-voice|fr", "fr-FR-Soleil:MAI-Voice-2" }, { "mai-voice|es", "es-MX-Valeria:MAI-Voice-2" },
        };

        // Chooses a voice id for model + language. voices = catalog list (may be null/empty).
        // Returns "" when the model needs no/unknown voice (the request then omits the field).
        public static string PickVoice(string model, IList<string> voices, string iso)
        {
            string m = (model ?? "").ToLowerInvariant();
            iso = string.IsNullOrEmpty(iso) ? "en" : iso.ToLowerInvariant();
            string family = m.Contains("aura-2") ? "aura-2" : m.Contains("mai-voice") ? "mai-voice" : null;
            bool gemini = m.Contains("gemini");
            bool haveList = voices != null && voices.Count > 0;

            if (family != null && preferred.TryGetValue(family + "|" + iso, out var pref) && (!haveList || voices.Contains(pref))) return pref;
            if (haveList)
            {
                string langName = LanguageCodes.EnglishName(iso);
                string best = null;
                int bestScore = int.MinValue;
                foreach (var v in voices)
                {
                    if (string.IsNullOrEmpty(v)) continue;
                    string lv = v.ToLowerInvariant();
                    if (!(lv.EndsWith("-" + iso) || lv.StartsWith(iso + "-") || lv.StartsWith(iso + "_") || lv.Contains("-" + iso + "-")
                        || v.StartsWith(langName + "_", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    int score = MoodScore(lv);
                    if (score > bestScore) { bestScore = score; best = v; }
                }
                if (best != null) return best;
                if (gemini && voices.Contains("Kore")) return "Kore";
                if (iso != "en")
                {
                    // no voice for this language: an English one still reads the text (often with an accent)
                    string en = PickVoice(model, voices, "en");
                    if (!string.IsNullOrEmpty(en)) return en;
                }
                return voices[0];
            }
            if (gemini) return "Kore";
            if (family == "aura-2") return "aura-2-thalia-en";
            return "";
        }

        // Some providers encode a speaking style in the voice id ("fr_marie_sad"); a companion should sound friendly.
        static int MoodScore(string lv)
        {
            if (lv.Contains("cheerful")) return 3;
            if (lv.Contains("happy") || lv.Contains("upbeat") || lv.Contains("radiant")) return 2;
            if (lv.Contains("neutral")) return 1;
            string[] avoid = { "sad", "angry", "frustrat", "sarcas", "jealous", "shame", "confus", "whisper", "upset" };
            foreach (var a in avoid) if (lv.Contains(a)) return -1;
            return 0;
        }

        // Estimated USD for one TTS request. Uses the catalog's normalized cost (per 300-char reply) when
        // present, else raw per-token prices (≈4 chars per prompt token, ≈32 audio tokens per second).
        // Without catalog data (e.g. thinking runs via a CLI and the model list was never loaded) the verified
        // price of the default Gemini TTS model is used for that model, so the spending caps still see the cost.
        public static double EstimateTtsCost(ModelInfo info, string modelId, int chars, double seconds)
        {
            if (info == null)
            {
                if (string.Equals((modelId ?? "").Trim(), OpenRouterTts.DefaultModel, StringComparison.OrdinalIgnoreCase))
                    return DefaultTtsPriceIn * Math.Max(1, chars / 4.0) + DefaultTtsPriceOut * seconds * 32.0;
                return 0;
            }
            if (info.IsFree) return 0;
            if (info.CostPerUse > 0) return info.CostPerUse * chars / 300.0;
            double c = 0;
            if (info.UnitPriceIn > 0) c += info.UnitPriceIn * Math.Max(1, chars / 4.0);
            if (info.UnitPriceOut > 0) c += info.UnitPriceOut * seconds * 32.0;
            return c;
        }

        // Live pricing of google/gemini-3.8-flash-lite-tts on 24.09.2026 (USD per token; research/openrouter-audio-billing.md).
        const double DefaultTtsPriceIn = 0.0000005, DefaultTtsPriceOut = 0.000006;

        // Short, human model name for labels: the catalog name without the "Author: " prefix
        // ("Google: Gemini 3.8 Flash Lite TTS" → "Gemini 3.8 Flash Lite TTS"), else a tidied slug
        // ("google/gemini-3.8-flash-lite-tts" → "Gemini 3.8 Flash Lite TTS"). Safe on any thread.
        public static string ModelLabel(string modelId, ModelInfo info)
        {
            string name = info?.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                name = name.Trim();
                int c = name.IndexOf(": ", StringComparison.Ordinal);
                if (c > 0 && c < name.Length - 2) name = name.Substring(c + 2);
                return name;
            }
            string id = (modelId ?? "").Trim();
            if (id.Length == 0) return "?";
            int slash = id.IndexOf('/');
            if (slash >= 0) id = id.Substring(slash + 1);
            int colon = id.IndexOf(':');
            if (colon > 0) id = id.Substring(0, colon);
            var parts = id.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                string low = p.ToLowerInvariant();
                if (low == "tts" || low == "stt" || low == "asr" || low == "hd" || low == "ai" || low == "mai" || low == "gpt" || low == "csm")
                    parts[i] = p.ToUpperInvariant();
                else if (char.IsLetter(p[0]))
                    parts[i] = char.ToUpperInvariant(p[0]) + p.Substring(1);
            }
            return parts.Length == 0 ? id : string.Join(" ", parts);
        }

        // Estimated USD for one STT request when the provider did not report usage.cost.
        public static double EstimateSttCost(ModelInfo info, double seconds)
        {
            if (info == null || info.IsFree) return 0;
            if (info.CostPerUse > 0) return info.CostPerUse * seconds / 8.0;
            return 0;
        }
    }
}
