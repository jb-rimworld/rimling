using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Rimling.Core;

namespace Rimling.Llm
{
    // Live mini-tests of catalog candidates (WORKER THREAD). Each kind has its own small budget, checked
    // against a worst-case estimate before every call, so the whole run stays well under $0.01.
    public sealed class ModelProber
    {
        const int ProbeTimeoutMs = 30000;
        const double BudgetText = 0.004, BudgetTts = 0.0015, BudgetStt = 0.001;   // worst case $0.0065 in total
        const int TextMaxTokens = 400, TextMinTokens = 120;

        readonly string key;
        readonly bool zdr;
        readonly bool german;
        double spentText, spentTts, spentStt;

        public int Tested, Passed;
        public bool StoppedByCap;
        public double Spent => spentText + spentTts + spentStt;

        public ModelProber(string key, bool zdr, bool german)
        {
            this.key = key;
            this.zdr = zdr;
            this.german = german;
        }

        public void Run(List<ModelInfo> text, List<ModelInfo> tts, List<ModelInfo> stt, Action<int, int> progress)
        {
            int total = text.Count + tts.Count + stt.Count, i = 0;
            foreach (var m in text) { progress?.Invoke(++i, total); if (!Allowed()) return; ProbeText(m); }
            ModelInfo speaker = null;
            foreach (var m in tts) { progress?.Invoke(++i, total); if (!Allowed()) return; if (ProbeTts(m) && speaker == null) speaker = m; }
            if (stt.Count == 0) return;
            if (!Allowed()) return;
            byte[] wav = speaker != null ? MakeSample(speaker) : null;
            if (wav == null) { RLog.Debug("probe: no working voice model, listening models stay untested"); return; }
            foreach (var m in stt) { progress?.Invoke(++i, total); if (!Allowed()) return; ProbeStt(m, wav, SampleSeconds(wav)); }
        }

        bool Allowed()
        {
            var svc = LlmService.Instance;
            if (svc == null || svc.CheckBudget("probe", out _)) return true;
            StoppedByCap = true;
            return false;
        }

        void Record(double usd, ref double bucket)
        {
            if (usd <= 0) return;
            bucket += usd;
            LlmService.Instance?.RecordSpend(usd, "probe");
        }

        static void Result(ModelInfo m, bool? pass, double latencyMs)
        {
            if (pass == null) return;                  // inconclusive: keep what we knew
            m.ProbePassed = pass;
            m.ProbeLatencyMs = pass == true ? latencyMs : (double?)null;
        }

        // ---------- text: one tiny tool-call request ----------
        void ProbeText(ModelInfo m)
        {
            // As many output tokens as the remaining test budget allows (thinking models need room).
            double left = BudgetText - spentText - 250 * m.UnitPriceIn;
            int maxTokens = m.UnitPriceOut > 0 ? (int)Math.Min(TextMaxTokens, left / m.UnitPriceOut) : TextMaxTokens;
            if (left <= 0 || maxTokens < TextMinTokens) { RLog.Debug("probe: skipping " + m.Id + " (too expensive for the test budget)"); return; }
            var ping = JsonValue.NewObject().Set("type", "function").Set("function", JsonValue.NewObject()
                .Set("name", "ping")
                .Set("description", "Confirms that you are online. Always call this.")
                .Set("parameters", JsonValue.Parse("{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}}}")));
            var tools = JsonValue.NewArray(); tools.Add(ping);
            var msgs = JsonValue.NewArray();
            msgs.Add(JsonValue.NewObject().Set("role", "system").Set("content", "You are a connectivity check. Answer only by calling the ping tool."));
            msgs.Add(JsonValue.NewObject().Set("role", "user").Set("content", "Call the ping tool now."));
            var body = JsonValue.NewObject().Set("model", m.Id).Set("messages", msgs).Set("tools", tools).Set("tool_choice", "auto")
                .Set("temperature", 0).Set("max_tokens", maxTokens).Set("stream", false);
            body["usage"] = JsonValue.NewObject().Set("include", true);
            if (zdr) body["provider"] = JsonValue.NewObject().Set("zdr", true);
            string effort = ModelCatalog.PickEffort(m.Id, "none");
            if (effort != null) body["reasoning"] = JsonValue.NewObject().Set("effort", effort);

            var http = Http.PostJson(OpenRouterApi.ChatUrl, body.ToJson(), OpenRouterApi.Headers(key), ProbeTimeoutMs);
            var p = ChatWire.Parse(http, true);
            var r = p.Response;
            double cost = p.HasCost ? r.CostUsd : (r.InputTokens * m.UnitPriceIn + r.OutputTokens * m.UnitPriceOut);
            if (r.Ok || p.HasCost) Record(cost, ref spentText);
            Tested++;
            bool? pass;
            if (r.Ok) pass = r.ToolCalls.Count > 0;                                        // answered without the tool → fail
            else if (http.Error != null) pass = http.Error.StartsWith("timeout", StringComparison.Ordinal) ? false : (bool?)null;
            else if (p.FinishReason == "length") pass = null;                              // cut off while thinking
            else if (p.Status == 400 || p.Status == 404 || p.Status == 422) pass = false;  // unusable (tools/model/privacy)
            else if (p.Status == 200) pass = false;                                        // empty answer
            else pass = null;                                                              // 401/402/429/5xx: not the model's fault
            if (pass == true) Passed++;
            Result(m, pass, http.LatencyMs);
            RLog.Debug("probe text " + m.Id + ": " + (pass == null ? "inconclusive" : pass.Value ? "ok" : "failed") + " " + (int)http.LatencyMs + " ms" + (r.Ok ? "" : " (" + r.Error + ")"));
        }

