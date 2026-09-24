using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    public enum CompatFlavor { OpenRouter, Custom }

    // Chat backend for any OpenAI-compatible /chat/completions endpoint.
    // OpenRouter: attribution headers, usage accounting, server-side model fallback ("models") plus a
    // manual retry with the backup model, optional zero-data-retention routing and low reasoning effort.
    // Custom: plain OpenAI-compatible request; adapts once to common parameter quirks.
    public sealed class OpenAiCompatBackend : ILlmBackend
    {
        public const int TimeoutMs = 90000;

        sealed class Quirks { public bool MaxCompletionTokens, NoTemperature, NoToolChoice; }

        readonly CompatFlavor flavor;
        readonly object gate = new object();
        // reasoning_details must be sent back with the assistant tool-call message for some reasoning
        // models (e.g. Anthropic). Keyed by the first tool-call id; only replayed to the same model.
        readonly Dictionary<string, KeyValuePair<string, JsonValue>> replay = new Dictionary<string, KeyValuePair<string, JsonValue>>();
        readonly Queue<string> replayOrder = new Queue<string>();
        readonly Dictionary<string, Quirks> quirks = new Dictionary<string, Quirks>();
        DateTime lastWarn = DateTime.MinValue;
        DateTime lastCatalogKick = DateTime.MinValue;

        public OpenAiCompatBackend(CompatFlavor flavor) { this.flavor = flavor; }

        bool IsOpenRouter => flavor == CompatFlavor.OpenRouter;
        public string Id => IsOpenRouter ? "openrouter" : "custom";
        public string DisplayName => LlmText.Get(IsOpenRouter ? "Rimling.Llm.Backend.OpenRouter" : "Rimling.Llm.Backend.Custom");
        public bool DrivesToolsItself => false;

        public void Reset() { lock (gate) { replay.Clear(); replayOrder.Clear(); } }
        public void Shutdown() => Reset();

        // ---------- readiness ----------
        public bool IsReady(out string whyNot)
        {
            whyNot = null;
            var s = RimlingMod.Settings;
            if (s == null) { whyNot = LlmText.Get("Rimling.Llm.Err.NotSetUp"); return false; }
            if (IsOpenRouter)
            {
                if (string.IsNullOrWhiteSpace(s.openRouterKey)) { whyNot = LlmText.Get("Rimling.Llm.Err.NoKey"); return false; }
                if (ResolveModels(s, null, out _) != null) return true;
                var cat = RimlingServices.Catalog;
                if (cat != null && !cat.Loading && cat.LoadedAtUnix == 0 && (DateTime.UtcNow - lastCatalogKick).TotalMinutes > 5)
                {
                    lastCatalogKick = DateTime.UtcNow;
                    cat.Refresh(false, null);
                }
                whyNot = LlmText.Get(cat != null && cat.Loading ? "Rimling.Llm.Err.NoModelLoading" : "Rimling.Llm.Err.NoModel");
                return false;
            }
            if (CustomUrl(s) == null || string.IsNullOrWhiteSpace(s.customTextModel))
            {
                whyNot = LlmText.Get("Rimling.Llm.Err.CustomIncomplete");
                return false;
            }
            return true;
        }

        // Main model (request override > settings > catalog suggestion) and a different backup model or null.
        static string ResolveModels(RimlingSettings s, string requested, out string fallback)
        {
            fallback = null;
            string main = !string.IsNullOrWhiteSpace(requested) ? requested.Trim() : (s.orTextModel ?? "").Trim();
            string fb = (s.orTextFallback ?? "").Trim();
            if (string.IsNullOrEmpty(main))
            {
                // Nothing chosen yet: use the catalog's suggestion (main + its backup). A backup is never
                // added silently to a model the player picked by hand.
                var sug = RimlingServices.Catalog?.Suggest(ModelKind.Text, s.modelTier);
                main = sug?.Main?.Id;
                if (string.IsNullOrEmpty(fb)) fb = sug?.Fallback?.Id;
            }
            if (!string.IsNullOrEmpty(fb) && fb != main) fallback = fb;
            return string.IsNullOrEmpty(main) ? null : main;
        }

        static string CustomUrl(RimlingSettings s)
        {
            string u = (s.customTextBaseUrl ?? "").Trim();
            if (u.Length == 0) return null;
            if (!u.Contains("://"))
            {
                bool local = u.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || u.StartsWith("127.") || u.StartsWith("0.0.0.0") || u.StartsWith("[::1]");
                u = (local ? "http://" : "https://") + u;
            }
            u = u.TrimEnd('/');
            if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return u;
            return u + "/chat/completions";
        }

        // ---------- completion (WORKER THREAD) ----------
        public LlmResponse Complete(LlmRequest req)
        {
            try
            {
                if (req == null) return Fail(LlmText.Get("Rimling.Llm.Err.Unexpected", "empty request"));
                if (RimlingMainThread.IsMainThread) { RLog.Error("LLM request on the main thread refused (would freeze the game)."); return Fail(LlmText.Get("Rimling.Llm.Err.MainThread")); }
                if (req.Cancel.IsCancellationRequested) return Fail(LlmText.Get("Rimling.Llm.Err.Cancelled"));
                var s = RimlingMod.Settings;
                if (!IsReady(out var why)) return Fail(why);
                var svc = LlmService.Instance;
                if (svc != null && !svc.CheckBudget(req.Purpose, out var budget)) return Fail(budget);
                return IsOpenRouter ? CompleteOpenRouter(req, s) : CompleteCustom(req, s);
            }
            catch (Exception e)
            {
                WarnLimited("chat request crashed: " + e);
                return Fail(LlmText.Get("Rimling.Llm.Err.Unexpected", LlmText.Trunc(e.Message, 120)));
            }
        }

        LlmResponse CompleteOpenRouter(LlmRequest req, RimlingSettings s)
        {
            var headers = OpenRouterApi.Headers(s.openRouterKey);
            string main = ResolveModels(s, req.Model, out var fb);
            var first = SendWithRoom(OpenRouterApi.ChatUrl, headers, req, s, main, fb, null);
            if (first.Response.Ok) return Finish(first, req, main);
            WarnLimited("chat request failed (" + main + "): " + first.Response.Error);
            if (fb == null || !first.Retryable || req.Cancel.IsCancellationRequested) return first.Response;
            var svc = LlmService.Instance;
            if (svc != null && !svc.CheckBudget(req.Purpose, out _)) return first.Response;
            RLog.Debug("retrying with the backup model " + fb);
            var second = SendWithRoom(OpenRouterApi.ChatUrl, headers, req, s, fb, null, null);
            if (second.Response.Ok) return Finish(second, req, fb);
            WarnLimited("backup model failed too (" + fb + "): " + second.Response.Error);
            first.Response.Error = LlmText.Get("Rimling.Llm.Err.BackupAlsoFailed", first.Response.Error);
            return first.Response;
        }

        LlmResponse CompleteCustom(LlmRequest req, RimlingSettings s)
        {
            string url = CustomUrl(s);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(s.customTextKey)) headers["Authorization"] = "Bearer " + s.customTextKey.Trim();
            string model = !string.IsNullOrWhiteSpace(req.Model) ? req.Model.Trim() : s.customTextModel.Trim();
            Quirks q;
            lock (gate) { if (!quirks.TryGetValue(url + "|" + model, out q)) quirks[url + "|" + model] = q = new Quirks(); }
            ChatWire.Parsed p = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                p = SendWithRoom(url, headers, req, s, model, null, q);
                if (p.Response.Ok) return Finish(p, req, model);
                if ((p.Status == 400 || p.Status == 422) && Adapt(q, p.ProviderMessage)) { RLog.Debug("custom provider: adapting request parameters and retrying"); continue; }
                break;
            }
            WarnLimited("custom provider request failed (" + model + "): " + p?.Response.Error);
            return p?.Response ?? Fail(LlmText.Get("Rimling.Llm.Err.Unexpected", "no response"));
        }

        static bool Adapt(Quirks q, string providerMsg)
        {
            string m = (providerMsg ?? "").ToLowerInvariant();
            if (!q.MaxCompletionTokens && m.Contains("max_completion_tokens")) { q.MaxCompletionTokens = true; return true; }
            if (!q.NoTemperature && m.Contains("temperature")) { q.NoTemperature = true; return true; }
            if (!q.NoToolChoice && m.Contains("tool_choice")) { q.NoToolChoice = true; return true; }
            return false;
        }

        // Thinking models can spend the whole output budget on reasoning and return nothing ("cut off").
        // Then the same model gets one more try with more room before anything else happens.
        ChatWire.Parsed SendWithRoom(string url, Dictionary<string, string> headers, LlmRequest req, RimlingSettings s, string model, string serverFallback, Quirks q)
        {
            var p = Send(url, headers, BuildBody(req, s, model, serverFallback, q, 0), req, model);
            if (p.Response.Ok || p.FinishReason != "length" || req.Cancel.IsCancellationRequested) return p;
            var svc = LlmService.Instance;
            if (svc != null && !svc.CheckBudget(req.Purpose, out _)) return p;
            int more = Math.Min(8000, Math.Max(2000, req.MaxTokens * 3));
            RLog.Debug("answer cut off while thinking; retrying " + model + " with " + more + " output tokens");
            return Send(url, headers, BuildBody(req, s, model, serverFallback, q, more), req, model);
        }

        JsonValue BuildBody(LlmRequest req, RimlingSettings s, string model, string serverFallback, Quirks q, int maxTokensOverride)
        {
            var body = JsonValue.NewObject().Set("model", model);
            if (IsOpenRouter && !string.IsNullOrEmpty(serverFallback))
                body["models"] = JsonValue.ArrayOf(new[] { model, serverFallback });
            body["messages"] = ChatWire.BuildMessages(req.Messages, IsOpenRouter ? (Func<string, JsonValue>)(id => ReplayFor(id, model)) : null);
            if (req.Tools != null && req.Tools.Count > 0)
            {
                body["tools"] = ChatWire.BuildTools(req.Tools);
                if (q == null || !q.NoToolChoice) body.Set("tool_choice", "auto");   // never "required": many providers reject it
            }
            if (q == null || !q.NoTemperature) body.Set("temperature", Math.Round((double)req.Temperature, 2));
            int maxTokens = maxTokensOverride > 0 ? maxTokensOverride : Math.Max(16, req.MaxTokens);
            if (q != null && q.MaxCompletionTokens) body.Set("max_completion_tokens", maxTokens);
            else body.Set("max_tokens", maxTokens);
            body.Set("stream", false);
            if (IsOpenRouter)
            {
                body["usage"] = JsonValue.NewObject().Set("include", true);
                if (s.privacyZdr) body["provider"] = JsonValue.NewObject().Set("zdr", true);
                string effort = ModelCatalog.PickEffort(model, string.IsNullOrEmpty(req.ReasoningEffort) ? "low" : req.ReasoningEffort);
                if (effort != null) body["reasoning"] = JsonValue.NewObject().Set("effort", effort);
            }
            return body;
        }

        ChatWire.Parsed Send(string url, Dictionary<string, string> headers, JsonValue body, LlmRequest req, string model)
        {
            RLog.Debug("chat → " + RLog.Redact(url) + " model=" + model + " messages=" + (req.Messages?.Count ?? 0) + " tools=" + (req.Tools?.Count ?? 0) + " purpose=" + req.Purpose);
            var http = Http.PostJson(url, body.ToJson(), headers, TimeoutMs, false, req.Cancel);
            var p = ChatWire.Parse(http, IsOpenRouter);
            if (string.IsNullOrEmpty(p.Response.ModelUsed)) p.Response.ModelUsed = model;
            // Failed attempts that were still billed (e.g. cut off while thinking) count towards the caps.
            if (!p.Response.Ok && p.HasCost && p.Response.CostUsd > 0) LlmService.Instance?.RecordSpend(p.Response.CostUsd, req.Purpose);
            return p;
        }

        LlmResponse Finish(ChatWire.Parsed p, LlmRequest req, string model)
        {
            var r = p.Response;
            if (!p.HasCost && IsOpenRouter)
            {
                r.CostUsd = EstimateCost(r, model);
                r.CostIsEstimate = r.CostUsd > 0;
            }
            if (r.CostUsd > 0) LlmService.Instance?.RecordSpend(r.CostUsd, req.Purpose);
            if (IsOpenRouter && p.ReasoningDetails != null && r.ToolCalls.Count > 0)
            {
                string producer = !string.IsNullOrEmpty(r.ModelUsed) && !r.ModelUsed.StartsWith(model, StringComparison.Ordinal) ? r.ModelUsed : model;
                StoreReplay(r.ToolCalls[0].Id, producer, p.ReasoningDetails);
            }
            RLog.Debug("chat ← " + r.ModelUsed + " " + (int)r.LatencyMs + " ms, in " + r.InputTokens + " (cached " + r.CachedTokens + "), out " + r.OutputTokens +
                       ", tools " + r.ToolCalls.Count + ", $" + r.CostUsd.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + (r.CostIsEstimate ? " (est.)" : ""));
            return r;
        }

        static double EstimateCost(LlmResponse r, string model)
        {
            var cat = ModelCatalog.Instance;
            var mi = cat?.Find(r.ModelUsed) ?? cat?.Find(model);
            if (mi == null) return 0;
            int cached = Math.Max(0, Math.Min(r.CachedTokens, r.InputTokens));
            return Math.Max(0, (r.InputTokens - cached) * mi.UnitPriceIn + cached * mi.UnitPriceCacheRead + r.OutputTokens * mi.UnitPriceOut);
        }

        void StoreReplay(string callId, string model, JsonValue details)
        {
            if (string.IsNullOrEmpty(callId)) return;
            lock (gate)
            {
                if (!replay.ContainsKey(callId)) replayOrder.Enqueue(callId);
                replay[callId] = new KeyValuePair<string, JsonValue>(model, details);
                while (replayOrder.Count > 64) replay.Remove(replayOrder.Dequeue());
            }
        }

        JsonValue ReplayFor(string callId, string model)
        {
            if (string.IsNullOrEmpty(callId)) return null;
            lock (gate)
                return replay.TryGetValue(callId, out var kv) && kv.Key == model ? kv.Value : null;
        }

        void WarnLimited(string msg)
        {
            if ((DateTime.UtcNow - lastWarn).TotalSeconds < 60) { RLog.Debug(msg); return; }
            lastWarn = DateTime.UtcNow;
            RLog.Warn(RLog.Redact(msg));
        }

        static LlmResponse Fail(string error) => new LlmResponse { Ok = false, Error = error };
    }
}
