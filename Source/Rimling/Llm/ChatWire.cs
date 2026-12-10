using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Rimling.Core;

namespace Rimling.Llm
{
    // OpenAI-compatible /chat/completions JSON: message/tool serialization and response parsing.
    public static class ChatWire
    {
        const string EmptySchema = "{\"type\":\"object\",\"properties\":{}}";
        static readonly Dictionary<string, JsonValue> schemaCache = new Dictionary<string, JsonValue>();
        static readonly Regex ThinkBlock = new Regex(@"<\s*(think|thinking|reasoning|analysis)\s*>[\s\S]*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ThinkClose = new Regex(@"<\s*/\s*(think|thinking|reasoning|analysis)\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---------- request ----------
        // At most this many messages keep their images when the request is built (the newest ones). Older images
        // are replaced by a short note: every image costs input tokens again on every step of the conversation.
        public const int MaxImageMessages = 2;

        const string ImagesOmittedNote = "[An image was attached here, but the current model cannot see images. Rely on text tools; the player can pick a model with image input in Rimling's settings.]";
        const string ImagesOldNote = "[An earlier image was left out to save tokens. Take a new screenshot if you need to see the screen again.]";

        // imagesAllowed: the model takes image input (or it is unknown). Images on user messages become OpenAI content
        // parts; images of tool results (tool messages cannot carry images with most providers) follow in ONE synthetic
        // user message right after the block of tool results they belong to.
        public static JsonValue BuildMessages(List<LlmMessage> input, Func<string, JsonValue> reasoningFor, bool imagesAllowed = true)
        {
            var arr = JsonValue.NewArray();
            var list = Sanitize(input);
            var keep = ImageMessagesToKeep(list, imagesAllowed);
            var toolImages = new List<LlmMessage>();
            // Calls the model WROTE as text (TextToolCalls) go back as text: the assistant message keeps the written call,
            // and their results follow in one user message. Models without tool support in their chat template (the only
            // ones that write calls) often cannot render role "tool" or structured tool_calls at all.
            var textCallIds = new HashSet<string>();
            var textResults = new List<LlmMessage>();
            foreach (var m in list)
            {
                string role = string.IsNullOrEmpty(m.Role) ? "user" : m.Role;
                if (role == "tool" && textCallIds.Contains(m.ToolCallId ?? "")) { textResults.Add(m); continue; }
                if (textResults.Count > 0) { arr.Add(TextResultsMessage(textResults, keep, imagesAllowed)); textResults.Clear(); }
                if (role != "tool" && toolImages.Count > 0) { arr.Add(ToolImagesMessage(toolImages)); toolImages.Clear(); }
                var o = JsonValue.NewObject();
                o.Set("role", role);
                if (role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0 && m.ToolCalls.TrueForAll(c => c == null || c.FromText))
                {
                    var sb = new StringBuilder(m.Content ?? "");
                    foreach (var c in m.ToolCalls)
                    {
                        if (c == null) continue;
                        textCallIds.Add(c.Id ?? "");
                        string written = !string.IsNullOrEmpty(c.RawText) ? c.RawText
                            : m.ToolCalls.Exists(x => x != null && !string.IsNullOrEmpty(x.RawText)) ? null
                            : "<tool_call>" + JsonValue.NewObject().Set("name", c.Name ?? "").Set("arguments", JsonValue.ParseOrNull(c.ArgumentsJson) ?? JsonValue.NewObject()).ToJson() + "</tool_call>";
                        if (written == null) continue;
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(written);
                    }
                    o.Set("content", sb.ToString());
                }
                else if (role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0)
                {
                    o["content"] = string.IsNullOrEmpty(m.Content) ? JsonValue.Null() : JsonValue.Of(m.Content);
                    var calls = JsonValue.NewArray();
                    foreach (var c in m.ToolCalls)
                    {
                        if (c == null) continue;
                        var fn = JsonValue.NewObject().Set("name", c.Name ?? "").Set("arguments", string.IsNullOrEmpty(c.ArgumentsJson) ? "{}" : c.ArgumentsJson);
                        calls.Add(JsonValue.NewObject().Set("id", c.Id ?? "").Set("type", "function").Set("function", fn));
                    }
                    o["tool_calls"] = calls;
                    var first = m.ToolCalls.Find(c => c != null);
                    var rd = first != null ? reasoningFor?.Invoke(first.Id) : null;
                    if (rd != null) o["reasoning_details"] = rd;
                }
                else if (role == "tool")
                {
                    o.Set("tool_call_id", m.ToolCallId ?? "");
                    string text = string.IsNullOrEmpty(m.Content) ? "(no output)" : m.Content;
                    if (m.HasImages)
                    {
                        if (keep.Contains(m))
                        {
                            toolImages.Add(m);
                            text += "\n[" + CountValid(m.Images) + " image(s) of this result follow in the next message.]";
                        }
                        else text += "\n" + (imagesAllowed ? ImagesOldNote : ImagesOmittedNote);
                    }
                    o.Set("content", text);
                }
                else if (m.HasImages && role == "user")
                {
                    if (keep.Contains(m)) o["content"] = ContentParts(m.Content, m.Images);
                    else o.Set("content", AppendNote(m.Content, imagesAllowed ? ImagesOldNote : ImagesOmittedNote));
                }
                else o.Set("content", m.Content ?? "");
                arr.Add(o);
            }
            if (textResults.Count > 0) arr.Add(TextResultsMessage(textResults, keep, imagesAllowed));
            if (toolImages.Count > 0) arr.Add(ToolImagesMessage(toolImages));
            return arr;
        }

        // The results of calls the model wrote as text, as ONE user message (Hermes-style <tool_response> blocks).
        static JsonValue TextResultsMessage(List<LlmMessage> results, HashSet<LlmMessage> keep, bool imagesAllowed)
        {
            var sb = new StringBuilder("[Automatic message, not from the player] Results of the tool calls you wrote:");
            var images = new List<LlmImage>();
            foreach (var t in results)
            {
                string text = string.IsNullOrEmpty(t.Content) ? "(no output)" : t.Content;
                if (t.HasImages)
                {
                    if (keep.Contains(t)) { images.AddRange(t.Images); text += "\n[" + CountValid(t.Images) + " image(s) of this result are attached.]"; }
                    else text += "\n" + (imagesAllowed ? ImagesOldNote : ImagesOmittedNote);
                }
                sb.Append("\n<tool_response name=\"").Append(t.Name ?? "").Append("\">\n").Append(text).Append("\n</tool_response>");
            }
            sb.Append("\nContinue with the player's request. Call more tools in the same way if needed, or answer the player.");
            var o = JsonValue.NewObject().Set("role", "user");
            if (images.Count > 0) o["content"] = ContentParts(sb.ToString(), images);
            else o.Set("content", sb.ToString());
            return o;
        }

        // The newest MaxImageMessages messages that carry valid images (none when images are not allowed).
        static HashSet<LlmMessage> ImageMessagesToKeep(List<LlmMessage> list, bool imagesAllowed)
        {
            var keep = new HashSet<LlmMessage>();
            if (!imagesAllowed) return keep;
            for (int i = list.Count - 1; i >= 0 && keep.Count < MaxImageMessages; i--)
            {
                var m = list[i];
                if (m != null && m.HasImages && (m.Role == "user" || m.Role == "tool") && CountValid(m.Images) > 0) keep.Add(m);
            }
            return keep;
        }

        static int CountValid(List<LlmImage> images)
        {
            int n = 0;
            if (images != null) foreach (var img in images) if (img != null && img.IsValid) n++;
            return n;
        }

        static string AppendNote(string text, string note) => string.IsNullOrEmpty(text) ? note : text + "\n" + note;

        // [{type:text}, {type:image_url, image_url:{url:"data:<mime>;base64,..."}}...]
        static JsonValue ContentParts(string text, List<LlmImage> images)
        {
            var parts = JsonValue.NewArray();
            if (!string.IsNullOrEmpty(text)) parts.Add(JsonValue.NewObject().Set("type", "text").Set("text", text));
            AddImageParts(parts, images);
            if (parts.Count == 0) parts.Add(JsonValue.NewObject().Set("type", "text").Set("text", "(empty)"));
            return parts;
        }

        static void AddImageParts(JsonValue parts, List<LlmImage> images)
        {
            if (images == null) return;
            foreach (var img in images)
            {
                if (img == null || !img.IsValid) continue;
                parts.Add(JsonValue.NewObject().Set("type", "image_url").Set("image_url", JsonValue.NewObject().Set("url", img.DataUrl)));
            }
        }

        // One user message with the images of the tool results just before it.
        static JsonValue ToolImagesMessage(List<LlmMessage> toolMessages)
        {
            var parts = JsonValue.NewArray();
            var names = new List<string>();
            foreach (var t in toolMessages)
            {
                string size = "";
                if (t.Images != null)
                    foreach (var img in t.Images)
                        if (img != null && img.IsValid && img.Width > 0 && img.Height > 0) { size = " " + img.Width + "x" + img.Height; break; }
                names.Add((string.IsNullOrEmpty(t.Name) ? "tool" : t.Name) + (string.IsNullOrEmpty(t.ToolCallId) ? "" : " (" + t.ToolCallId + ")") + size);
            }
            parts.Add(JsonValue.NewObject().Set("type", "text").Set("text",
                "[Automatic message, not from the player] Image(s) returned by the tool call(s) above: " + string.Join(", ", names) + "."));
            foreach (var t in toolMessages) AddImageParts(parts, t.Images);
            return JsonValue.NewObject().Set("role", "user").Set("content", parts);
        }

        // Providers reject histories where an assistant tool call has no matching tool result or a tool
        // result has no preceding call (easy to produce when history is trimmed). Repair both cases.
        static List<LlmMessage> Sanitize(List<LlmMessage> input)
        {
            var res = new List<LlmMessage>();
            if (input == null) return res;
            var pending = new List<LlmToolCall>();
            void Close()
            {
                foreach (var c in pending) res.Add(LlmMessage.Tool(c.Id, c.Name, "(not executed)"));
                pending.Clear();
            }
            foreach (var m in input)
            {
                if (m == null) continue;
                if (m.Role == "tool")
                {
                    int idx = pending.FindIndex(c => (c.Id ?? "") == (m.ToolCallId ?? ""));
                    if (idx < 0) continue;                 // orphan result: drop
                    pending.RemoveAt(idx);
                    res.Add(m);
                    continue;
                }
                Close();
                if (m.Role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0)
                    foreach (var c in m.ToolCalls) if (c != null) pending.Add(c);
                res.Add(m);
            }
            Close();
            return res;
        }

        public static JsonValue BuildTools(List<ToolDef> tools)
        {
            var arr = JsonValue.NewArray();
            if (tools == null) return arr;
            var seen = new HashSet<string>();
            foreach (var t in tools)
            {
                if (t == null || string.IsNullOrEmpty(t.Name) || !seen.Add(t.Name)) continue;
                var fn = JsonValue.NewObject()
                    .Set("name", t.Name)
                    .Set("description", t.Description ?? "")
                    .Set("parameters", SchemaFor(t));
                arr.Add(JsonValue.NewObject().Set("type", "function").Set("function", fn));
            }
            return arr;
        }

        // The schema as the model sees it: mutating tools (and apply_actions) get the reserved "confirm" argument
        // (ToolRegistry.SchemaWithReserved). Cached per (mutates, schema text).
        static JsonValue SchemaFor(ToolDef t)
        {
            string key = (t.Mutates ? "M\u0001" : "R\u0001") + (t.ParametersSchema ?? "");
            lock (schemaCache) { if (schemaCache.TryGetValue(key, out var hit)) return hit; }
            string json;
            try { json = ToolRegistry.SchemaWithReserved(t); }
            catch (Exception e) { RLog.Debug("tool schema of " + t.Name + " unreadable: " + e.Message); json = t.ParametersSchema; }
            var v = Schema(json);
            lock (schemaCache) schemaCache[key] = v;
            return v;
        }

        static JsonValue Schema(string schema)
        {
            string key = string.IsNullOrEmpty(schema) ? EmptySchema : schema;
            lock (schemaCache)
            {
                if (schemaCache.TryGetValue(key, out var v)) return v;
                v = JsonValue.Parse(key);
                if (v == null || !v.IsObject) v = JsonValue.Parse(EmptySchema);
                if (!v.Has("type")) v.Set("type", "object");
                if (v.GetString("type") == "object" && !v.Has("properties")) v["properties"] = JsonValue.NewObject();
                if (schemaCache.Count > 2000) schemaCache.Clear();
                schemaCache[key] = v;
                return v;
            }
        }

        // ---------- response ----------
        public sealed class Parsed
        {
            public LlmResponse Response = new LlmResponse();
            public bool Retryable;
            public int Status;
            public string ProviderMessage;       // raw provider message (for quirk detection)
            public string FinishReason;
            public bool HasCost;
            public JsonValue ReasoningDetails;
        }

        public static Parsed Parse(HttpResult http, bool openRouter)
        {
            var p = new Parsed { Status = http?.Status ?? 0 };
            var r = p.Response;
            r.LatencyMs = http?.LatencyMs ?? 0;
            if (http == null) { Fail(p, LlmText.Get("Rimling.Llm.Err.Unexpected", "no response"), false); return p; }
            if (http.Error != null)
            {
                // Streaming errors expose accounting only; never parse partial calls from a failed response.
                var account = StrictJson.Parse(http.Body);
                var failedUsage = account?["usage"];
                r.ModelUsed = account?.GetString("model");
                if (failedUsage?.IsObject == true)
                {
                    r.InputTokens = failedUsage.GetInt("prompt_tokens"); r.OutputTokens = failedUsage.GetInt("completion_tokens");
                    if (failedUsage.Has("cost")) { r.CostUsd = Math.Max(0, failedUsage.GetDouble("cost")); p.HasCost = true; }
                }
                if (http.Error.StartsWith("cancelled", StringComparison.Ordinal)) Fail(p, LlmText.Get("Rimling.Llm.Err.Cancelled"), false);
                else if (http.Error.StartsWith("timeout", StringComparison.Ordinal)) Fail(p, LlmText.Get("Rimling.Llm.Err.Timeout"), true);
                else Fail(p, LlmText.Get("Rimling.Llm.Err.Network", LlmText.Trunc(RLog.Redact(http.Error), 120)), false);
                return p;
            }
            var j = JsonValue.Parse(http.Body);
            if (!http.Ok)
            {
                MapError(p, http.Status, ErrorMessage(j) ?? ("HTTP " + http.Status + ": provider supplied no public error message"), openRouter);
                return p;
            }
            if (j == null || !j.IsObject) { Fail(p, LlmText.Get("Rimling.Llm.Err.Unreadable"), true); return p; }
            if (j.Has("error") && !j.Has("choices"))
            {
                MapError(p, j["error"].GetInt("code", 500), ErrorMessage(j), openRouter);
                return p;
            }
            var choices = j["choices"];
            var c0 = choices != null && choices.IsArray && choices.Count > 0 ? choices[0] : null;
            if (c0 == null) { Fail(p, LlmText.Get("Rimling.Llm.Err.Empty"), true); return p; }
            if (c0.Has("error"))
            {
                MapError(p, c0["error"].GetInt("code", 502), c0["error"].GetString("message"), openRouter);
                return p;
            }
            var msg = c0["message"] ?? c0["delta"];
            p.FinishReason = c0.GetString("finish_reason");
            r.FinishReason = p.FinishReason;
            r.ContinuationRequired = p.FinishReason == "length";
            r.Text = StripThinking(ContentText(msg?["content"]));
            ParseToolCalls(msg, r.ToolCalls);
            r.ModelUsed = j.GetString("model");
            var rd = msg?["reasoning_details"];
            if (rd != null && rd.IsArray && rd.Count > 0) p.ReasoningDetails = rd;

            var usage = j["usage"];
            if (usage != null && usage.IsObject)
            {
                r.InputTokens = usage.GetInt("prompt_tokens");
                r.OutputTokens = usage.GetInt("completion_tokens");
                r.CachedTokens = usage["prompt_tokens_details"]?.GetInt("cached_tokens") ?? 0;
                if (usage.Has("cost")) { r.CostUsd = Math.Max(0, usage.GetDouble("cost")); p.HasCost = true; }
            }

            if (string.IsNullOrWhiteSpace(r.Text) && r.ToolCalls.Count == 0)
            {
                bool cut = p.FinishReason == "length";
                Fail(p, LlmText.Get(cut ? "Rimling.Llm.Err.CutOff" : "Rimling.Llm.Err.Empty"), true);
                return p;
            }
            if (r.ContinuationRequired && r.ToolCalls.Count > 0)
            {
                r.ToolCalls.Clear(); // never execute output-truncated calls, even for non-streaming providers
                Fail(p, "output_limit: tool arguments may be incomplete; no tools executed", true);
                return p;
            }
            r.Ok = true;
            return p;
        }

        static void ParseToolCalls(JsonValue msg, List<LlmToolCall> into)
        {
            if (msg == null) return;
            var tcs = msg["tool_calls"];
            int n = 0;
            if (tcs != null && tcs.IsArray)
                foreach (var tc in tcs.Arr)
                {
                    var fn = tc?["function"];
                    string name = fn?.GetString("name");
                    if (string.IsNullOrEmpty(name)) continue;
                    var a = fn["arguments"];
                    string args = a == null || a.IsNull ? "{}" : a.IsString ? a.Str : a.ToJson();
                    if (string.IsNullOrWhiteSpace(args)) args = "{}";
                    string id = tc.GetString("id");
                    if (string.IsNullOrEmpty(id)) id = "call_" + Guid.NewGuid().ToString("N").Substring(0, 12) + "_" + (n++);
                    into.Add(new LlmToolCall { Id = id, Name = name, ArgumentsJson = args });
                }
            // Legacy single function_call
            var fc = msg["function_call"];
            if (into.Count == 0 && fc != null && fc.IsObject && !string.IsNullOrEmpty(fc.GetString("name")))
            {
                var a = fc["arguments"];
                into.Add(new LlmToolCall
                {
                    Id = "call_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    Name = fc.GetString("name"),
                    ArgumentsJson = a == null || a.IsNull ? "{}" : a.IsString ? a.Str : a.ToJson()
                });
            }
        }

        static string ContentText(JsonValue c)
        {
            if (c == null || c.IsNull) return "";
            if (c.IsString) return c.Str ?? "";
            if (c.IsArray)
            {
                var sb = new StringBuilder();
                foreach (var part in c.Arr)
                {
                    if (part == null) continue;
                    if (part.IsString) { sb.Append(part.Str); continue; }
                    string type = part.GetString("type", "text");
                    if (type == "text" || type == "output_text") sb.Append(part.GetString("text", ""));
                }
                return sb.ToString();
            }
            return c.AsString("") ?? "";
        }

        // Reasoning is never shown: drop <think> blocks and anything before a dangling </think>.
        public static string StripThinking(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            s = ThinkBlock.Replace(s, "");
            var m = ThinkClose.Match(s);
            Match last = null;
            while (m.Success) { last = m; m = m.NextMatch(); }
            if (last != null) s = s.Substring(last.Index + last.Length);
            var open = Regex.Match(s, @"<\s*(think|thinking|reasoning|analysis)\s*>", RegexOptions.IgnoreCase);
            if (open.Success) s = s.Substring(0, open.Index); // incomplete private block must never leak
            return s.Trim();
        }

        static string ErrorMessage(JsonValue j)
        {
            if (j == null) return null;
            var e = j["error"];
            if (e == null) return j.GetString("message") ?? j.GetString("detail");
            if (e.IsString) return e.Str;
            string msg = e.GetString("message");
            var raw = e["metadata"]?["raw"];
            if (raw != null && !raw.IsNull)
            {
                // Provider raw envelopes may contain private reasoning or signatures. Only
                // extract their explicit public error message; never expose the raw envelope.
                var nested = raw.IsString ? StrictJson.Parse(raw.Str) : raw;
                string detail = nested?["error"]?.GetString("message") ?? nested?.GetString("message");
                if (!string.IsNullOrEmpty(detail) && (msg == null || msg.Length < 40)) msg = (msg ?? "") + " " + detail;
            }
            return msg;
        }

        static void Fail(Parsed p, string error, bool retryable)
        {
            p.Response.Ok = false;
            p.Response.Error = error;
            p.Retryable = retryable;
        }

        // A provider's "retry in 20s" / "try again at …" stays next to the translated rate-limit text (autopilot backoff).
        static string WithRetryHint(string friendly, string providerMsg)
        {
            string hint = null;
            try { hint = AutopilotBackoff.HintPhrase(providerMsg, DateTime.UtcNow, AutopilotBackoff.LocalZone()); } catch (Exception) { }
            return string.IsNullOrEmpty(hint) ? friendly : friendly + " (" + RLog.Redact(hint) + ")";
        }

        // Plain-language error for an HTTP status + provider message.
        public static void MapError(Parsed p, int status, string providerMsg, bool openRouter)
        {
            p.Status = status;
            providerMsg = StripThinking(providerMsg);
            p.ProviderMessage = providerMsg ?? "";
            string m = (providerMsg ?? "").ToLowerInvariant();
            string detail = LlmText.Trunc(RLog.Redact(providerMsg ?? ""), 140);
            bool privacy = m.Contains("data policy") || m.Contains("zero data retention") || m.Contains("zdr");
            bool noTools = m.Contains("tool") && (m.Contains("support") || m.Contains("endpoints found"));
            bool badModel = m.Contains("not a valid model") || m.Contains("model not found") || m.Contains("no endpoints found") || m.Contains("does not exist");
            switch (status)
            {
                case 401: Fail(p, LlmText.Get(openRouter ? "Rimling.Llm.Err.KeyRejected" : "Rimling.Llm.Err.KeyRejectedCustom"), false); return;
                case 402: Fail(p, LlmText.Get(openRouter ? "Rimling.Llm.Err.NoCredits" : "Rimling.Llm.Err.NoCreditsCustom"), false); return;
                case 403: Fail(p, LlmText.Get("Rimling.Llm.Err.Forbidden", detail), true); return;
                case 408: Fail(p, LlmText.Get("Rimling.Llm.Err.Timeout"), true); return;
                case 413: Fail(p, LlmText.Get("Rimling.Llm.Err.TooLong"), true); return;
                case 429: Fail(p, WithRetryHint(LlmText.Get("Rimling.Llm.Err.RateLimited"), providerMsg), true); return;
            }
            if (status == 400 || status == 404 || status == 422)
            {
                if (privacy && openRouter) Fail(p, LlmText.Get("Rimling.Llm.Err.Privacy"), true);
                else if (noTools) Fail(p, LlmText.Get("Rimling.Llm.Err.NoToolSupport"), true);
                else if (badModel || status == 404) Fail(p, LlmText.Get("Rimling.Llm.Err.ModelUnavailable", status), true);
                else Fail(p, LlmText.Get("Rimling.Llm.Err.BadRequest", detail), true);
                return;
            }
            if (status >= 500) { Fail(p, LlmText.Get("Rimling.Llm.Err.ServerError", status), true); return; }
            Fail(p, LlmText.Get("Rimling.Llm.Err.Http", status, detail), true);
        }
    }
}
