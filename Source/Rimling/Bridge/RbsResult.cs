using Rimling.Core;

namespace Rimling.Bridge
{
    // Outcome of one RimBridgeServer tool call, already converted to Rimling's JsonValue.
    public sealed class RbsResult
    {
        public bool Ok;
        public string ErrorCode;       // unavailable | not_ready | busy | timeout | failed | wrong_thread
        public string Error;           // English, model-facing
        public JsonValue Payload;      // tool payload (may be null)
        public string OperationId;
        public string Status;          // RBS operation status (completed, failed, ...)

        public static RbsResult Fail(string code, string message) => new RbsResult { Ok = false, ErrorCode = code, Error = message };

        // Maps the bridge outcome onto a Rimling ToolResult failure.
        public ToolResult ToToolFailure(string prefix = null)
        {
            string code = ErrorCode == "timeout" || ErrorCode == "not_ready" || ErrorCode == "busy" || ErrorCode == "unavailable" ? "unavailable" : "failed";
            string msg = string.IsNullOrEmpty(prefix) ? (Error ?? "RimBridgeServer call failed.") : prefix + (Error ?? "RimBridgeServer call failed.");
            return ToolResult.Fail(code, msg);
        }
    }
}