        // ---------- TTS: synthesize "Hi" as pcm ----------
        bool ProbeTts(ModelInfo m)
        {
            double worst = m.UnitPriceOut > 0 ? 20 * m.UnitPriceIn + 80 * m.UnitPriceOut : 4 * m.UnitPriceIn;   // "Hi" is < 1 s of audio
            if (spentTts + worst > BudgetTts) { RLog.Debug("probe: skipping " + m.Id + " (too expensive for the test budget)"); return false; }
            var http = Speak(m, "Hi", PickVoice(m.Voices, "en"));
            Tested++;
            bool? pass;
            if (http.Ok) pass = http.Bytes != null && http.Bytes.Length > 1000;
            else if (http.Error != null) pass = http.Error.StartsWith("timeout", StringComparison.Ordinal) ? false : (bool?)null;
            else pass = http.Status == 400 || http.Status == 404 || http.Status == 422 ? false : (bool?)null;
            if (http.Ok) Record(GenerationCost(http) ?? SpeechCost(m, 2, http), ref spentTts);
            if (pass == true) Passed++;
            Result(m, pass, http.LatencyMs);
            RLog.Debug("probe voice " + m.Id + ": " + (pass == null ? "inconclusive" : pass.Value ? "ok" : "failed") + " " + (int)http.LatencyMs + " ms" + (http.Ok ? "" : " (" + http.Describe() + ")"));
            return pass == true;
        }

        HttpResult Speak(ModelInfo m, string text, string voice)
        {
            var body = JsonValue.NewObject().Set("model", m.Id).Set("input", text).Set("response_format", "pcm");
            if (!string.IsNullOrEmpty(voice)) body.Set("voice", voice);
            return Http.PostJson(OpenRouterApi.SpeechUrl, body.ToJson(), OpenRouterApi.Headers(key), ProbeTimeoutMs, true);
        }

        // Exact billed cost of an audio call. The audio endpoints return no cost in their body, only an
        // x-generation-id header; its record (GET /generation?id=…, free) can take a moment to appear,
        // so a 404 is retried briefly. Null when it cannot be read — callers then fall back to an estimate.
        double? GenerationCost(HttpResult http)
        {
            if (http?.Headers == null || !http.Headers.TryGetValue("x-generation-id", out var id) || string.IsNullOrWhiteSpace(id)) return null;
            id = id.Split(',')[0].Trim();
            if (id.Length == 0) return null;
            string url = OpenRouterApi.GenerationUrl + "?id=" + Uri.EscapeDataString(id);
            foreach (int waitMs in new[] { 300, 1000, 2500 })
            {
                Thread.Sleep(waitMs);
                var r = Http.Get(url, OpenRouterApi.Headers(key), 10000);
                if (r.Ok)
                {
                    var data = JsonValue.ParseOrNull(r.Body)?["data"];
                    if (data == null) return null;
                    if (data.Has("total_cost")) return Math.Max(0, data.GetDouble("total_cost"));
                    if (data.Has("usage")) return Math.Max(0, data.GetDouble("usage"));
                    return null;
                }
                if (r.Status != 404) break;   // only "not recorded yet" is worth waiting for
            }
            RLog.Debug("probe: exact cost of " + id + " not available, using an estimate");
            return null;
        }

