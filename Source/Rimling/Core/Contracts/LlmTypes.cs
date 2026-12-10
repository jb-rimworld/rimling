using System.Collections.Generic;
using System.Threading;

namespace Rimling.Core
{
    // FromText: the model wrote this call into its answer instead of returning a structured call (Llm/TextToolCalls,
    // local models without tool support in their template). RawText is that written call (on the first call of a written
    // block only); the wire code sends such calls and their results back as plain text, which every chat template accepts.
    public sealed class LlmToolCall { public string Id; public string Name; public string ArgumentsJson; public bool FromText; public string RawText; }

    // An image for the model (e.g. an in-game screenshot). Base64 WITHOUT the "data:" prefix.
    public sealed class LlmImage
    {
        public string MimeType = "image/png";   // image/png | image/jpeg | image/webp
        public string Base64;
        public int Width, Height;

        public string DataUrl => "data:" + (string.IsNullOrEmpty(MimeType) ? "image/png" : MimeType) + ";base64," + (Base64 ?? "");
        public int ApproxBytes => Base64 == null ? 0 : Base64.Length / 4 * 3;
        public bool IsValid => !string.IsNullOrEmpty(Base64);

        public static LlmImage FromBytes(byte[] data, string mimeType, int width, int height) =>
            new LlmImage { MimeType = string.IsNullOrEmpty(mimeType) ? "image/png" : mimeType, Base64 = data == null ? "" : System.Convert.ToBase64String(data), Width = width, Height = height };
    }

    public sealed class LlmMessage
    {
        public string Role;                  // system | user | assistant | tool
        public string Content;
        public List<LlmToolCall> ToolCalls;  // assistant only
        public string ToolCallId;            // tool only
        public string Name;                  // tool only (function name)
        // Optional images (null = none). Allowed on user messages and on tool messages (a tool's ToolResult.Images).
        // Backends that cannot attach images to a tool message send them in a synthetic user message right after the
        // tool results; backends/models without image input drop them and say so in text.
        public List<LlmImage> Images;

        public bool HasImages => Images != null && Images.Count > 0;

        public static LlmMessage System(string c) => new LlmMessage { Role = "system", Content = c };
        public static LlmMessage User(string c) => new LlmMessage { Role = "user", Content = c };
        public static LlmMessage UserWithImages(string c, List<LlmImage> images) => new LlmMessage { Role = "user", Content = c, Images = images };
        public static LlmMessage Assistant(string c, List<LlmToolCall> calls = null) => new LlmMessage { Role = "assistant", Content = c, ToolCalls = calls };
        public static LlmMessage Tool(string id, string name, string c) => new LlmMessage { Role = "tool", ToolCallId = id, Name = name, Content = c };
        public static LlmMessage ToolWithImages(string id, string name, string c, List<LlmImage> images) => new LlmMessage { Role = "tool", ToolCallId = id, Name = name, Content = c, Images = images };

        // Copy with its own lists (the image objects themselves are shared; treat them as immutable).
        public LlmMessage Clone() => new LlmMessage
        {
            Role = Role,
            Content = Content,
            ToolCalls = ToolCalls != null ? new List<LlmToolCall>(ToolCalls) : null,
            ToolCallId = ToolCallId,
            Name = Name,
            Images = Images != null ? new List<LlmImage>(Images) : null
        };
    }

    public sealed class LlmRequest
    {
        public string Model;                 // null = backend default
        public List<LlmMessage> Messages = new List<LlmMessage>();
        public List<ToolDef> Tools = new List<ToolDef>();
        public float Temperature = 0.7f;
        public int MaxTokens = 1200;
        public int ProtectedMessageCount;     // system + original task/context; compaction never removes these
        public string RequestId;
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
        public string FinishReason;
        public bool ContinuationRequired;    // complete public text, but provider stopped at output limit
        public string SessionId;             // CLI backends
        public string TextToolCallFormat;    // non-null: the tool calls were written as text and recognised (TextToolCalls)
    }

    public interface ILlmSteerable
    {
        bool TrySteer(string text);  // nonblocking submission; never starts a second turn
    }

    public interface ILlmBackend
    {
        string Id { get; }                   // openrouter | custom | claude_code | codex | agy
        string DisplayName { get; }
        bool IsReady(out string whyNot);
        // true: backend runs its own tool loop against our MCP server (CLI backends).
        bool DrivesToolsItself { get; }
        // true: every call costs money on the player's account (API key), so spending caps apply. OpenRouter/custom
        // keys always; CLI backends only when they talk to a pay-per-use API instead of a flat subscription.
        bool BillsPerUse { get; }
        // WORKER THREAD, blocking. For DrivesToolsItself backends, Messages contains
        // [system, ...history..., user] and the backend handles session continuity itself.
        LlmResponse Complete(LlmRequest req);
        void Reset();                        // drop session/conversation state (e.g. new game)
        void Shutdown();                     // kill child processes
    }
}
