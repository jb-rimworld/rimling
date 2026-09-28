using Rimling.Core;

static class SessionLogChecks
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "rimling-session-test-" + Guid.NewGuid().ToString("N"));
        string custom = Path.Combine(Path.GetTempPath(), "rimling-session-custom-" + Guid.NewGuid().ToString("N"));
        RimlingMod.Content.RootDir = root;
        RimlingMainThread.MainThreadId = Environment.CurrentManagedThreadId;
        Verse.Find.TickManager.TicksGame = 100;
        SessionLog.Init();
        try
        {
            string first = Guid.NewGuid().ToString("N"), next = Guid.NewGuid().ToString("N");
            AgentTurnContext.GameGeneration = 1; AutopilotTelemetry.RunId = "first-run";
            SessionLog.BindSave(first, "First colony");
            using var ready = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
            var late = Task.Run(() =>
            {
                using (SessionLog.BeginContext(12, 3, "request-old"))
                {
                    ready.Set(); resume.Wait();
                    SessionLog.Write("model_output", o => o.Set("text", "late public result FAKE-KEY"));
                }
            });
            ready.Wait(); AgentTurnContext.GameGeneration = 2; AutopilotTelemetry.RunId = "second-run";
            Verse.Find.TickManager.TicksGame = 200; SessionLog.BindSave(next, "Second colony");
            resume.Set(); late.Wait(); SessionLog.Flush(5000);
            JsonValue[] Read(string path) => Directory.GetFiles(path, "events-*.jsonl", SearchOption.AllDirectories).Order().SelectMany(File.ReadAllLines).Select(StrictJson.Parse).ToArray();
            var old = Read(Path.Combine(SessionLog.Folder, first)).Single(e => e.GetString("ev") == "model_output");
            check(old.GetString("runId") == "first-run" && old.GetInt("generation") == 1 && old.GetInt("turn") == 12 && old.GetInt("round") == 3 && old.GetString("requestId") == "request-old", "late response keeps original save/run/generation/turn/request correlation");
            check(old.GetInt("tick") == 100 && old.GetString("clockSource") == "turn_context_snapshot", "late response uses marked original clock snapshot");
            check(!Read(Path.Combine(SessionLog.Folder, next)).Any(e => e.GetString("ev") == "model_output"), "late model output never pollutes newly loaded save");
            check(old.GetString("text") == "late public result [redacted]", "global session boundary redacts every public text payload");
            Parallel.For(0, 300, i => SessionLog.Write("mark", o => { if (i % 10 == 0) Thread.SpinWait(20000); o.Set("text", "parallel " + i); }));
            check(SessionLog.Flush(5000), "central SessionLog parallel producers flushed");
            var marks = Read(Path.Combine(SessionLog.Folder, next)).Where(e => e.GetString("ev") == "mark").ToArray();
            check(marks.Length == 300 && marks.Zip(marks.Skip(1), (a, b) => a.GetDouble("seq") < b.GetDouble("seq")).All(x => x), "central sequence numbers follow physical enqueue/write order under concurrency");
            SessionLog.Write("mark", o => o.Set("text", "see \"https://x/?token=abc123456\"").Set("args", "{\"url\":\"https://x/?token=abc123456&k=1\"}"));
            SessionLog.Flush(5000);
            var urlLines = Directory.GetFiles(SessionLog.Folder, "events-*.jsonl", SearchOption.AllDirectories).SelectMany(File.ReadAllLines).Where(l => l.Contains("x/?token=")).ToArray();
            check(urlLines.Length == 1 && StrictJson.Parse(urlLines[0]) != null && !urlLines[0].Contains("abc123456") && StrictJson.Parse(urlLines[0]).GetString("text") == "see \"https://x/?token=…\"", "a token URL inside a quoted string stays valid JSON and is redacted per value");
            var everySession = Directory.GetFiles(SessionLog.Folder, "events-*.jsonl", SearchOption.AllDirectories).GroupBy(f => Path.GetFileName(Path.GetDirectoryName(f)))
                .Select(g => g.Order().SelectMany(File.ReadAllLines).Select(StrictJson.Parse).Select(e => (long)e.GetDouble("seq")).OrderBy(x => x).ToArray());
            check(everySession.All(seqs => seqs.SequenceEqual(Enumerable.Range(1, seqs.Length).Select(i => (long)i))), "seq counts every session's events 1..n without holes");
            SessionLog.Write("cli_thinking", o => o.Set("text", "PRIVATE-CONTENT"));
            SessionLog.Flush();
            check(!Directory.GetFiles(SessionLog.Folder, "*", SearchOption.AllDirectories).Any(p => File.ReadAllText(p).Contains("PRIVATE-CONTENT")), "forbidden event cannot reach manifests or log segments");
        }
        finally { SessionLog.Shutdown(); Directory.Delete(root, true); }
        try
        {
            // Second phase: RIMLING_TRACE_ROOT set (the default mod folder was removed above and must not come back).
            Environment.SetEnvironmentVariable("RIMLING_TRACE_ROOT", custom);
            SessionLog.Init();
            SessionLog.Write("mark", o => o.Set("text", "own trace root"));
            SessionLog.Flush(5000);
            check(SessionLog.Folder == custom && Directory.GetFiles(custom, "events-*.jsonl", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("own trace root")) && !Directory.Exists(root) && !SessionLog.StorageFallback, "RIMLING_TRACE_ROOT redirects the trace to a per-instance folder");
        }
        finally { Environment.SetEnvironmentVariable("RIMLING_TRACE_ROOT", null); SessionLog.Shutdown(); if (Directory.Exists(custom)) Directory.Delete(custom, true); }
    }
}