        // Estimate, used only when the exact cost cannot be looked up.
        static double SpeechCost(ModelInfo m, int chars, HttpResult http)
        {
            if (m.UnitPriceOut <= 0) return chars * m.UnitPriceIn;
            // Token-priced voices: ~32 audio tokens per second of 16-bit pcm.
            double seconds = http.Bytes == null ? 1 : http.Bytes.Length / (2.0 * PcmRate(http));
            return 5 * m.UnitPriceIn + 32 * seconds * m.UnitPriceOut;
        }

        public static string PickVoice(List<string> voices, string lang)
        {
            if (voices == null || voices.Count == 0) return null;
            string suffix = "-" + lang;
            foreach (var v in voices) if (v != null && (v.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || v.IndexOf(suffix + "-", StringComparison.OrdinalIgnoreCase) >= 0)) return v;
            return voices[0];
        }

        static int PcmRate(HttpResult http)
        {
            if (http.Headers != null && http.Headers.TryGetValue("Content-Type", out var ct) && ct != null)
            {
                var mt = Regex.Match(ct, @"rate=(\d+)");
                if (mt.Success && int.TryParse(mt.Groups[1].Value, out int rate) && rate >= 8000 && rate <= 96000) return rate;
            }
            return 24000;
        }

        // ---------- STT: transcribe a spoken "Hallo/Hello Rimling" ----------
        byte[] MakeSample(ModelInfo speaker)
        {
            string phrase = german ? "Hallo Rimling" : "Hello Rimling";
            var http = Speak(speaker, phrase, PickVoice(speaker.Voices, german ? "de" : "en"));
            if (!http.Ok || http.Bytes == null || http.Bytes.Length <= 1000) return null;
            Record(GenerationCost(http) ?? SpeechCost(speaker, phrase.Length, http), ref spentStt);
            return WrapPcm16(http.Bytes, PcmRate(http), 1);
        }

        static double SampleSeconds(byte[] wav) => wav == null || wav.Length <= 44 ? 1 : (wav.Length - 44) / (2.0 * BitConverter.ToInt32(wav, 24));

        void ProbeStt(ModelInfo m, byte[] wav, double seconds)
        {
            double worst = m.UnitPriceIn * Math.Max(1, seconds) * 1.5;
            if (spentStt + worst > BudgetStt) { RLog.Debug("probe: skipping " + m.Id + " (too expensive for the test budget)"); return; }
            // JSON + base64 (documented alternative to multipart; Core's multipart body is rejected by OpenRouter).
            var body = JsonValue.NewObject().Set("model", m.Id).Set("language", german ? "de" : "en")
                .Set("input_audio", JsonValue.NewObject().Set("data", Convert.ToBase64String(wav)).Set("format", "wav"));
            var http = Http.PostJson(OpenRouterApi.TranscriptionUrl, body.ToJson(), OpenRouterApi.Headers(key), ProbeTimeoutMs);
            Tested++;
            bool? pass;
            string text = null;
            if (http.Ok)
            {
                var j = JsonValue.Parse(http.Body);
                text = j?.GetString("text");
                var usage = j?["usage"];
                double cost = usage != null && usage.Has("cost") ? usage.GetDouble("cost") : GenerationCost(http) ?? m.UnitPriceIn * seconds;
                Record(cost, ref spentStt);
                pass = !string.IsNullOrWhiteSpace(text);
            }
            else if (http.Error != null) pass = http.Error.StartsWith("timeout", StringComparison.Ordinal) ? false : (bool?)null;
            else pass = http.Status == 400 || http.Status == 404 || http.Status == 422 ? false : (bool?)null;
            if (pass == true) Passed++;
            Result(m, pass, http.LatencyMs);
            RLog.Debug("probe hearing " + m.Id + ": " + (pass == null ? "inconclusive" : pass.Value ? "ok \"" + LlmText.Trunc(text, 40) + "\"" : "failed") + " " + (int)http.LatencyMs + " ms");
        }

        // 16-bit little-endian PCM → WAV container.
        public static byte[] WrapPcm16(byte[] pcm, int sampleRate, int channels)
        {
            using (var ms = new MemoryStream(44 + pcm.Length))
            using (var w = new BinaryWriter(ms))
            {
                int byteRate = sampleRate * channels * 2;
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + pcm.Length); w.Write(Encoding.ASCII.GetBytes("WAVE"));
                w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)channels);
                w.Write(sampleRate); w.Write(byteRate); w.Write((short)(channels * 2)); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(pcm.Length); w.Write(pcm);
                w.Flush();
                return ms.ToArray();
            }
        }
    }
}
