using System;
using System.Collections.Generic;
using System.Text;

namespace Rimling.Core
{
    // Deterministic evidence compaction, not invented prose or a private reasoning summary.
    // Original task/system messages and newest call/result transactions are protected. Complete
    // public evidence is retrievable through get_tool_result for this game generation.
    public static class ContextBudget
    {
        public static int Estimate(string text) => string.IsNullOrEmpty(text) ? 0 : (Encoding.UTF8.GetByteCount(text) + 2) / 3;

        public static int EstimateMessages(IList<LlmMessage> messages)
        {
            long n = 0;
            if (messages != null) foreach (var m in messages)
            {
                if (m == null) continue;
                n += 12 + Estimate(m.Content);
                if (m.ToolCalls != null) foreach (var c in m.ToolCalls) n += 20 + Estimate(c.Name) + Estimate(c.ArgumentsJson);
                if (m.Images != null) n += m.Images.Count * 2048L;
            }
            return (int)Math.Min(int.MaxValue, n);
        }

        public static int ToolTokens(IList<ToolDef> tools)
        {
            int n = 0;
            if (tools != null) foreach (var t in tools) if (t != null) n += 24 + Estimate(t.Name) + Estimate(t.Description) + Estimate(t.ParametersSchema);
            return n;
        }

        public static int OutputAllowance(int requested, int providerMaximum, int contextLength)
        {
            int n = Math.Max(16, requested);
            if (providerMaximum > 0) n = Math.Min(n, providerMaximum);
            // Leave meaningful input room when output/context share one provider window.
            if (contextLength > 0) n = Math.Min(n, Math.Max(16, contextLength / 2));
            return n;
        }

        // The effort profile's ContextTokens is a soft target: older exchanges are compacted toward it, but input
        // that cannot shrink further (protected task/history plus the newest exchanges) is only refused when it
        // exceeds the model's real input window (hard limit; unknown window = no Rimling-side ceiling). aggressive:
        // the provider reported an overflow, so half the current input becomes the hard limit as well.
        public static bool Prepare(LlmRequest req, int contextLength, int outputTokens, out string error, bool aggressive = false)
        {
            error = null;
            var profile = EffortProfile.For(req.ReasoningEffort);
            int tools = ToolTokens(req.Tools);
            int hard = contextLength > 0 ? Math.Max(512, contextLength - outputTokens - Math.Max(2048, contextLength / 10)) - tools : int.MaxValue;
            int target = Math.Min(profile.ContextTokens - tools, hard);
            if (aggressive) hard = target = Math.Min(target, EstimateMessages(req.Messages) / 2);
            if (EstimateMessages(req.Messages) <= target) return true;
            var messages = req.Messages;
            int first = Math.Max(1, Math.Min(req.ProtectedMessageCount, messages.Count));
            int cut = -1;
            // Preserve at least the newest four messages; never cut inside assistant-tool transactions.
            for (int i = first + 1; i <= messages.Count - 4; i++)
                if (messages[i].Role != "tool" && !UnansweredAt(messages, i)) cut = i;
            if (cut <= first)
            {
                if (EstimateMessages(messages) <= hard) return true;
                error = "context_limit: protected task and recent evidence exceed this model's input window; narrow the query or use a larger-context model. No task or pending tool result was discarded.";
                return false;
            }
            var archive = JsonValue.NewArray();
            var receipts = JsonValue.NewArray();
            for (int i = first; i < cut; i++)
            {
                var m = messages[i];
                archive.Add(PublicMessage(m));
                if (m.Role == "tool")
                {
                    var result = StrictJson.Parse(m.Content);
                    var receipt = JsonValue.NewObject().Set("tool", m.Name ?? "").Set("toolCallId", m.ToolCallId ?? "").Set("evidenceIndex", i - first);
                    if (result != null && result.IsObject)
                    {
                        foreach (string k in new[] { "ok", "changed", "status", "error", "errorClass", "result_id", "resultRef" })
                            if (result.Has(k)) receipt[k] = result[k];
                        var ids = JsonValue.NewObject(); CollectIdentifiers(result, "", ids); if (ids.Count > 0) receipt["identifiers"] = ids;
                        receipt.Set("summary", Short(result.GetString("result", ""), 360));
                    }
                    else receipt.Set("summary", Short(m.Content, 360));
                    receipts.Add(receipt);
                }
                else if (!string.IsNullOrEmpty(m.Content))
                    receipts.Add(JsonValue.NewObject().Set("role", m.Role).Set("evidenceIndex", i - first).Set("summary", Short(m.Content, 240)));
            }
            string evidence = ToolResultPages.Store(archive);
            var summary = JsonValue.NewObject().Set("kind", "compacted_public_evidence").Set("result_id", evidence)
                .Set("instructions", "Earlier complete exchanges were compacted. Retrieve exact messages with get_tool_result(result_id) when needed; evidenceIndex is the archive array index. Old observations are not proof of current state. Reobserve if evidence expired. Preserve all outstanding colony_tasks and their outcome checks.")
                .Set("observations", receipts);
            var compact = LlmMessage.User(summary.ToJson());
            messages.RemoveRange(first, cut - first);
            messages.Insert(first, compact);
            SessionLog.Write("context_compacted", o => o.Set("removedMessages", archive.Count).Set("result_id", evidence).Set("estimatedTokens", EstimateMessages(messages)).Set("targetTokens", target));
            if (EstimateMessages(messages) > target)
            {
                // The exact archive remains available. Keep a bounded selection of receipts plus
                // its retrieval pointer, never slice JSON or the original user task.
                var last = JsonValue.NewArray();
                for (int i = Math.Max(0, receipts.Count - 8); i < receipts.Count; i++) last.Add(receipts[i]);
                summary["observations"] = last;
                summary.Set("omittedReceipts", Math.Max(0, receipts.Count - 8));
                compact.Content = summary.ToJson();
            }
            if (EstimateMessages(messages) <= hard) return true;
            error = "context_limit: protected input and newest complete exchanges remain too large after evidence compaction; use narrower paginated results or a larger-context model.";
            return false;
        }

