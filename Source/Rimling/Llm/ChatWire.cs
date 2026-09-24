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
        static readonly Regex ThinkBlock = new Regex(@"<\s*(think|thinking|reasoning)\s*>[\s\S]*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ThinkClose = new Regex(@"<\s*/\s*(think|thinking|reasoning)\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---------- request ----------
        public static JsonValue BuildMessages(List<LlmMessage> input, Func<string, JsonValue> reasoningFor)
        {
            var arr = JsonValue.NewArray();
            foreach (var m in Sanitize(input))
            {
                var o = JsonValue.NewObject();
                string role = string.IsNullOrEmpty(m.Role) ? "user" : m.Role;
                o.Set("role", role);
                if (role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0)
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
                    o.Set("content", string.IsNullOrEmpty(m.Content) ? "(no output)" : m.Content);
                }
                else o.Set("content", m.Content ?? "");
                arr.Add(o);
            }
            return arr;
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
                    .Set("parameters", Schema(t.ParametersSchema));
                arr.Add(JsonValue.NewObject().Set("type", "function").Set("function", fn));
            }
            return arr;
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
                if (schemaCache.Count > 500) schemaCache.Clear();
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
                if (http.Error == "cancelled") Fail(p, LlmText.Get("Rimling.Llm.Err.Cancelled"), false);
                else if (http.Error.StartsWith("timeout", StringComparison.Ordinal)) Fail(p, LlmText.Get("Rimling.Llm.Err.Timeout"), true);
                else Fail(p, LlmText.Get("Rimling.Llm.Err.Network", LlmText.Trunc(RLog.Redact(http.Error), 120)), false);
                return p;
            }
            var j = JsonValue.Parse(http.Body);
            if (!http.Ok)
            {
                MapError(p, http.Status, ErrorMessage(j) ?? LlmText.Trunc(http.Body, 160), openRouter);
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
                string rs = raw.IsString ? raw.Str : raw.ToJson();
                if (!string.IsNullOrEmpty(rs) && (msg == null || msg.Length < 40)) msg = (msg ?? "") + " " + rs;
            }
            return msg;
        }

        static void Fail(Parsed p, string error, bool retryable)
        {
            p.Response.Ok = false;
            p.Response.Error = error;
            p.Retryable = retryable;
        }

        // Plain-language error for an HTTP status + provider message.
        public static void MapError(Parsed p, int status, string providerMsg, bool openRouter)
        {
            p.Status = status;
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
                case 429: Fail(p, LlmText.Get("Rimling.Llm.Err.RateLimited"), true); return;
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
