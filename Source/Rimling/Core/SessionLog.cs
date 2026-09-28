using System;
using System.IO;
using System.Text;
using System.Threading;
using Verse;

namespace Rimling.Core
{
    // Detailed session protocol for analysing how the companion plays (settings.sessionLog): one JSON object per line in
    // <SaveData>/Rimling/logs/session-<start time>.jsonl. Records every model turn (prompt, trigger, cycle, model), every tool
    // call (arguments and result), what the CLI model wrote or thought, turn results (duration, tokens, cost) and game
    // snapshots. Never contains keys (tool arguments/results carry none; CLI texts are the model's own output).
    // Any thread; writes are serialised and cheap. A new file starts with each game launch and after 50 MB.
    [RimlingStartup(96)]
    public static class SessionLog
    {
        const long MaxBytes = 50L * 1024 * 1024;
        static readonly object gate = new object();
        static string dir, path;
        static long written;
        static int wikiCalls;
        public static int WikiCalls => Volatile.Read(ref wikiCalls);
        public static int CountWikiCall() => Interlocked.Increment(ref wikiCalls);
        public static void ResetRunCounters() => Interlocked.Exchange(ref wikiCalls, 0);

        public static bool Enabled
        {
            get { try { var s = RimlingMod.Settings; return s != null && s.sessionLog; } catch { return false; } }
        }

        // MAIN THREAD once at startup (GenFilePaths must be read there).
        public static void Init()
        {
            try { dir = Path.Combine(Path.Combine(GenFilePaths.SaveDataFolderPath, "Rimling"), "logs"); } catch { dir = null; }
        }

        static string buildHash;
        public static string BuildHash
        {
            get
            {
                if (buildHash != null) return buildHash;
                try
                {
                    // RimWorld loads mod assemblies from bytes (Assembly.Location is empty): hash the Rimling.dll of the
                    // running mod's active load folder instead.
                    string file = null;
                    string loc = typeof(SessionLog).Assembly.Location;
                    if (!string.IsNullOrEmpty(loc) && File.Exists(loc)) file = loc;
                    var mod = RimlingMod.Content;
                    if (file == null && mod != null)
                        foreach (var folder in mod.foldersToLoadDescendingOrder)
                        {
                            string f = Path.Combine(Path.Combine(folder, "Assemblies"), "Rimling.dll");
                            if (File.Exists(f)) { file = f; break; }
                        }
                    if (file == null) { buildHash = "unknown"; return buildHash; }
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        buildHash = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(file))).Replace("-", "").ToLowerInvariant();
                }
                catch { buildHash = "unknown"; }
                return buildHash;
            }
        }
        public static string Folder => dir;

        public static string Cap(string s, int max)
        {
            if (s == null) return null;
            return s.Length <= max ? s : s.Substring(0, max) + " …[+" + (s.Length - max) + " chars]";
        }

        // ev: event type; fill: adds fields. Game time is added when it can be read safely (main thread only).
        public static void Write(string ev, Action<JsonValue> fill)
        {
            if (!Enabled || dir == null) return;
            try
            {
                var o = JsonValue.NewObject().Set("t", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff")).Set("ev", ev).Set("runId", AutopilotTelemetry.RunId ?? "").Set("protocol", 3).Set("generation", AgentTurnContext.GameGeneration);
                if (RimlingMainThread.IsMainThread)
                {
                    try
                    {
                        if (Current.ProgramState == ProgramState.Playing && Find.TickManager != null)
                        {
                            int ticks = Find.TickManager.TicksGame;
                            o.Set("tick", ticks).Set("gameDay", Math.Round(ticks / 60000.0, 2));
                        }
                    }
                    catch { }
                }
                fill?.Invoke(o);
                string line = o.ToJson() + "\n";
                lock (gate)
                {
                    if (path == null || written > MaxBytes)
                    {
                        Directory.CreateDirectory(dir);
                        path = Path.Combine(dir, "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".jsonl");
                        written = 0;
                    }
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                    written += line.Length;
                }
            }
            catch { }
        }
    }
}
