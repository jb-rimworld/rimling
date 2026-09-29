using System.Text;
using Rimling.Core;

static class TraceChecks
{
    static int count;
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); count++; Console.WriteLine("PASS " + name); }
    static string Id() => Guid.NewGuid().ToString("N");
    static IEnumerable<string> Lines(string root) => Directory.GetFiles(root, "events-*.jsonl", SearchOption.AllDirectories).Order().SelectMany(File.ReadAllLines);
    static string Clean(string ev, JsonValue input) => TracePrivacy.CleanEvent(ev, input, s => s.Replace("SECRET", "[redacted]"))?.ToJson();
    static void Main()
    {
        Check(Clean("cli_thinking", JsonValue.NewObject().Set("text", "HIDDEN")) == null, "thinking event rejected");
        Check(Clean("raw_provider", JsonValue.NewObject().Set("text", "HIDDEN")) == null, "unregistered envelope event rejected");
        var input = StrictJson.Parse("{\"text\":\"visible SECRET <think>HIDDEN</think> after\",\"rawBody\":\"HIDDEN\",\"data\":{\"thoughtSignature\":\"HIDDEN\",\"reasoning_content\":\"HIDDEN\",\"analysis_delta\":\"HIDDEN\",\"encrypted_content\":\"HIDDEN\",\"api_key\":\"SECRET\",\"messages\":[{\"type\":\"thinking\",\"text\":\"HIDDEN\"},{\"role\":\"analysis\",\"content\":\"HIDDEN\"},{\"type\":\"text\",\"text\":\"public SECRET\"}]},\"args\":\"{\\\"reasoning\\\":\\\"HIDDEN\\\",\\\"target\\\":123}\"}");
        string sanitized = Clean("model_input", input);
        Check(!sanitized.Contains("HIDDEN") && !sanitized.Contains("SECRET") && sanitized.Contains("public [redacted]") && sanitized.Contains("123"), "nested fields, serialized JSON, secret values, typed blocks removed; public fields retained");
        Check(!Clean("cli_text", JsonValue.NewObject().Set("text", "hello <analysis>HIDDEN unclosed")).Contains("HIDDEN"), "unclosed private tagged output removed");
        Check(!Clean("model_input", JsonValue.NewObject().Set("messages", StrictJson.Parse("[{\"role\":\"assistant\",\"channel\":\"analysis\",\"text\":\"HIDDEN\"},{\"role\":\"assistant\",\"channel\":\"final\",\"text\":\"public\"}]")).Set("text", "public")).Contains("HIDDEN"), "assistant role cannot hide a private analysis channel");
        Check(Clean("tool", JsonValue.NewObject().Set("originalTool", "invoke_tool").Set("originalArgs", JsonValue.NewObject().Set("tool", "manage_storage"))).Contains("originalTool"), "original facade request retained alongside native arguments");
        string backoff = Clean("autopilot_backoff", JsonValue.NewObject().Set("kind", "provider_limit").Set("reason", "usage limit").Set("seconds", 300.0)
            .Set("untilUtc", "2026-10-04T10:30:00.0000000Z").Set("phase", "start").Set("source", "provider_hint").Set("step", 1).Set("turn", 7).Set("cycle", "Defence"));
        Check(backoff != null && backoff.Contains("untilUtc") && backoff.Contains("\"step\"") && !backoff.Contains("schemaOmittedFields")
            && Clean("autopilot_backoff_end", JsonValue.NewObject().Set("kind", "provider_limit").Set("reason", "expired").Set("seconds", 300.0)) != null, "autopilot backoff events keep all their fields");
        string bigText = new string('漢', 12000);
        Check(Clean("tool", JsonValue.NewObject().Set("result", bigText)).Contains(bigText), "ordinary long output preserved without truncation");
        string root = Path.Combine(Path.GetTempPath(), "rimling-trace-test-" + Id());
        Directory.CreateDirectory(root);
        try
        {
            string save = Id(), session = Id(); var warnings = new List<string>();
            using (var writer = new AuditTraceWriter(root, warnings.Add, segmentBytes: 4096, saveBytes: 200000, globalBytes: 250000))
            {
                Check(writer.Enqueue(save, session, Clean("tool", JsonValue.NewObject().Set("text", bigText))), "oversized record queued");
                Check(writer.Flush(5000), "writer drain flush completes");
                var parts = Lines(root).Select(StrictJson.Parse).Where(e => e.GetString("ev") == "trace_part").OrderBy(e => e.GetInt("part")).ToList();
                byte[] recovered = parts.SelectMany(e => Convert.FromBase64String(e.GetString("contentB64"))).ToArray();
                Check(StrictJson.Parse(Encoding.UTF8.GetString(recovered)).GetString("text") == bigText, "oversized UTF8 record reconstructed exactly");
                Check(Directory.GetFiles(root, "events-*.jsonl", SearchOption.AllDirectories).All(p => new FileInfo(p).Length <= 4096), "UTF8 physical segments respect byte limit");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            string blockedSave = Id(), blockedSession = Id();
            File.WriteAllText(Path.Combine(root, blockedSave), "temporary path obstruction");
            using (var recovery = new AuditTraceWriter(root, _ => { }, segmentBytes: 4096))
            {
                recovery.Enqueue(blockedSave, blockedSession, Clean("mark", JsonValue.NewObject().Set("text", "first fails")));
                Check(recovery.Flush(5000), "failed filesystem write drains with visible error");
                Check(recovery.LastError != null, "filesystem failure is visible");
                File.Delete(Path.Combine(root, blockedSave));
                recovery.Enqueue(blockedSave, blockedSession, Clean("mark", JsonValue.NewObject().Set("text", "recovered")));
                Check(recovery.Flush(5000), "same route retries after storage recovers");
                var recovered = Lines(root).Select(StrictJson.Parse).ToList();
                Check(recovered.Any(e => e.GetString("text") == "recovered") && recovered.Any(e => e.GetString("ev") == "trace_gap" && e.GetInt("droppedEvents") == 1), "recovery preserves next event and exact failed-record gap");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            string outsider = Path.Combine(root, "foreign-user-data"); Directory.CreateDirectory(outsider); File.WriteAllText(Path.Combine(outsider, "keep.txt"), "keep");
            using (var writer = new AuditTraceWriter(root, _ => { }, maxSaves: 10, segmentBytes: 4096, saveBytes: 16000, globalBytes: 160000))
            {
                for (int i = 0; i < 12; i++) { save = Id(); writer.Enqueue(save, Id(), Clean("session_started", JsonValue.NewObject().Set("saveName", "save" + i))); Check(writer.Flush(5000), "save transition " + i); }
                Check(Directory.GetDirectories(root).Count(d => File.Exists(Path.Combine(d, ".rimling-trace-v1"))) == 10, "eleventh/twelfth save prune only inactive owned lineages");
                Check(Directory.Exists(Path.Combine(root, save)) && File.Exists(Path.Combine(outsider, "keep.txt")), "active lineage and unrelated files preserved");
                for (int i = 0; i < 30; i++) writer.Enqueue(save, session, Clean("tool", JsonValue.NewObject().Set("text", new string('ä', 900)).Set("callId", i)));
                Check(writer.Flush(5000), "quota workload flushed");
                Check(Directory.GetFiles(Path.Combine(root, save), "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length) <= 16000, "long-lived active save remains bounded including metadata");
                Check(File.Exists(Path.Combine(root, save, "retention.json")), "pruned history marked explicitly");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root); save = Id(); session = Id();
            using (var writer = new AuditTraceWriter(root, _ => { }, segmentBytes: 65536, saveBytes: 2000000, globalBytes: 2000000))
            {
                Parallel.For(0, 400, i => writer.Enqueue(save, session, Clean("tool", JsonValue.NewObject().Set("callId", i).Set("text", "safe"))));
                Check(writer.Flush(5000), "concurrent writes drained");
                var ids = Lines(root).Select(StrictJson.Parse).Select(e => e.GetInt("callId")).ToList();
                Check(ids.Count == 400 && ids.Distinct().Count() == 400, "concurrent producers preserve every event once");
                bool refused = false; try { writer.Enqueue("../../bad", session, "{}"); } catch (ArgumentException) { refused = true; }
                Check(refused, "path traversal lineage refused");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            string firstSave = Id(), secondSave = Id();
            using (var first = new AuditTraceWriter(root, _ => { }, maxSaves: 2, segmentBytes: 4096, saveBytes: 16000, globalBytes: 32000))
            using (var second = new AuditTraceWriter(root, _ => { }, maxSaves: 2, segmentBytes: 4096, saveBytes: 16000, globalBytes: 32000))
            {
                first.Enqueue(firstSave, Id(), Clean("mark", JsonValue.NewObject().Set("text", "first process active"))); first.Flush();
                second.Enqueue(secondSave, Id(), Clean("mark", JsonValue.NewObject().Set("text", "second process active"))); second.Flush();
                for (int i = 0; i < 3; i++) { secondSave = Id(); second.Enqueue(secondSave, Id(), Clean("mark", JsonValue.NewObject().Set("text", "next save"))); second.Flush(); }
                Check(Directory.Exists(Path.Combine(root, firstSave)), "another writer's active save is protected by session lease");
                Check(Lines(Path.Combine(root, firstSave)).Any(l => l.Contains("first process active")), "another writer's open segment remains readable after retention");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            string lineage = Id(), finished = Id(), running = Id();
            string Session(string id) => Path.Combine(root, lineage, "sessions", id);
            IEnumerable<JsonValue> Events(string id) => Directory.GetFiles(Session(id), "events-*.jsonl").Order().SelectMany(File.ReadAllLines).Select(StrictJson.Parse);
            JsonValue Record(int i) => JsonValue.NewObject().Set("text", new string('ä', 900)).Set("callId", i);
            using (var writer = new AuditTraceWriter(root, _ => { }, segmentBytes: 4096, saveBytes: 18000, globalBytes: 200000))
            {
                for (int i = 0; i < 6; i++) writer.Enqueue(lineage, finished, Clean("tool", Record(i)));
                for (int i = 100; i < 104; i++) writer.Enqueue(lineage, running, Clean("tool", Record(i)));
                Check(writer.Flush(5000), "finished and running session flushed");
                Check(Events(running).Select(e => e.GetInt("callId")).SequenceEqual(new[] { 100, 101, 102, 103 }) && !Events(running).Any(e => e.GetString("ev") == "trace_retention"), "retention takes the finished session first and leaves the running session whole");
                Check(File.Exists(Path.Combine(root, lineage, "retention.json")) && Directory.GetFiles(Session(finished), "events-*.jsonl").Length < 3, "finished session was pruned and the pruning marked");
                for (int i = 200; i < 230; i++) writer.Enqueue(lineage, running, Clean("tool", Record(i)));
                Check(writer.Flush(5000), "running session overflow flushed");
                var announced = Events(running).Where(e => e.GetString("ev") == "trace_retention").ToList();
                Check(announced.Count > 0 && announced.All(e => e.GetString("sessionId") == running && e.GetInt("removedSegments") >= 1), "trimming a running session announces trace_retention inside its own stream");
                Check(Directory.GetFiles(Path.Combine(root, lineage), "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length) <= 18000 && Events(running).Select(e => e.GetInt("callId")).Contains(229), "running session stays bounded and keeps its newest events");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            lineage = Id(); string other = Id();
            using (var first = new AuditTraceWriter(root, _ => { }, segmentBytes: 4096, saveBytes: 16000, globalBytes: 200000))
            using (var second = new AuditTraceWriter(root, _ => { }, segmentBytes: 4096, saveBytes: 16000, globalBytes: 200000))
            {
                for (int i = 0; i < 6; i++) first.Enqueue(lineage, running, Clean("tool", Record(i)));
                first.Flush(5000);
                int before = Directory.GetFiles(Session(running), "events-*.jsonl").Length;
                for (int i = 0; i < 30; i++) second.Enqueue(lineage, other, Clean("tool", Record(i)));
                second.Flush(5000);
                Check(before == 3 && Directory.GetFiles(Session(running), "events-*.jsonl").Length == before && Events(running).Count() == 6, "another process's live session keeps every segment even when the lineage is over quota");
                Check(Events(other).Any(e => e.GetString("ev") == "trace_retention") && Events(other).Select(e => e.GetInt("callId")).Contains(29), "only the writer's own session is trimmed");
            }
            Directory.Delete(root, true); Directory.CreateDirectory(root);
            using (var writer = new AuditTraceWriter(root, _ => { }, segmentBytes: 4096, queueBytes: 4096))
            {
                writer.Enqueue(save, session, Clean("mark", JsonValue.NewObject().Set("text", "start"))); writer.Flush();
                Check(!writer.Enqueue(save, session, Clean("tool", JsonValue.NewObject().Set("text", new string('x', 5000)))), "oversized queue entry rejected without memory growth");
                writer.Enqueue(save, session, Clean("mark", JsonValue.NewObject().Set("text", "after"))); writer.Flush();
                Check(Lines(root).Select(StrictJson.Parse).Any(e => e.GetString("ev") == "trace_gap" && e.GetInt("droppedEvents") >= 1), "buffer loss recorded as visible trace gap");
            }
        }
        finally { Directory.Delete(root, true); }
        SessionLogChecks.Run(Check);
        Console.WriteLine(count + " trace checks passed; only temporary files, no game or provider.");
    }
}
