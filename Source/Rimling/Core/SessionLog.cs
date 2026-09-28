using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Verse;

namespace Rimling.Core
{
    // Central audit boundary. Records public inputs/results and native game outcomes, never private model reasoning.
    [RimlingStartup(96)]
    public static class SessionLog
    {
        static readonly object gate = new object();
        static readonly AsyncLocal<TraceContext> context = new AsyncLocal<TraceContext>();
        sealed class TraceContext
        {
            public int Turn, Round, Generation, Tick, Map;
            public string Request, Save, Session, Run, ClockUtc;
        }
        sealed class Scope : IDisposable
        {
            readonly TraceContext previous;
            public Scope(TraceContext next) { previous = context.Value; context.Value = next; }
            public void Dispose() { context.Value = previous; }
        }
        static AuditTraceWriter writer;
        static string dir, lineage = "_menu", session = Guid.NewGuid().ToString("N");
        // seq counts a session's events in queue/write order (per session, so a reader can spot holes without knowing which process wrote what).
        static readonly Dictionary<string, long> sequences = new Dictionary<string, long>();
        static int wikiCalls;
        static int observedTick = -1, observedMap = -1;
        static string clockUtc;
        static string lastError;
        static DateTime lastWarning;
        public static int WikiCalls => Volatile.Read(ref wikiCalls);
        public static int CountWikiCall() => Interlocked.Increment(ref wikiCalls);
        public static void ResetRunCounters() => Interlocked.Exchange(ref wikiCalls, 0);
        public static string SaveLineageId { get { lock (gate) return lineage; } }
        public static string SessionId { get { lock (gate) return session; } }
        public static string LoadedMvid => typeof(SessionLog).Assembly.ManifestModule.ModuleVersionId.ToString();
        public static string GameBuild => typeof(Game).Assembly.GetName().Version + ":" + typeof(Game).Assembly.ManifestModule.ModuleVersionId;
        public static string LastError => lastError ?? writer?.LastError;
        public static bool StorageFallback { get; private set; }
        public static IDisposable BeginContext(int turnId, int roundId = 0, string requestId = null)
        {
            lock (gate)
                return new Scope(new TraceContext { Turn = turnId, Round = roundId, Request = requestId,
                    Save = lineage, Session = session, Run = AutopilotTelemetry.RunId ?? "", Generation = AgentTurnContext.GameGeneration,
                    Tick = observedTick, Map = observedMap, ClockUtc = clockUtc });
        }
        public static bool Enabled
        {
            get { try { return RimlingMod.Settings?.sessionLog ?? false; } catch { return false; } }
        }
        // MAIN THREAD once. Freeze on-disk build provenance before gameplay; LoadedMvid is the running assembly identity.
        public static void Init()
        {
            if (writer != null) return;
            string unused = BuildHash;
            string primary = null, fallback = null, custom = null;
            // RIMLING_TRACE_ROOT: an absolute folder that replaces the mod's Debug/Saves for this game process, so parallel
            // instances sharing one Mods/Rimling checkout can each keep their own trace. Unset = unchanged default.
            try
            {
                custom = Environment.GetEnvironmentVariable("RIMLING_TRACE_ROOT")?.Trim();
                if (string.IsNullOrEmpty(custom)) custom = null;
                else if (!Path.IsPathRooted(custom)) { Warn("RIMLING_TRACE_ROOT must be an absolute path; ignored."); custom = null; }
            }
            catch { custom = null; }
            try { primary = Path.Combine(RimlingMod.Content.RootDir, "Debug", "Saves"); } catch { }
            try { fallback = Path.Combine(GenFilePaths.SaveDataFolderPath, "Rimling", "Debug", "Saves"); } catch { }
            foreach (string candidate in new[] { custom, primary, fallback })
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                try
                {
                    Directory.CreateDirectory(candidate);
                    string probe = Path.Combine(candidate, ".write-probe-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllText(probe, ""); File.Delete(probe);
                    writer = new AuditTraceWriter(candidate, Warn); dir = candidate; StorageFallback = candidate != primary && candidate != custom; break;
                }
                catch (Exception e) { Warn("Trace folder unavailable: " + e.GetType().Name + ": " + e.Message); }
            }
            if (writer == null) { Warn("Rimling audit logging is unavailable: no writable trace folder."); return; }
            RimlingRuntime.OnSlowUpdate += ObserveClock;
            RimlingRuntime.OnQuit += Shutdown;
            RLog.Msg("Audit trace folder: " + dir + (StorageFallback ? " (SaveData fallback)" : dir == custom ? " (RIMLING_TRACE_ROOT)" : ""));
            StartSession(null, null);
        }
        static void ObserveClock()
        {
            try
            {
                if (Current.ProgramState == ProgramState.Playing && Find.TickManager != null)
                { observedTick = Find.TickManager.TicksGame; observedMap = Find.CurrentMap?.uniqueID ?? -1; }
                else { observedTick = -1; observedMap = -1; }
                clockUtc = DateTime.UtcNow.ToString("o");
            }
            catch { }
        }
        // MAIN THREAD. Persist lineageId in the save; SaveAs/autosaves intentionally retain the lineage.
        public static void BindSave(string lineageId, string saveName = null, string parentSessionId = null)
        {
            string id;
            try { id = AuditTraceWriter.SafeSave(lineageId); }
            catch (Exception e) { Warn(e.Message); return; }
            Write("session_ended", o => o.Set("reason", "save_binding_changed"));
            lock (gate) { lineage = id; session = Guid.NewGuid().ToString("N"); }
            ObserveClock(); StartSession(saveName, parentSessionId);
        }
        public static void UnbindSave()
        {
            if (SaveLineageId == "_menu") return;
            Write("session_ended", o => o.Set("reason", "returned_to_menu"));
            lock (gate) { lineage = "_menu"; session = Guid.NewGuid().ToString("N"); }
            observedTick = observedMap = -1; StartSession(null, null);
        }
        static void StartSession(string name, string parent)
            => Write("session_started", o =>
            {
                o.Set("saveName", name ?? "").Set("parentSessionId", parent ?? "")
                    .Set("buildHash", BuildHash).Set("loadedMvid", LoadedMvid).Set("gameBuild", GameBuild).Set("traceRoot", Folder)
                    .Set("storageFallback", StorageFallback).Set("visibility", "public inputs, outputs, tools and native outcomes only");
                if (RimlingMainThread.IsMainThread) o["environment"] = AutopilotTelemetry.EnvironmentFingerprint();
                var s = RimlingMod.Settings;
                if (s != null) o["settings"] = JsonValue.NewObject().Set("mode", s.mode.ToString()).Set("billingPath", s.billingPath.ToString())
                    .Set("cliKind", s.cliKind.ToString()).Set("cliModel", s.CliModelFor(s.cliKind)).Set("cliEffort", s.CliEffortFor(s.cliKind))
                    .Set("maxTier", s.maxTier.ToString()).Set("approvalMode", s.approvalMode.ToString()).Set("autopilotAllowCheats", s.autopilotAllowCheats);
            });
        static void Warn(string message)
        {
            lastError = RLog.Redact(message);
            lock (gate)
            {
                if ((DateTime.UtcNow - lastWarning).TotalSeconds < 15) return;
                lastWarning = DateTime.UtcNow;
            }
            RLog.Warn(lastError);
        }
        public static bool Flush(int timeoutMs = 2000) => writer?.Flush(timeoutMs) ?? true;
        public static void Shutdown()
        {
            Write("session_ended", o => o.Set("reason", "application_quit"));
            writer?.Dispose(); writer = null;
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
        // Kept for UI callers; trace producers should provide complete text and structured data.
        public static string Cap(string s, int max)
            => s == null || s.Length <= max ? s : s.Substring(0, max) + " …[+" + (s.Length - max) + " chars]";

        public static void Write(string ev, Action<JsonValue> fill)
        {
            if (!Enabled || writer == null) return;
            if (!TracePrivacy.AllowsEvent(ev))
            {
                Warn("Audit event rejected by privacy schema: " + (ev ?? "(null)"));
                return;
            }
            try
            {
                var ctx = context.Value;
                string save, sid; lock (gate) { save = ctx?.Save ?? lineage; sid = ctx?.Session ?? session; }
                string now = DateTime.UtcNow.ToString("o");
                var o = JsonValue.NewObject().Set("t", now).Set("utc", now).Set("ev", ev)
                    .Set("runId", ctx?.Run ?? AutopilotTelemetry.RunId ?? "").Set("protocol", 4).Set("schemaVersion", 4)
                    .Set("saveLineageId", save).Set("sessionId", sid).Set("generation", ctx?.Generation ?? AgentTurnContext.GameGeneration);
                if (ctx != null) o.Set("turn", ctx.Turn).Set("round", ctx.Round).Set("requestId", ctx.Request ?? "");
                if (RimlingMainThread.IsMainThread) ObserveClock();
                bool oldContext = ctx != null && ctx.Generation != AgentTurnContext.GameGeneration;
                int tick = oldContext ? ctx.Tick : Volatile.Read(ref observedTick);
                if (tick >= 0) o.Set("tick", tick).Set("gameDay", Math.Round(tick / 60000d, 4))
                    .Set("map", oldContext ? ctx.Map : Volatile.Read(ref observedMap));
                o.Set("clockSource", oldContext ? "turn_context_snapshot" : RimlingMainThread.IsMainThread ? "main_thread" : "last_main_thread_sample")
                    .Set("clockSampledUtc", oldContext ? ctx.ClockUtc : clockUtc);
                fill?.Invoke(o);
                var clean = TracePrivacy.CleanEvent(ev, o, RLog.Redact);
                if (clean?["schemaOmittedFields"] != null) Warn("Audit schema omitted unsupported fields in " + ev + ": " + clean["schemaOmittedFields"].ToJson());
                bool queued = true;
                if (clean != null)
                {
                    // Serialize and encode before taking the gate (a model_input event can be ~1 MB): inside it only the sequence
                    // number is assigned and the finished record enqueued, so seq stays the queue/write order without stalling
                    // other producers. Strings were already redacted value by value in CleanEvent; a second pass over the
                    // serialized JSON could cut an escape sequence (a backslash-quote after a token) and break the line.
                    clean.Obj.Remove("seq");
                    string json = clean.ToJson(), open = json.Substring(0, json.Length - 1);
                    byte[] head = Encoding.UTF8.GetBytes(open);
                    lock (gate)
                    {
                        long n; sequences.TryGetValue(sid, out n); sequences[sid] = ++n;
                        string tail = ",\"seq\":" + n + "}";
                        byte[] end = Encoding.UTF8.GetBytes(tail + "\n"), all = new byte[head.Length + end.Length];
                        Buffer.BlockCopy(head, 0, all, 0, head.Length); Buffer.BlockCopy(end, 0, all, head.Length, end.Length);
                        queued = writer != null && writer.Enqueue(save, sid, open + tail, all);
                    }
                }
                if (!queued) Warn(writer?.LastError ?? "Trace event could not be queued.");
            }
            catch (Exception e) { Warn("Audit event failed: " + e.GetType().Name + ": " + e.Message); }
        }
    }
}
