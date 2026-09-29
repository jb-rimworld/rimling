using Rimling.Core;
using Rimling.Llm;
using Rimling.Cli;

static class Tests
{
    static int count;
    static void Check(bool value, string name) { if (!value) throw new Exception(name); count++; }
    static ChatWire.Parsed Parse(string content, string finish, string calls = "") => ChatWire.Parse(new HttpResult
    { Status = 200, Body = "{\"choices\":[{\"finish_reason\":\"" + finish + "\",\"message\":{\"content\":" + JsonValue.Of(content).ToJson() + calls + "}}]}" }, true);
    static void Main()
    {
        var settings = new RimlingSettings { agentEffort = "high" };
        Check(EffortProfile.ForSettings(settings).Level == "high", "shared effort respected");
        settings.billingPath = BillingPath.Cli; settings.cliEffort = "max";
        Check(EffortProfile.ForSettings(settings).Level == "max", "explicit CLI effort preserved");
        Check(EffortProfile.For("max").ContextTokens > EffortProfile.For("low").ContextTokens, "effort scales context");
        Check(EffortProfile.For("max").HistoryTurns > EffortProfile.For("low").HistoryTurns && EffortProfile.For("max").HistoryTurns <= 120, "history depth follows effort and save retention");
        Check(new[] { "low", "medium", "high", "max", "ultra" }.All(l => EffortProfile.For(l).WakeIntervalSeconds >= EffortProfile.MinWakeIntervalSeconds), "periodic cadence never below 20 s");
        Check(ContextBudget.OutputAllowance(32768, 8192, 65536) == 8192, "provider output limit respected");
        Check(ContextBudget.OutputAllowance(32768, 0, 16000) == 8000, "shared context retains input room");
        var codexLow = new CliSessionSpec { Exe = "codex", Model = "model", Effort = "low", SessionEffort = "", McpUrl = "local", McpToken = "token" };
        var codexHigh = new CliSessionSpec { Exe = "codex", Model = "model", Effort = "high", SessionEffort = "", McpUrl = "local", McpToken = "token" };
        Check(codexLow.Signature == codexHigh.Signature, "Codex effort preserves native process/thread");
        codexLow.SessionEffort = "low"; codexHigh.SessionEffort = "high";
        Check(codexLow.Signature != codexHigh.Signature && codexLow.ConversationKey == codexHigh.ConversationKey, "start-only option restarts transport with resume-compatible conversation");

        var cut = Parse("unfinished", "length");
        Check(cut.Response.Ok && cut.Response.ContinuationRequired, "nonempty length is continuation not completion");
        var cutTool = Parse("", "length", ",\"tool_calls\":[{\"id\":\"a\",\"function\":{\"name\":\"build\",\"arguments\":\"{}\"}}]");
        Check(!cutTool.Response.Ok && cutTool.Response.ToolCalls.Count == 0, "nonstream truncated tool call never executes");
        var stream = new ChatStream();
        stream.Line("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"x\",\"function\":{\"name\":\"build\",\"arguments\":\"{\\\"x\\\":\"}}]},\"finish_reason\":\"length\"}],\"usage\":{\"cost\":0.1}}"); stream.Line(""); stream.Line("data: [DONE]"); stream.Line("");
        var streamed = ChatWire.Parse(new HttpResult { Status = 200, Body = stream.Finish() }, true);
        Check(!streamed.Response.Ok && streamed.Response.ToolCalls.Count == 0 && streamed.FinishReason == "length" && streamed.Response.CostUsd == .1, "stream cutoff retains accounting/end reason without partial tools");
        Check(ChatWire.StripThinking("Visible <think>secret unfinished") == "Visible", "dangling private block stripped");
        Check(ChatWire.StripThinking("<thinking>secret</thinking>Done") == "Done", "complete private block stripped");
        Check(ChatWire.StripThinking("<analysis>secret</analysis>Done") == "Done", "analysis tag stripped from public model text");
        var providerError = ChatWire.Parse(new HttpResult { Status = 400, Body = "{\"error\":{\"message\":\"bad input\",\"metadata\":{\"raw\":{\"message\":\"public detail\",\"reasoning_details\":[{\"text\":\"secret model thinking\"}]}}}}" }, true);
        Check(providerError.ProviderMessage.Contains("public detail") && !providerError.ProviderMessage.Contains("secret"), "provider error extracts public message without raw envelope");

        var turn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, int.MaxValue);
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state A"));
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state A"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "unchanged repeated read recognized");
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state B"));
        Check(turn.ConsecutiveRepeatedCalls == 0, "new read evidence resets stagnation without mutation");
        turn.RecordObservation("read", "{}", ToolResult.Fail("blocked", "same"));
        turn.RecordObservation("read", "{}", ToolResult.Fail("blocked", "same"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "unchanged failure recognized");
        Check(ObservationFingerprint.Content("{\"data\":{\"food\":10},\"gameTick\":1,\"result_id\":\"a\"}") ==
              ObservationFingerprint.Content("{\"result_id\":\"b\",\"gameTick\":999,\"data\":{\"food\":10}}"), "volatile ticks/result references do not disguise repeated evidence");
        turn.RecordObservation("repeat_order", "{}", ToolResult.Success("accepted"));
        turn.RecordObservation("repeat_order", "{}", ToolResult.Success("accepted"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "changed flag alone does not disguise unchanged repeated command evidence");
        Check(ObservationFingerprint.Content("{\"status\":\"blocked\",\"updatedTick\":5,\"nextCheckTick\":100,\"checks\":1}") ==
            ObservationFingerprint.Content("{\"status\":\"blocked\",\"updatedTick\":25,\"nextCheckTick\":125,\"checks\":2}"), "automatic task check metadata alone is not progress");
        Check(ObservationFingerprint.Content("{\"data\":{\"food\":10}}") != ObservationFingerprint.Content("{\"data\":{\"food\":9}}"), "substantive changed state remains new evidence");

        var req = new LlmRequest { ReasoningEffort = "low", ProtectedMessageCount = 2 };
        req.Messages.Add(LlmMessage.System("System must survive")); req.Messages.Add(LlmMessage.User("Player task and colony_tasks IDs must survive"));
        for (int i = 0; i < 45; i++)
        {
            req.Messages.Add(LlmMessage.Assistant("", new List<LlmToolCall> { new LlmToolCall { Id = "call-" + i, Name = "get_pawn", ArgumentsJson = "{\"id\":" + i + "}" } }));
            req.Messages.Add(LlmMessage.Tool("call-" + i, "get_pawn", JsonValue.NewObject().Set("ok", true).Set("status", "running").Set("result", new string('x', 5000)).Set("data", JsonValue.NewObject().Set("operation_id", "op-" + i)).ToJson()));
        }
        Check(ContextBudget.Prepare(req, 64000, 4096, out _), "45-round context compacts before window exhaustion");
        Check(req.Messages[0].Content == "System must survive" && req.Messages[1].Content.StartsWith("Player task"), "original instructions and task preserved");
        Check(req.Messages[req.Messages.Count - 1].ToolCallId == "call-44", "newest tool result preserved");
        var receipt = StrictJson.Parse(req.Messages[2].Content);
        Check(receipt?.GetString("result_id") != null && receipt["observations"].IsArray, "compaction produces valid retrievable evidence envelope");
        var archive = ToolResultPages.Read(JsonValue.NewObject().Set("result_id", receipt.GetString("result_id")).Set("path", "/1"));
        Check(archive.Ok && archive.Data["value"].GetString("content").Contains("op-0"), "full old tool output retrievable after compaction");
        var wire = ChatWire.BuildMessages(req.Messages, null);
        int calls = 0, results = 0;
        foreach (var m in wire.Arr) { calls += m["tool_calls"]?.Count ?? 0; if (m.GetString("role") == "tool") results++; }
        Check(calls == results, "no orphaned tool call/result pairs after compaction");
        var tooBig = new LlmRequest { ProtectedMessageCount = 2, Messages = new List<LlmMessage> { LlmMessage.System("rules"), LlmMessage.User(new string('z', 100000)) } };
        Check(!ContextBudget.Prepare(tooBig, 8000, 2000, out var error) && error.StartsWith("context_limit") && tooBig.Messages[1].Content.Length == 100000, "oversized protected input fails explicitly without silent deletion");
        var softTarget = new LlmRequest { ReasoningEffort = "low", ProtectedMessageCount = 2, Messages = new List<LlmMessage> { LlmMessage.System("rules"), LlmMessage.User(new string('z', 100000)) } };
        Check(ContextBudget.Prepare(softTarget, 200000, 4096, out var softError) && softError == null && softTarget.Messages[1].Content.Length == 100000, "effort context target is soft: protected input above it still fits the real window");
        Check(ContextBudget.Prepare(softTarget, 0, 4096, out _), "unknown provider window adds no Rimling-side hard ceiling");
        Check(EffortProfile.For("low").TurnBackstopSeconds == 900 && EffortProfile.For("max").TurnBackstopSeconds == 4 * EffortProfile.For("max").IdleSeconds, "CLI turn backstop is max(900 s, 4x idle)");
        foreach (var level in new[] { "low", "medium", "high", "max" })
            Check(EffortProfile.For(level).TurnBackstopSeconds > EffortProfile.For(level).IdleSeconds, "backstop exceeds idle limit at " + level);
        var busyTurn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 5);
        var silentTurn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 5);
        Thread.Sleep(80);
        busyTurn.NoteActivity();
        Check(busyTurn.MsSinceActivity < 60 && silentTurn.MsSinceActivity >= 70, "turn liveness is per turn: another turn's (or client's) tool calls never refresh a silent turn");
        string replay = CliPrompt.ComposeTurn("new", null, new List<LlmMessage> { LlmMessage.User(new string('a', 3000)), LlmMessage.Assistant(new string('b', 3000)) }, "", EffortProfile.For("high"));
        Check(replay.Contains(new string('a', 3000)) && replay.Contains(new string('b', 3000)), "fresh CLI replay no longer clips every message to 500 chars");
        string oversizeReplay = CliPrompt.ComposeTurn("Latest request stays intact", null, new List<LlmMessage> { LlmMessage.User(new string('z', 20000)) }, "", EffortProfile.For("low"));
        Check(oversizeReplay.Contains("result_id=") && oversizeReplay.EndsWith("Latest request stays intact"), "oversized CLI history is retrievable rather than silently dropped");
        Check(NativeOrderRules.Reconcile("accepted", true, false) == "in_progress", "native current job verifies running");
        Check(NativeOrderRules.Reconcile("in_progress", false, true) == "accepted", "rebound queued job stays pending");
        Check(NativeOrderRules.Reconcile("in_progress", false, false) == "unknown", "missing rebound job never invents completion");
        Check(NativeOrderRules.Reconcile("completed", false, false) == "completed", "recorded native end proof survives reload");
        Check(NativeOrderRules.EndStatus(true, false) == "completed" && NativeOrderRules.EndStatus(false, true) == "superseded" && NativeOrderRules.EndStatus(false, false) == "blocked", "native end conditions preserve distinct outcomes");
        Check(!NativeOrderRules.FollowUpAllowed(true, 4, 5, true) && !NativeOrderRules.FollowUpAllowed(false, 4, 4, true), "delayed follow-ups reject reload and different game");
        Check(!NativeOrderRules.FollowUpAllowed(true, 4, 4, false) && NativeOrderRules.FollowUpAllowed(true, 4, 4, true), "follow-up requires available pawn in original game");
        var limited = new ChatWire.Parsed(); ChatWire.MapError(limited, 429, "Rate limit exceeded. Please retry in 20s.", true);
        Check(!limited.Response.Ok && limited.Retryable && limited.Response.Error.StartsWith("Rimling.Llm.Err.RateLimited") && limited.Response.Error.Contains("(retry in 20s)"), "429 keeps the provider's retry hint for the autopilot backoff");
        var plain = new ChatWire.Parsed(); ChatWire.MapError(plain, 429, "Rate limit exceeded: free-models-per-day.", true);
        Check(plain.Response.Error == "Rimling.Llm.Err.RateLimited" && plain.Retryable, "429 without hint keeps the plain text; the backup model is still tried");
        Console.WriteLine(count + " runtime checks passed; no game process or provider calls.");
    }
}

