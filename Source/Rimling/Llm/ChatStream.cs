using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Rimling.Core;

namespace Rimling.Llm
{
    // SSE assembly is intentionally separate from execution. No incomplete tool arguments ever escape this class.
    public sealed class ChatStream
    {
        readonly StringBuilder frame = new StringBuilder(), content = new StringBuilder();
        readonly SortedDictionary<int, JsonValue> calls = new SortedDictionary<int, JsonValue>();
        readonly SortedDictionary<int, JsonValue> reasoning = new SortedDictionary<int, JsonValue>();
        JsonValue usage;
        string model, id, finish;
        public bool Done { get; private set; }
        public int ProgressVersion { get; private set; }
        public bool HasProgress => ProgressVersion > 0;
        public string Error { get; private set; }
        int characters;

        public void Line(string line)
        {
            if (line == null) return;
            characters += line.Length;
            if (characters > 4 * 1024 * 1024) { Error = "Stream exceeded 4 MiB limit."; return; }
            if (line.Length == 0)
            {
                if (frame.Length > 0) { Event(frame.ToString()); frame.Clear(); }
                return;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) return; // SSE comments / event / id
            if (frame.Length > 0) frame.Append('\n');
            string value = line.Substring(5); if (value.StartsWith(" ")) value = value.Substring(1);
            frame.Append(value);
        }
        void Event(string data)
        {
            if (Done) { Error = "Data after stream completion."; return; }
            if (data.Trim() == "[DONE]") { Done = true; return; }
            var chunk = StrictJson.Parse(data);
            if (chunk == null || !chunk.IsObject) { Error = "Invalid SSE JSON."; return; }
            id = chunk.GetString("id", id); model = chunk.GetString("model", model);
            if (chunk["usage"] != null) usage = chunk["usage"];
            if (chunk["error"] != null) { Error = "Provider stream error: " + RLog.Redact(chunk["error"].ToJson()); return; }
            var choice = chunk["choices"]?[0];
            if (choice == null) return; // accounting-only frame
            if (choice.GetInt("index", 0) != 0) { Error = "Multiple stream choices are unsupported."; return; }
            string end = choice.GetString("finish_reason");
            if (!string.IsNullOrEmpty(end))
            {
                if (finish != null && end != finish) { Error = "Conflicting stream finish reasons."; return; }
                finish = end;
            }
            var delta = choice["delta"];
            string text = delta?.GetString("content");
            if (!string.IsNullOrEmpty(text)) { content.Append(text); ProgressVersion++; }
            if (!string.IsNullOrEmpty(delta?.GetString("reasoning"))) ProgressVersion++;
            var rd = delta?["reasoning_details"];
            if (rd?.IsArray == true)
                foreach (var item in rd.Arr)
                {
                    int index = item.GetInt("index", reasoning.Count);
                    if (!reasoning.TryGetValue(index, out var old)) reasoning[index] = old = JsonValue.NewObject();
                    foreach (var kv in item.Obj)
                    {
                        bool fragment = kv.Key == "text" || kv.Key == "summary" || kv.Key == "data" || kv.Key == "signature";
                        old[kv.Key] = fragment && old.Has(kv.Key) ? JsonValue.Of(old.GetString(kv.Key, "") + kv.Value.AsString()) : kv.Value;
                    }
                    ProgressVersion++;
                }
            var toolCalls = delta?["tool_calls"];
            if (toolCalls?.IsArray != true) return;
            foreach (var part in toolCalls.Arr)
            {
                int index = part.GetInt("index", -1);
                if (index < 0 || index > 127) { Error = "Invalid tool-call stream index."; return; }
                if (!calls.TryGetValue(index, out var call)) calls[index] = call = JsonValue.NewObject().Set("type", "function").Set("function", JsonValue.NewObject());
                string callId = part.GetString("id"); if (!string.IsNullOrEmpty(callId)) call.Set("id", callId);
                var fn = part["function"];
                foreach (string key in new[] { "name", "arguments" })
                {
                    string fragment = fn?.GetString(key);
                    if (fragment != null) call["function"].Set(key, call["function"].GetString(key, "") + fragment);
                }
                ProgressVersion++;
            }
        }
        public string Finish()
        {
            if (Error != null) throw new InvalidOperationException(Error);
            if (!Done || string.IsNullOrEmpty(finish)) throw new InvalidOperationException("Incomplete stream; no tools will execute.");
            if (finish == "error") throw new InvalidOperationException("Provider ended stream with an error.");
            var message = JsonValue.NewObject().Set("role", "assistant").Set("content", content.ToString());
            if (calls.Count > 0 && finish == "length")
            {
                // Preserve finish_reason and accounting for a larger-budget retry, but release no
                // partial arguments or prose that could be mistaken for completed work.
                calls.Clear(); message.Set("content", "");
            }
            if (calls.Count > 0)
            {
                if (finish != "tool_calls" && finish != "stop") throw new InvalidOperationException("Tool stream truncated; no tools will execute.");
                var ids = new HashSet<string>(); var arr = JsonValue.NewArray();
                foreach (var c in calls.Values)
                {
                    string callId = c.GetString("id"), name = c["function"].GetString("name");
                    var args = StrictJson.Parse(c["function"].GetString("arguments"));
                    if (string.IsNullOrEmpty(callId) || !ids.Add(callId) || string.IsNullOrWhiteSpace(name) || args?.IsObject != true)
                        throw new InvalidOperationException("Invalid or duplicate completed tool call; no tools will execute.");
                    arr.Add(c);
                }
                message["tool_calls"] = arr;
            }
            if (reasoning.Count > 0) { var arr = JsonValue.NewArray(); foreach (var r in reasoning.Values) arr.Add(r); message["reasoning_details"] = arr; }
            var choices = JsonValue.NewArray(); choices.Add(JsonValue.NewObject().Set("index", 0).Set("message", message).Set("finish_reason", finish));
            var result = JsonValue.NewObject().Set("id", id ?? "").Set("model", model ?? "").Set("choices", choices);
            if (usage != null) result["usage"] = usage;
            return result.ToJson();
        }
        // Failure accounting may survive a disconnect; deliberately contains no text or tool calls.
        public string AccountingOnly() => JsonValue.NewObject().Set("id", id ?? "").Set("model", model ?? "").Set("usage", usage).ToJson();
    }
}
