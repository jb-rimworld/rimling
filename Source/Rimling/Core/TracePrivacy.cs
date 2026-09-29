using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Rimling.Core
{
    // Only normalized application events enter the trace. Never pass a raw provider envelope here.
    public static class TracePrivacy
    {
        static readonly HashSet<string> Events = Words("session_started session_ended trace_gap trace_error trace_retention system_prompt turn_start turn_end tool tool_started tool_issued model_input model_output cli_input cli_text cli_turn model_request http_request state_sample test_reset test_config mark orientation_start orientation_resume orientation_resume_blocked danger_pause turn_hint_pending turn_hint_delivered incident auto_undraft auto_speed outcome_check combat_ready patient_secured patient_status combat_abort combat_escalation combat_contact raid_start raid_end raid_end_revoked raid_spawn pawn_order pawn_order_status pawn_order_end pawn_order_followup goal_observed goal_status_changed operation_started operation_updated operation_finished wake_requested wake_fired operation_status operation agent_event agent_event_ack agent_event_overflow agent_event_delivered planning_advisory context_compacted wiki_lookup autopilot_backoff autopilot_backoff_end");
        static readonly HashSet<string> Fields = Words("t utc ev protocol schemaVersion seq generation tick gameDay runId saveLineageId sessionId parentSessionId saveName buildHash loadedMvid traceRoot turn turnId agentTurn round roundId requestId parentRequestId attempt callId toolCallId parentCallId actionId goalId orderId batch actor caller turnCaller internal dryRun tool args originalTool originalArgs normalizedArgs result data changes status error errorClass errorCode ok ms mutation changed phase kind cycle backend model modelRequested modelUsed effort requestedEffort effortSent deadlineSeconds maxActions maxRounds maxOutputTokens trigger historyMessages prompt snapshot chars text messages tools system instructions context inputTokens outputTokens cachedTokens inTokens outTokens usage costUsd costKnown toolCalls timedOut cancelled cancelReason outcome seconds rounds actions usedFallback dangerRevision label pawns telemetry pawn name sinceRunSeconds sinceRunTicks runningTicks bleeding settings toolCount allowCheats environment settingsHashes saveHash fixtureHash textHash parent child ammo count combatCommands revision adoptedPause established resumeDeadline reason usefulGameActions afterSeconds heldSeconds owner incident target map phase signal threatIds why durationSeconds durationTicks quietTicks raid colonist enemy distance cause points fairPoints spawned rngBefore rngAfterIncident seed droppedEvents droppedBytes pendingEvents activeTurn activeCycle source oldStatus newStatus expected observed completed total failed unresolved lastError storageFallback bytes segmentIndex removedSegments removedLineages visibility inputVisibility sessionResumed messageCount toolCount stopReason latencyMs policy allowed disposition resultStatus nativeStatus elapsedMs hash errorDetail elapsedSeconds metadata content cli depth operation change event incoming_kind purpose gameBuild summary growingCells planningLimit removedMessages result_id estimatedTokens targetTokens wiki_calls cache_hit scope query hint schema streaming state deadlineReached afterHoldSeconds speed clockSource clockSampledUtc untended inBed dead needsTend untilUtc step");
        static readonly HashSet<string> SecretFields = Words("authorization proxyauthorization apikey openrouterkey customtextkey customsttkey customttskey clicompatkey accesstoken refreshtoken token agenttoken password secret cookie setcookie credentials headers");
        static readonly Regex ThoughtBlocks = new Regex(@"<(think|thinking|analysis|reasoning)\b[^>]*>[\s\S]*?(?:</\1\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static HashSet<string> Words(string words) => new HashSet<string>(words.Split(' '), StringComparer.OrdinalIgnoreCase);
        static string Compact(string value) => (value ?? "").Replace("_", "").Replace("-", "").ToLowerInvariant();
        static bool Private(string key)
        {
            string k = Compact(key);
            return k.Contains("reasoning") || k.Contains("thinking") || k.Contains("analysis") || k.Contains("signature") || k.Contains("encrypted") || k.StartsWith("raw") || k.Contains("envelope") || k == "providerresponse";
        }
        public static bool AllowsEvent(string kind) => kind != null && Events.Contains(kind);
        public static JsonValue CleanEvent(string kind, JsonValue source, Func<string, string> redact)
        {
            if (!AllowsEvent(kind) || source == null || !source.IsObject) return null;
            var output = JsonValue.NewObject();
            var omitted = JsonValue.NewArray();
            foreach (var pair in source.Obj)
                if (Fields.Contains(pair.Key) && !Private(pair.Key))
                {
                    var value = Clean(pair.Value, redact, 0);
                    if (value != null) output[pair.Key] = value;
                }
                else if (!Private(pair.Key)) omitted.Add(JsonValue.Of(pair.Key));
            if (omitted.Count > 0) output["schemaOmittedFields"] = omitted;
            output.Set("ev", kind);
            return output;
        }
        static JsonValue Clean(JsonValue value, Func<string, string> redact, int depth)
        {
            if (value == null) return new JsonValue();
            // Fail closed on pathological nested input, without copying any omitted payload.
            if (depth > 64) return JsonValue.Of("[trace: nesting omitted]");
            if (value.IsObject)
            {
                string type = value.GetString("type") ?? "";
                string role = value.GetString("role") ?? "";
                string channel = value.GetString("channel") ?? "";
                if (Private(type) || Private(role) || Private(channel)) return null;
                var result = JsonValue.NewObject();
                foreach (var pair in value.Obj)
                {
                    if (Private(pair.Key)) continue;
                    if (SecretFields.Contains(Compact(pair.Key))) { result.Set(pair.Key, "[redacted]"); continue; }
                    var item = Clean(pair.Value, redact, depth + 1);
                    if (item != null) result[pair.Key] = item;
                }
                return result;
            }
            if (value.IsArray)
            {
                var result = JsonValue.NewArray();
                foreach (var item in value.Arr) { var clean = Clean(item, redact, depth + 1); if (clean != null) result.Add(clean); }
                return result;
            }
            if (value.Type == JsonType.String)
            {
                string text = value.Str ?? "";
                string trim = text.TrimStart();
                // Legacy tool results/arguments sometimes contain JSON encoded inside a string.
                if (trim.StartsWith("{") || trim.StartsWith("["))
                {
                    var encoded = StrictJson.Parse(text);
                    if (encoded != null)
                    {
                        var clean = Clean(encoded, redact, depth + 1);
                        return JsonValue.Of(clean?.ToJson() ?? "[trace: private content omitted]");
                    }
                }
                text = ThoughtBlocks.Replace(text, "[trace: private content omitted]");
                return JsonValue.Of(redact != null ? redact(text) : text);
            }
            return value;
        }
    }
}