namespace Rimling.Core
{
    public enum BillingPath { OpenRouter, Custom, Cli }
    public enum CliKind { Codex }
    public sealed class RimlingSettings { public string agentEffort, cliEffort; public BillingPath billingPath; public CliKind cliKind; public ToolTier maxTier; public bool allowDestructive; public string CliEffortFor(CliKind kind) => cliEffort; }
    public static class RimlingMod { public static RimlingSettings Settings = new RimlingSettings(); }
    public static class ToolRegistry { public static string SchemaWithReserved(ToolDef t) => t.ParametersSchema; }
    public static class RLog { public static string Redact(string s) => s; public static void Debug(string s) { } public static void Exception(string s, Exception e) { } }
    public static class SessionLog { public static void Write(string name, Action<JsonValue> fill) { } }
    public static class PlanBroker { public static void ReleaseTurn(AgentTurn t) { } }
    public static class MapContext { public static Verse.Map Current; public static Verse.Map Resolve(int id) => Current; }
    public class RimlingStartupAttribute : Attribute { public RimlingStartupAttribute(int n) { } }
    public static class GameWatcher { public static event Action GameChanged; }
    public sealed class HttpResult { public int Status; public string Body, Error; public double LatencyMs; public bool Ok => Status >= 200 && Status < 300 && Error == null; }
}
namespace Verse { public class Game { } public class Map { } public static class Current { public static Game Game; } }
namespace Rimling.Llm { public static class LlmText { public static string Get(string s, params object[] p) => s; public static string Trunc(string s, int n) => s; } }
