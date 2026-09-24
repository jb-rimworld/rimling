using System.Collections.Generic;
using System.Threading;

namespace Rimling.Core
{
    public sealed class LlmToolCall { public string Id; public string Name; public string ArgumentsJson; }

    public sealed class LlmMessage
    {
        public string Role;                  // system | user | assistant | tool
        public string Content;
        public List<LlmToolCall> ToolCalls;  // assistant only
        public string ToolCallId;            // tool only
        public string Name;                  // tool only (function name)
        public static LlmMessage System(string c) => new LlmMessage { Role = "system", Content = c };
        public static LlmMessage User(string c) => new LlmMessage { Role = "user", Content = c };
        public static LlmMessage Assistant(string c, List<LlmToolCall> calls = null) => new LlmMessage { Role = "assistant", Content = c, ToolCalls = calls };
        public static LlmMessage Tool(string id, string name, string c) => new LlmMessage { Role = "tool", ToolCallId = id, Name = name, Content = c };
    }

    public sealed class LlmRequest
    {
        public string Model;                 // null = backend default
        public List<LlmMessage> Messages = new List<LlmMessage>();
        public List<ToolDef> Tools = new List<ToolDef>();
        public float Temperature = 0.7f;
        public int MaxTokens = 1200;
        public string ReasoningEffort;       // null | low | medium | high
        public string Purpose = "chat";      // chat | wake | autopilot | probe (for logs/caps)
        public CancellationToken Cancel;
    }

    public sealed class LlmResponse
    {
        public bool Ok;
        public string Error;
        public string Text;
        public List<LlmToolCall> ToolCalls = new List<LlmToolCall>();
        public int InputTokens, OutputTokens, CachedTokens;
        public double CostUsd;               // real cost when the provider reports it, else estimate, else 0
        public bool CostIsEstimate;
        public string ModelUsed;
        public double LatencyMs;
        public string SessionId;             // CLI backends
    }

    public interface ILlmBackend
    {
        string Id { get; }                   // openrouter | custom | claude_code | codex | agy
        string DisplayName { get; }
        bool IsReady(out string whyNot);
        // true: backend runs its own tool loop against our MCP server (CLI backends).
        bool DrivesToolsItself { get; }
        // WORKER THREAD, blocking. For DrivesToolsItself backends, Messages contains
        // [system, ...history..., user] and the backend handles session continuity itself.
        LlmResponse Complete(LlmRequest req);
        void Reset();                        // drop session/conversation state (e.g. new game)
        void Shutdown();                     // kill child processes
    }
}
