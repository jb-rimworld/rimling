using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Rimling.Core
{
    public static class ObservationFingerprint
    {
        // Audit/transport freshness is not new gameplay evidence. Actual job/object IDs, state,
        // game generation and danger revisions remain significant. Do not strip generic "time"
        // fields (a due time, season or remaining medical time can change the decision).
        static readonly HashSet<string> VolatileFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "observedTick", "observed_tick", "gameTick", "game_tick", "ticksGame", "snapshotTick", "capturedTick",
            "tick", "currentTick", "checkedTick", "lastObservedTick", "updatedTick", "updated_tick", "nextCheckTick", "next_check_tick", "checks",
            "utc", "timestamp", "sequence", "requestId", "request_id", "toolCallId", "call_id", "callId",
            "result_id", "resultRef", "actionLogId", "elapsedMs", "latencyMs", "durationMs", "capturedAt"
        };
        public static string Hash(string text)
        {
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? "")));
        }
        public static string Content(string text)
        {
            var parsed = StrictJson.Parse(text);
            return Hash(parsed == null ? text : Stable(parsed).ToJson());
        }
        public static string Result(ToolResult result) => Content(JsonValue.NewObject().Set("ok", result?.Ok == true)
            .Set("status", result?.Status).Set("error", result?.Error).Set("result", result?.Text).Set("data", result?.Data).ToJson());
        static JsonValue Stable(JsonValue value)
        {
            if (value == null) return JsonValue.Null();
            if (value.IsObject)
            {
                var o = JsonValue.NewObject();
                foreach (var key in value.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    if (!VolatileFields.Contains(key)) o[key] = Stable(value[key]);
                return o;
            }
            if (value.IsArray) { var a = JsonValue.NewArray(); foreach (var item in value.Arr) a.Add(Stable(item)); return a; }
            return value;
        }
    }
}
