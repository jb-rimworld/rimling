using System.Net;
using System.Net.Sockets;
using Rimling.Core;
using Rimling.Llm;

static class Checks
{
    static int count;
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); count++; Console.WriteLine("PASS " + name); }
    static ChatStream Stream(params string[] frames)
    {
        var s = new ChatStream();
        foreach (string frame in frames) { s.Line("data: " + frame); s.Line(""); }
        return s;
    }
    static string Chunk(string delta, string finish = "null", string usage = "") => "{\"id\":\"gen-1\",\"model\":\"test-model\",\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":" + finish + "}]" + usage + "}";
    static bool Refuses(ChatStream stream) { try { stream.Finish(); return false; } catch (InvalidOperationException) { return true; } }
    static async Task<HttpResult> Wire(Func<HttpListenerResponse, Task> serve, CancellationToken token = default, int first = 1000, int idle = 1000)
    {
        var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); int port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        using var listener = new HttpListener(); string url = "http://127.0.0.1:" + port + "/"; listener.Prefixes.Add(url); listener.Start();
        var server = Task.Run(async () => { var c = await listener.GetContextAsync(); using var response = c.Response;
            response.ContentType = "text/event-stream"; response.SendChunked = true;
            try { await serve(response); } catch (HttpListenerException) { } catch (IOException) { } catch (ObjectDisposedException) { } });
        var result = await Task.Run(() => StreamingHttp.Post(url, "{}", null, token, 2000, first, idle, 4000));
        await server; return result;
    }
    static async Task Send(HttpListenerResponse r, string data) { var b = System.Text.Encoding.UTF8.GetBytes(data); await r.OutputStream.WriteAsync(b); await r.OutputStream.FlushAsync(); }
    static async Task Main()
    {
        foreach (string bad in new[] { "{\"x\":", "{\"x\":1", "{\"x\":1}garbage", "{\"x\":01}", "[1,]", "{\"x\":NaN}", "{\"x\":\"\\q\"}" }) Check(StrictJson.Parse(bad) == null, "reject incomplete/invalid JSON " + bad);
        Check(StrictJson.Parse(" {\"a\":[true,null,-1.2e+3,\"\\u1234\"]} ")?.IsObject == true, "strict complete JSON");
        var s = new ChatStream(); s.Line(": OPENROUTER PROCESSING"); s.Line(""); Check(!s.HasProgress, "heartbeat is not model progress");
        s.Line("data: " + Chunk("{\"content\":\"Hi\"}")); s.Line("");
        s.Line("data: " + Chunk("{\"content\":\"\"}", "\"stop\"")); s.Line("");
        s.Line("data: " + Chunk("{\"content\":\"\"}", "\"stop\"", ",\"usage\":{\"total_tokens\":42}")); s.Line(""); s.Line("data: [DONE]"); s.Line("");
        var result = StrictJson.Parse(s.Finish()); Check(result["usage"].GetInt("total_tokens") == 42, "duplicate terminal usage frame accounted once");
        Check(result["choices"][0]["message"].GetString("content") == "Hi", "stream text assembly");
        var tool = Stream(Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"call-a\",\"function\":{\"name\":\"order_pawn\",\"arguments\":\"{\\\"pawn\\\":\"}}]}"),
            Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"123}\"}}]}", "\"tool_calls\""), "[DONE]");
        Check(StrictJson.Parse(tool.Finish())["choices"][0]["message"]["tool_calls"].Count == 1, "fragmented arguments produce exactly one completed call");
        Check(Refuses(Stream(Chunk("{\"content\":\"partial\"}"))), "EOF without completion rejected");
        Check(Refuses(Stream("{\"error\":{\"message\":\"provider failed\"}}", "[DONE]")), "midstream HTTP-200 error rejected");
        Check(Refuses(Stream(Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"x\",\"function\":{\"name\":\"attack\",\"arguments\":\"{\\\"x\\\":1\"}}]}", "\"tool_calls\""), "[DONE]")), "truncated argument object never escapes");
        Check(Refuses(Stream(Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"x\",\"function\":{\"name\":\"attack\",\"arguments\":\"{}\"}},{\"index\":1,\"id\":\"x\",\"function\":{\"name\":\"attack\",\"arguments\":\"{}\"}}]}", "\"tool_calls\""), "[DONE]")), "duplicate call ids rejected");
        var billedFailure = Stream("{\"model\":\"test\",\"usage\":{\"cost\":0.01},\"error\":{\"message\":\"interrupted\"}}");
        var account = StrictJson.Parse(billedFailure.AccountingOnly());
        Check(Refuses(billedFailure) && account["usage"].GetDouble("cost") == 0.01 && !account.Has("choices"), "failed stream keeps billed usage but no executable calls");
        var def = new ToolDef { Name = "attack", Mutates = true, Tier = ToolTier.Help,
            ParametersSchema = "{\"type\":\"object\",\"properties\":{\"pawns\":{\"type\":\"array\"},\"target\":{\"type\":\"string\"}}}" };
        var singleton = ToolArguments.Normalize(def, StrictJson.Parse("{\"pawns\":123,\"target\":456}"));
        Check(singleton["pawns"].IsArray && singleton["pawns"][0].AsInt() == 123 && singleton["target"].AsInt() == 456, "schema-based singleton list normalization keeps target unchanged");
        Check(!ToolArguments.Normalize(def, JsonValue.NewObject()).Has("pawns"), "missing target scope is never guessed");
        var turn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 1);
        Check(turn.BeforeMutation(def) == null && turn.ActionsDone == 1, "mutation reserves one action");
        turn.AfterMutation(def, ToolResult.NoChange("already")); Check(turn.ActionsDone == 0, "no-op refunds action budget");
        turn.BeforeMutation(def); turn.AfterMutation(def, ToolResult.Fail("blocked", "missing ammo")); Check(turn.ActionsDone == 0, "failure refunds action budget");
        turn.BeforeMutation(def); turn.AfterMutation(def, ToolResult.Success("accepted")); Check(turn.UsefulActions == 1 && turn.BeforeMutation(def)?.Error == "limit_reached", "only useful success consumes action budget");
        var readOnly = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.ReadsOnly, 5);
        Check(readOnly.BeforeMutation(def)?.Error == "not_allowed", "observation turn cannot mutate");
        using (var expired = new CancellationTokenSource())
        {
            var bound = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 5) { CancelToken = expired.Token }; expired.Cancel();
            Check(bound.BeforeMutation(def)?.Error == "cancelled", "MCP mutation cannot outlive absolute turn cancellation");
        }
        var policy = new ToolDef { Name = "set_policy", Mutates = true };
        Check(!policy.ForCall(StrictJson.Parse("{\"kind\":\"loadout\"}")).Mutates && policy.ForCall(StrictJson.Parse("{\"kind\":\"loadout\",\"slots\":[]}")).Mutates, "policy list is a read but loadout edit is a mutation");
        AutopilotState.ResetDanger(); AutopilotState.HoldForDanger(); int old = AutopilotState.DangerRevision; AutopilotState.HoldForDanger();
        Check(!AutopilotState.ReleaseDangerPause(old) && AutopilotState.DangerPauseHold, "old defence cannot release newer pause");
        Check(!AutopilotState.ResumeWindow(old), "old defence cannot open a simulation window");
        Check(AutopilotState.ResumeWindow(AutopilotState.DangerRevision, 100) && !AutopilotState.DangerPauseHold && AutopilotState.CombatRecheckAtTick == 1900, "current owner opens tick-bounded recheck window");
        AutopilotState.ResetDanger(); AutopilotState.HoldForDanger(true, false); Check(!AutopilotState.OwnedPause, "preexisting player pause not claimed");
        Check(!AutopilotState.ResumeWindow(AutopilotState.DangerRevision), "unowned preexisting pause cannot be auto-resumed");
        AutopilotState.ResetDanger(); AutopilotState.NoteEventPause(); AutopilotState.HoldForDanger(true, false);
        Check(AutopilotState.EventPause && AutopilotState.PauseOwner == "event", "letter auto-pause is explicitly adopted as event pause");
        Check(AutopilotState.ResumeWindow(AutopilotState.DangerRevision, 50, "failsafe_resumed") && AutopilotState.CombatRecheckReason == "failsafe_resumed", "event pause resumes through revision-safe common path");
        AutopilotState.PlayerTimeChanged(true); Check(!AutopilotState.ResumeWindow(AutopilotState.DangerRevision), "player pause blocks automatic resume");
        AutopilotState.PlayerTimeChanged(false); Check(!AutopilotState.PlayerPaused, "player resume restores autonomy");
        Check(!AutopilotState.RememberKnownLimitation("gizmo:owner") && AutopilotState.RememberKnownLimitation("gizmo:owner"), "forbidden capability remembered once per run");
        AutopilotState.ResetDanger(); Check(!AutopilotState.DangerPauseHold && AutopilotState.CombatRecheckAtTick == 0, "reset clears hold and window");
        CombatRecoveryState.Reset();
        CombatRecoveryState.Note("draft:1", "undrafted", "drafted", "undraft pawn 1");
        CombatRecoveryState.Note("fire:1", "on", "off", "restore fire for pawn 1");
        CombatRecoveryState.Note("fire:1", "on", "on", "restore fire for pawn 1");
        string recovery = CombatRecoveryState.TakeRecoveryPrompt();
        Check(recovery.Contains("undraft pawn 1") && !recovery.Contains("restore fire") && CombatRecoveryState.TakeRecoveryPrompt() == null, "combat cleanup lists only unrestored temporary state once");
        var good = await Wire(async r => { await Send(r, "data: " + Chunk("{\"content\":\"hello\"}", "\"stop\"") + "\n\ndata: [DONE]\n\n"); });
        Check(good.Ok && StrictJson.Parse(good.Body) != null, "real loopback HTTP SSE success");
        var heartbeat = await Wire(async r => { await Send(r, ": processing\n\n"); await Task.Delay(300); }, first: 100);
        Check(!heartbeat.Ok && heartbeat.Error.Contains("first_progress"), "heartbeat cannot extend first-progress deadline");
        var stalled = await Wire(async r => { await Send(r, "data: " + Chunk("{\"content\":\"started\"}") + "\n\n"); await Task.Delay(300); }, idle: 100);
        Check(!stalled.Ok && stalled.Error.Contains("stream_idle"), "stalled stream has separate idle deadline");
        using var cancel = new CancellationTokenSource();
        var cancelled = await Wire(async r => { await Send(r, ": processing\n\n"); cancel.CancelAfter(30); await Task.Delay(120); }, cancel.Token);
        Check(!cancelled.Ok && cancelled.Error.StartsWith("cancelled"), "turn cancellation aborts transport");
        Console.WriteLine(count + " checks passed; no game process or paid provider used.");
    }
}

namespace Rimling.Core
{
    public static class MapContext { public static Verse.Map Current => Verse.Find.CurrentMap; public static Verse.Map Resolve(int id) => Current; }
    public static class ToolRegistry { public static string SchemaWithReserved(ToolDef def) => def.ParametersSchema; }
    public static class RLog { public static string Redact(string value) => value; public static void Exception(string context, Exception e) { } }
    public static class SessionLog { public static void Write(string name, Action<JsonValue> fill) { } }
    public static class PlanBroker { public static double RealtimeApprox() => Environment.TickCount64 / 1000d; public static void ReleaseTurn(AgentTurn t) { } }
}

namespace Verse { public class Map { } public class Game { } public static class Find { public static Map CurrentMap; } public static class Current { public static Game Game; } }
namespace Rimling.Core
{
    public sealed class LlmImage { }
    public class RimlingStartupAttribute : Attribute { public RimlingStartupAttribute(int priority) { } }
    public static class GameWatcher { public static event Action GameChanged; }
}
