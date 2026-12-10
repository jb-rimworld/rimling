using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    public enum CompatFlavor { OpenRouter, Custom }

    // Chat backend for any OpenAI-compatible /chat/completions endpoint.
    // OpenRouter: attribution headers, usage accounting, server-side model fallback ("models") plus a
    // manual retry with the backup model, optional zero-data-retention routing and capability-aware reasoning effort.
    // Custom: plain OpenAI-compatible request; adapts once to common parameter quirks.
    public sealed class OpenAiCompatBackend : ILlmBackend
    {
        static int RequestMs(int seconds) => Math.Max(5, Math.Min(600, seconds)) * 1000;

        sealed class Quirks { public bool MaxCompletionTokens, NoTemperature, NoToolChoice, NoReasoningEffort; public int ContextLimit = -1; }

        readonly CompatFlavor flavor;
        readonly object gate = new object();
        // reasoning_details must be sent back with the assistant tool-call message for some reasoning
        // models (e.g. Anthropic). Keyed by the first tool-call id; only replayed to the same model.
        readonly Dictionary<string, KeyValuePair<string, JsonValue>> replay = new Dictionary<string, KeyValuePair<string, JsonValue>>();
        readonly Dictionary<string, Quirks> quirks = new Dictionary<string, Quirks>();
        DateTime lastWarn = DateTime.MinValue;
        DateTime lastCatalogKick = DateTime.MinValue;

        public OpenAiCompatBackend(CompatFlavor flavor) { this.flavor = flavor; }

        bool IsOpenRouter => flavor == CompatFlavor.OpenRouter;
        public string Id => IsOpenRouter ? "openrouter" : "custom";
        public string DisplayName => LlmText.Get(IsOpenRouter ? "Rimling.Llm.Backend.OpenRouter" : "Rimling.Llm.Backend.Custom");
        public bool DrivesToolsItself => false;
        public bool BillsPerUse => true;

        public void Reset() { lock (gate) { replay.Clear(); } }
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
        internal static string ResolveModels(RimlingSettings s, string requested, out string fallback)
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

        // Key for per-provider facts (e.g. "this model rejected images") of the custom provider. Never logged.
        internal static string CustomProviderKey(RimlingSettings s) => "custom:" + (CustomUrl(s) ?? "");

        string ProviderKey(RimlingSettings s) => IsOpenRouter ? "openrouter" : CustomProviderKey(s);

        // false = the model is known not to take images (catalog, or it rejected them in this session); null = unknown.
        bool? ImagesFor(RimlingSettings s, string model) => VisionSupport.ForModel(model, ProviderKey(s));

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
            // The server-side backup would get the same images: leave it out when it is known not to take them
            // (the manual retry below builds its own request for it, without images).
            // An opaque reasoning continuation belongs to its producing model. Never send that
            // signed state through server-side fallback to a different provider/model.
            bool boundContinuation = HasReplay(req.Messages);
            if (boundContinuation) fb = null;
            string serverFb = fb;
            if (fb != null && VisionSupport.AnyImages(req.Messages) && ImagesFor(s, main) != false && ImagesFor(s, fb) == false) serverFb = null;
            var first = SendWithRoom(OpenRouterApi.ChatUrl, headers, req, s, main, serverFb, null);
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
            // A model on this computer: ask its server (LM Studio / Ollama) how much context it really runs with, so the
            // budget below never plans with more room than the model has. Best effort, at most every 2 minutes.
            LocalModelFacts local = LocalServerCheck.Refresh(s.customTextBaseUrl, model);
            q.ContextLimit = LocalServerCheck.EffectiveContext(s, local);
            bool chatRequest = req.Tools != null && req.Tools.Count > 0 && req.Purpose != "probe";
            if (chatRequest) LocalServerCheck.NoteBase(BaseTokens(req));
            ChatWire.Parsed p = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                p = SendWithRoom(url, headers, req, s, model, null, q);
                if (p.Response.Ok)
                {
                    int need = LocalServerCheck.NeedFor(s);
                    if (chatRequest && LocalModelInfo.Judge(local, need) == ContextVerdict.TooSmall) LocalServerCheck.NoteTooSmall(local, need);
                    return Finish(p, req, model);
                }
                if ((p.Status == 400 || p.Status == 422) && Adapt(q, p.ProviderMessage)) { RLog.Debug("custom provider: adapting request parameters and retrying"); continue; }
                break;
            }
            WarnLimited("custom provider request failed (" + model + "): " + p?.Response.Error);
            if (p != null && !p.Response.Ok && (IsContextError(p) || (p.Status >= 400 && LocalServerCheck.IsOverflowMessage(p.ProviderMessage))))
                p.Response.Error = ContextTooSmallText(s, local);
            // Rimling's own budget refused before sending because the server runs the model with less context than set here
            else if (p != null && !p.Response.Ok && p.Status == 0 && (p.Response.Error ?? "").StartsWith("context_limit", StringComparison.Ordinal)
                     && q.ContextLimit > 0 && q.ContextLimit < s.customContextTokens)
                p.Response.Error = ContextTooSmallText(s, local);
            return p?.Response ?? Fail(LlmText.Get("Rimling.Llm.Err.Unexpected", "no response"));
        }

        // Instructions (system messages) + tool list of a request, in Rimling's own token estimate.
        static int BaseTokens(LlmRequest req)
        {
            int n = ContextBudget.ToolTokens(req.Tools);
            if (req.Messages != null) foreach (var m in req.Messages) if (m != null && m.Role == "system") n += ContextBudget.Estimate(m.Content);
            return n;
        }

        // Plain words for "the request does not fit the model's window" on the own-provider path.
        static string ContextTooSmallText(RimlingSettings s, LocalModelFacts local)
        {
            int need = LocalServerCheck.NeedFor(s);
            int running = LocalModelInfo.RunningContext(local);
            if (running > 0 && running < need) return LlmText.Get("Rimling.Llm.Err.LocalContext", local.Server, running, need);
            return LlmText.Get("Rimling.Llm.Err.LocalContextUnknown", need);
        }

        static bool Adapt(Quirks q, string providerMsg)
        {
            string m = (providerMsg ?? "").ToLowerInvariant();
            if (!q.MaxCompletionTokens && m.Contains("max_completion_tokens")) { q.MaxCompletionTokens = true; return true; }
            if (!q.NoTemperature && m.Contains("temperature")) { q.NoTemperature = true; return true; }
            if (!q.NoToolChoice && m.Contains("tool_choice")) { q.NoToolChoice = true; return true; }
            if (!q.NoReasoningEffort && (m.Contains("reasoning_effort") || m.Contains("reasoning effort"))) { q.NoReasoningEffort = true; return true; }
            return false;
        }

        // Thinking models can spend the whole output budget on reasoning and return nothing ("cut off").
        // Then the same model gets one more try with more room before anything else happens.
        // Images (screenshots) go along when the model takes them or it is unknown; a model that rejects them gets the
        // same request once more without images and is remembered for this session.
        ChatWire.Parsed SendWithRoom(string url, Dictionary<string, string> headers, LlmRequest req, RimlingSettings s, string model, string serverFallback, Quirks q)
        {
            var info = CapabilitiesFor(s, model);
            int contextLimit = IsOpenRouter ? info?.ContextLength ?? 0 : q != null && q.ContextLimit >= 0 ? q.ContextLimit : s.customContextTokens;
            int outputLimit = IsOpenRouter ? info?.MaxOutputTokens ?? 0 : s.customMaxOutputTokens;
            int output = ContextBudget.OutputAllowance(req.MaxTokens, outputLimit, contextLimit);
            if (!ContextBudget.Prepare(req, contextLimit, output, out string contextError))
                return new ChatWire.Parsed { Response = Fail(contextError) };
            bool images = VisionSupport.AnyImages(req.Messages) && ImagesFor(s, model) != false;
            var p = Send(url, headers, BuildBody(req, s, model, serverFallback, q, 0, images), req, model);
            var svc = LlmService.Instance;
            if (!p.Response.Ok && images && !req.Cancel.IsCancellationRequested && ImagesRejected(p, out bool tooLarge))
            {
                if (!tooLarge) VisionSupport.MarkRejected(ProviderKey(s), model);
                if (svc != null && !svc.CheckBudget(req.Purpose, out _)) return p;
                RLog.Debug("request with images was refused (" + p.Status + "); retrying " + model + " without images");
                images = false;
                p = Send(url, headers, BuildBody(req, s, model, serverFallback, q, 0, false), req, model);
            }
            if (!p.Response.Ok && IsContextError(p) && !req.Cancel.IsCancellationRequested &&
                (svc == null || svc.CheckBudget(req.Purpose, out _)) && ContextBudget.Prepare(req, contextLimit, output, out _, true))
                p = Send(url, headers, BuildBody(req, s, model, serverFallback, q, 0, images), req, model);
            if (p.Response.Ok || p.FinishReason != "length" || req.Cancel.IsCancellationRequested) return p;
            if (svc != null && !svc.CheckBudget(req.Purpose, out _)) return p;
            int more = ContextBudget.OutputAllowance((int)Math.Min(int.MaxValue, (long)output * 2), outputLimit, contextLimit);
            if (more <= output) return p; // never pay for an identical insufficient budget
            if (!ContextBudget.Prepare(req, contextLimit, more, out _)) return p;
            RLog.Debug("answer cut off while thinking; retrying " + model + " with " + more + " output tokens");
            return Send(url, headers, BuildBody(req, s, model, serverFallback, q, more, images), req, model);
        }

        ModelInfo CapabilitiesFor(RimlingSettings s, string model)
        {
            if (!IsOpenRouter) return null;
            var catalog = ModelCatalog.Instance;
            var exact = catalog?.Find(model);
            if (exact != null) return exact;
            string main = ResolveModels(s, null, out string backup);
            foreach (string configured in new[] { main, backup })
                if (!string.IsNullOrEmpty(configured) && model != null && model.StartsWith(configured + "-", StringComparison.Ordinal))
                    return catalog?.Find(configured);
            return null;
        }

        static bool IsContextError(ChatWire.Parsed p)
        {
            string m = (p.ProviderMessage ?? "").ToLowerInvariant();
            return (p.Status == 400 || p.Status == 413 || p.Status == 422) &&
                (m.Contains("context") || m.Contains("too many tokens") || m.Contains("maximum token"));
        }

        // The provider refused the request because of its images (no image input, or the request got too large).
        static bool ImagesRejected(ChatWire.Parsed p, out bool tooLarge)
        {
            tooLarge = p.Status == 413;
            if (tooLarge) return true;
            if (p.Status != 400 && p.Status != 404 && p.Status != 415 && p.Status != 422) return false;
            string m = (p.ProviderMessage ?? "").ToLowerInvariant();
            return m.Contains("image") || m.Contains("vision") || m.Contains("modalit") || m.Contains("multimodal");
        }

        JsonValue BuildBody(LlmRequest req, RimlingSettings s, string model, string serverFallback, Quirks q, int maxTokensOverride, bool images)
        {
            var body = JsonValue.NewObject().Set("model", model);
            if (IsOpenRouter && !string.IsNullOrEmpty(serverFallback))
                body["models"] = JsonValue.ArrayOf(new[] { model, serverFallback });
            PruneReplay(req.Messages);
            body["messages"] = ChatWire.BuildMessages(req.Messages, id => ReplayFor(id, model), images);
            var tools = OfferedTools(req.Tools, ImagesFor(s, model) == false);
            if (tools.Count > 0)
            {
                body["tools"] = ChatWire.BuildTools(tools);
                if (q == null || !q.NoToolChoice) body.Set("tool_choice", "auto");   // never "required": many providers reject it
            }
            if (q == null || !q.NoTemperature) body.Set("temperature", Math.Round((double)req.Temperature, 2));
            var info = CapabilitiesFor(s, model);
            int maxTokens = ContextBudget.OutputAllowance(maxTokensOverride > 0 ? maxTokensOverride : req.MaxTokens, IsOpenRouter ? info?.MaxOutputTokens ?? 0 : s.customMaxOutputTokens,
                IsOpenRouter ? info?.ContextLength ?? 0 : q != null && q.ContextLimit >= 0 ? q.ContextLimit : s.customContextTokens);
            if (q != null && q.MaxCompletionTokens) body.Set("max_completion_tokens", maxTokens);
            else body.Set("max_tokens", maxTokens);
            body.Set("stream", IsOpenRouter);
            if (IsOpenRouter) body["stream_options"] = JsonValue.NewObject().Set("include_usage", true);
            if (IsOpenRouter)
            {
                body["usage"] = JsonValue.NewObject().Set("include", true);
                if (s.privacyZdr) body["provider"] = JsonValue.NewObject().Set("zdr", true);
                string effort = ModelCatalog.PickEffort(info?.Id ?? model, string.IsNullOrEmpty(req.ReasoningEffort) ? EffortProfile.ForSettings(s).Level : req.ReasoningEffort);
                if (effort != null) body["reasoning"] = JsonValue.NewObject().Set("effort", effort);
            }
            else if ((q == null || !q.NoReasoningEffort) && !string.IsNullOrWhiteSpace(s.customReasoningParameter))
            {
                string effort = string.IsNullOrEmpty(req.ReasoningEffort) ? EffortProfile.ForSettings(s).Level : req.ReasoningEffort;
                if (s.customReasoningParameter == "reasoning_effort") body.Set("reasoning_effort", effort);
                else if (s.customReasoningParameter == "reasoning") body["reasoning"] = JsonValue.NewObject().Set("effort", effort);
            }
            return body;
        }

        // Tools whose result is an image (VisionSupport.ToolCategory) are useless to a model without image input.
        static List<ToolDef> OfferedTools(List<ToolDef> tools, bool modelIsBlind)
        {
            if (tools == null) return new List<ToolDef>();
            if (!modelIsBlind) return tools;
            var res = new List<ToolDef>(tools.Count);
            foreach (var t in tools) if (t != null && t.Category != VisionSupport.ToolCategory) res.Add(t);
            return res;
        }

        ChatWire.Parsed Send(string url, Dictionary<string, string> headers, JsonValue body, LlmRequest req, string model)
        {
            var budgetService = LlmService.Instance;
            if (budgetService != null && !budgetService.CheckBudget(req.Purpose, out string capError))
                return new ChatWire.Parsed { Response = Fail(capError) };
            var toolArr = body["tools"];
            RLog.Debug("chat → " + RLog.Redact(url) + " model=" + model + " messages=" + (req.Messages?.Count ?? 0) + " tools=" + (toolArr != null && toolArr.IsArray ? toolArr.Count : 0) +
                       (VisionSupport.AnyImages(req.Messages) ? " images=" + (BodyHasImages(body) ? "sent" : "left out") : "") + " purpose=" + req.Purpose);
            var s = RimlingMod.Settings;
            var effortProfile = EffortProfile.For(req.ReasoningEffort);
            string attemptId = Guid.NewGuid().ToString("N");
            // Audit only public inputs. reasoning_details/signatures are deliberately omitted.
            SessionLog.Write("model_input", o =>
            {
                o.Set("backend", Id).Set("requestId", req.RequestId ?? "").Set("attempt", attemptId).Set("modelRequested", model)
                    .Set("requestedEffort", req.ReasoningEffort ?? "").Set("effort", body["reasoning"]?.GetString("effort") ?? body.GetString("reasoning_effort", ""));
                var messages = JsonValue.NewArray();
                foreach (var m in body["messages"].Arr)
                {
                    var visible = JsonValue.NewObject();
                    foreach (string key in new[] { "role", "content", "tool_calls", "tool_call_id", "name" }) if (m.Has(key)) visible[key] = m[key];
                    messages.Add(visible);
                }
                o["messages"] = messages; o["tools"] = body["tools"] ?? JsonValue.NewArray();
            });
            var http = IsOpenRouter ? StreamingHttp.Post(url, body.ToJson(), headers, req.Cancel, RequestMs(s.orConnectSeconds), effortProfile.IdleSeconds * 1000, effortProfile.IdleSeconds * 1000, 0)
                : Http.PostJson(url, body.ToJson(), headers, effortProfile.IdleSeconds * 1000, false, req.Cancel);
            var p = ChatWire.Parse(http, IsOpenRouter);
            if (string.IsNullOrEmpty(p.Response.ModelUsed)) p.Response.ModelUsed = model;
            SessionLog.Write("model_request", o => o.Set("backend", Id).Set("purpose", req.Purpose ?? "")
                .Set("modelRequested", model).Set("modelUsed", p.Response.ModelUsed).Set("effortSent", body["reasoning"]?.GetString("effort") ?? body.GetString("reasoning_effort", ""))
                .Set("ms", http.LatencyMs).Set("ok", p.Response.Ok).Set("costUsd", p.Response.CostUsd));
            SessionLog.Write("model_output", o =>
            {
                o.Set("backend", Id).Set("requestId", req.RequestId ?? "").Set("attempt", attemptId).Set("modelUsed", p.Response.ModelUsed)
                    .Set("ok", p.Response.Ok).Set("text", p.Response.Text ?? "").Set("error", p.Response.Error ?? "")
                    .Set("phase", p.FinishReason ?? "").Set("inputTokens", p.Response.InputTokens).Set("outputTokens", p.Response.OutputTokens);
                var messages = JsonValue.NewArray(); messages.Add(ContextBudget.PublicMessage(LlmMessage.Assistant(p.Response.Text, p.Response.ToolCalls))); o["messages"] = messages;
            });
            // Failed attempts that were still billed (e.g. cut off while thinking) count towards the caps.
            if (!p.Response.Ok && p.HasCost && p.Response.CostUsd > 0) LlmService.Instance?.RecordSpend(p.Response.CostUsd, req.Purpose);
            return p;
        }

        static bool BodyHasImages(JsonValue body)
        {
            var msgs = body?["messages"];
            if (msgs == null || !msgs.IsArray) return false;
            foreach (var m in msgs.Arr)
            {
                var c = m?["content"];
                if (c == null || !c.IsArray) continue;
                foreach (var part in c.Arr) if (part != null && part.GetString("type") == "image_url") return true;
            }
            return false;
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
            // Only the own-provider path: OpenRouter's hosted models return structured calls, and a quoted example in their
            // text must never run.
            if (!IsOpenRouter) ToolCallsFromText(r, req);
            if (p.ReasoningDetails != null && r.ToolCalls.Count > 0 && r.TextToolCallFormat == null)
            {
                string producer = !string.IsNullOrEmpty(r.ModelUsed) ? r.ModelUsed : model;
                StoreReplay(r.ToolCalls[0].Id, producer, p.ReasoningDetails);
            }
            RLog.Debug("chat ← " + r.ModelUsed + " " + (int)r.LatencyMs + " ms, in " + r.InputTokens + " (cached " + r.CachedTokens + "), out " + r.OutputTokens +
                       ", tools " + r.ToolCalls.Count + ", $" + r.CostUsd.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + (r.CostIsEstimate ? " (est.)" : ""));
            return r;
        }

        // No structured tool_calls, but the answer contains a written call of an offered tool (local models whose chat
        // template has no tool support): turn it into real calls with generated ids and drop it from the visible text. The
        // calls then go through exactly the same permission/approval checks as structured ones.
        internal static void ToolCallsFromText(LlmResponse r, LlmRequest req)
        {
            if (r == null || !r.Ok || r.ContinuationRequired || r.ToolCalls.Count > 0 || string.IsNullOrWhiteSpace(r.Text)) return;
            if (req?.Tools == null || req.Tools.Count == 0) return;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in req.Tools) if (t != null && !string.IsNullOrEmpty(t.Name)) names.Add(t.Name);
            var found = TextToolCalls.Extract(r.Text, names);
            if (found == null || found.Calls.Count == 0) return;
            r.ToolCalls.AddRange(found.Calls);
            r.Text = found.Visible;
            r.TextToolCallFormat = found.Format;
            RLog.Debug("model wrote " + found.Calls.Count + " tool call(s) as text (" + found.Format + "); executing them as tool calls");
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
                replay[callId] = new KeyValuePair<string, JsonValue>(model, details);
            }
        }

        bool HasReplay(List<LlmMessage> messages)
        {
            lock (gate)
                foreach (var m in messages) if (m.ToolCalls != null) foreach (var c in m.ToolCalls)
                    if (c.Id != null && replay.ContainsKey(c.Id)) return true;
            return false;
        }

        void PruneReplay(List<LlmMessage> messages)
        {
            var live = new HashSet<string>();
            foreach (var m in messages) if (m.ToolCalls != null) foreach (var c in m.ToolCalls) if (c.Id != null) live.Add(c.Id);
            lock (gate)
                foreach (string key in new List<string>(replay.Keys)) if (!live.Contains(key)) replay.Remove(key);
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