namespace Rimling.Core
{
    public class RimlingStartupAttribute : Attribute { public RimlingStartupAttribute(int priority) { } }
    public static class RimlingMainThread
    {
        public static int MainThreadId; public static bool IsMainThread => Environment.CurrentManagedThreadId == MainThreadId;
        public static void Enqueue(Action work) { }
    }
    public class FakeMcp { public string Token, AgentToken; }
    public static class RimlingServices { public static FakeMcp Mcp = new FakeMcp(); }
    public static class RimlingRuntime { public static event Action OnSlowUpdate; public static event Action OnQuit; }
    public static class AgentTurnContext { public static int GameGeneration; }
    public static class AutopilotTelemetry { public static string RunId; public static JsonValue EnvironmentFingerprint() => JsonValue.NewObject(); }
    public static class RimlingMod
    {
        public static readonly FakeSettings Settings = new FakeSettings();
        public static readonly FakeContent Content = new FakeContent();
    }
    public class FakeSettings
    {
        public bool sessionLog = true, autopilotAllowCheats, debugLog;
        // The production redactor masks configured keys exactly (8+ chars) and anything shaped like a key or token.
        public string openRouterKey = "FAKE-KEY", customTextKey, customSttKey, customTtsKey, cliCompatKey;
        public int mode, billingPath, cliKind, maxTier, approvalMode;
        public string CliModelFor(int kind) => "test-model";
        public string CliEffortFor(int kind) => "high";
    }
    public class FakeContent { public string RootDir; public List<string> foldersToLoadDescendingOrder = new List<string>(); }
}
namespace Verse
{
    public class Game { }
    public enum ProgramState { Entry, Playing }
    public static class Current { public static ProgramState ProgramState = ProgramState.Playing; }
    public class Map { public int uniqueID; }
    public class TickManager { public int TicksGame; }
    public static class Find { public static TickManager TickManager = new TickManager(); public static Map CurrentMap = new Map(); }
    public static class GenFilePaths { public static string SaveDataFolderPath => Path.GetTempPath(); }
    public static class Log { public static void Message(string text) { } public static void Warning(string text) { } public static void Error(string text) { } }
}