        static bool UnansweredAt(IList<LlmMessage> list, int boundary)
        {
            var pending = new HashSet<string>();
            for (int i = 0; i < boundary; i++)
            {
                var m = list[i];
                if (m.ToolCalls != null) foreach (var c in m.ToolCalls) pending.Add(c.Id ?? "");
                if (m.Role == "tool") pending.Remove(m.ToolCallId ?? "");
            }
            return pending.Count != 0;
        }

        public static JsonValue PublicMessage(LlmMessage m)
        {
            var o = JsonValue.NewObject().Set("role", m.Role ?? "user").Set("content", m.Content ?? "");
            if (m.ToolCallId != null) o.Set("tool_call_id", m.ToolCallId);
            if (m.Name != null) o.Set("name", m.Name);
            if (m.ToolCalls != null)
            {
                var calls = JsonValue.NewArray();
                foreach (var c in m.ToolCalls) calls.Add(JsonValue.NewObject().Set("id", c.Id).Set("name", c.Name).Set("arguments", c.ArgumentsJson));
                o["tool_calls"] = calls;
            }
            if (m.Images != null) o.Set("imageCount", m.Images.Count); // binary payloads are not text/context estimates
            return o;
        }

        static void CollectIdentifiers(JsonValue value, string path, JsonValue into)
        {
            if (value?.IsObject == true) foreach (var kv in value.Obj)
            {
                string p = path.Length == 0 ? kv.Key : path + "." + kv.Key;
                string k = kv.Key.ToLowerInvariant();
                if ((k.EndsWith("id") || k.EndsWith("_id") || k.EndsWith("ref")) && !kv.Value.IsObject && !kv.Value.IsArray) into[p] = kv.Value;
                else CollectIdentifiers(kv.Value, p, into);
            }
            else if (value?.IsArray == true) for (int i = 0; i < value.Count; i++) CollectIdentifiers(value[i], path + "[" + i + "]", into);
        }
        static string Short(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s ?? "" : s.Substring(0, n) + "…";
    }
}
