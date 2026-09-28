using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Rimling.Core
{
    // Owns only directories with our marker; old logs and unrelated user files are never pruned.
    // Retention removes finished sessions and lineages first. A live session (any process) keeps every segment; only
    // when this process's own session alone exceeds a quota are its oldest segments trimmed, after a trace_retention
    // event in the stream has announced it.
    public sealed class AuditTraceWriter : IDisposable
    {
        public const int DefaultMaxSaves = 10;
        public const long DefaultSegmentBytes = 25L * 1024 * 1024;
        public const long DefaultSaveBytes = 250L * 1024 * 1024;
        public const long DefaultGlobalBytes = 2500L * 1024 * 1024;
        const string Marker = ".rimling-trace-v1";
        sealed class Entry { public string Save, Session, Line; public byte[] Bytes; }
        readonly Queue<Entry> queue = new Queue<Entry>();
        readonly object gate = new object();
        readonly AutoResetEvent signal = new AutoResetEvent(false);
        readonly Thread worker;
        readonly Mutex directoryLock;
        readonly Action<string> report;
        readonly long segmentLimit, saveLimit, globalLimit, queueLimit;
        readonly int maxSaves;
        long queuedBytes, droppedEvents, droppedBytes, segmentBytes;
        int segmentIndex, pendingBytes;
        bool stopping, writing;
        string route, openPath, activeRun, leasePath;
        DateTime nextLease;
        FileStream stream;
        public string Root { get; }
        public string LastError { get; private set; }
        public AuditTraceWriter(string root, Action<string> onError, int maxSaves = DefaultMaxSaves,
            long segmentBytes = DefaultSegmentBytes, long saveBytes = DefaultSaveBytes,
            long globalBytes = DefaultGlobalBytes, long queueBytes = 16L * 1024 * 1024)
        {
            Root = root; report = onError; this.maxSaves = Math.Max(1, maxSaves);
            segmentLimit = Math.Max(4096, segmentBytes); saveLimit = Math.Max(segmentLimit * 2, saveBytes);
            globalLimit = Math.Max(saveLimit, globalBytes); queueLimit = Math.Max(4096, queueBytes);
            Directory.CreateDirectory(root);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                directoryLock = new Mutex(false, "RimlingTrace-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(root)))).Replace("-", ""));
            worker = new Thread(Drain) { IsBackground = true, Name = "Rimling audit trace" }; worker.Start();
        }
        public static string SafeSave(string value)
        {
            if (value == "_menu") return value;
            if (Guid.TryParse(value, out var id)) return id.ToString("N");
            throw new ArgumentException("Trace save ID must be a GUID.");
        }
        // `encoded` may carry json + "\n" as UTF-8 that the caller already produced outside its own locks.
        public bool Enqueue(string save, string session, string json, byte[] encoded = null)
        {
            save = SafeSave(save);
            if (!Guid.TryParse(session, out var id)) throw new ArgumentException("Trace session ID must be a GUID.");
            byte[] bytes = encoded ?? Encoding.UTF8.GetBytes(json + "\n");
            lock (gate)
            {
                if (stopping) return false;
                if (queue.Count >= 1024 || queuedBytes + bytes.Length > queueLimit)
                {
                    droppedEvents++; droppedBytes += bytes.Length;
                    LastError = "Trace buffer full; events omitted. A trace_gap will record the loss.";
                    signal.Set(); return false;
                }
                queue.Enqueue(new Entry { Save = save, Session = id.ToString("N"), Line = json, Bytes = bytes });
                queuedBytes += bytes.Length;
            }
            signal.Set(); return true;
        }
        void Drain()
        {
            while (true)
            {
                Entry entry = null; long lost = 0, lostBytes = 0;
                lock (gate)
                {
                    if (queue.Count > 0) { entry = queue.Dequeue(); queuedBytes -= entry.Bytes.Length; writing = true; }
                    else if (stopping) break;
                    if (entry != null || route != null) { lost = droppedEvents; lostBytes = droppedBytes; droppedEvents = droppedBytes = 0; }
                }
                bool locked = false;
                try
                {
                    try { locked = directoryLock.WaitOne(2000); } catch (AbandonedMutexException) { locked = true; }
                    if (!locked) throw new IOException("Trace directory is busy in another process.");
                    if (entry != null)
                    {
                        activeRun = StrictJson.Parse(entry.Line)?.GetString("runId") ?? "";
                        string next = Path.Combine(entry.Save, "sessions", entry.Session);
                        if (route != next) { Close(); ReleaseLease(); route = next; segmentIndex = 0; Prepare(entry.Save); }
                    }
                    if (lost > 0 && route != null)
                    {
                        WriteSmall(Encoding.UTF8.GetBytes(JsonValue.NewObject().Set("ev", "trace_gap").Set("utc", DateTime.UtcNow.ToString("o"))
                            .Set("runId", activeRun ?? "").Set("sessionId", route.Split(Path.DirectorySeparatorChar).Last())
                            .Set("saveLineageId", route.Split(Path.DirectorySeparatorChar)[0])
                            .Set("droppedEvents", (double)lost).Set("droppedBytes", (double)lostBytes).ToJson() + "\n"));
                        report?.Invoke("Rimling trace dropped " + lost + " events because its buffer was full.");
                    }
                    if (entry != null) WriteRecord(entry);
                    stream?.Flush();
                    TouchLease();
                }
                catch (Exception e)
                {
                    LastError = "Trace write failed: " + e.GetType().Name + ": " + e.Message;
                    try { report?.Invoke(LastError); } catch { }
                    lock (gate) { droppedEvents += (entry == null ? 0 : 1) + lost; droppedBytes += (entry?.Bytes.Length ?? 0) + lostBytes; }
                    Close(); ReleaseLease(); route = null;
                    // Prepare may itself have failed (missing/unwritable path). Retry full route setup
                    // on the next event; do not leave a permanently unusable half-initialized route.
                    // Keep accepting bounded records; a later successful write exposes the gap.
                    signal.WaitOne(250);
                }
                finally { if (locked) directoryLock.ReleaseMutex(); lock (gate) { writing = false; Monitor.PulseAll(gate); } }
                if (entry == null) signal.WaitOne(250);
            }
            Close();
            ReleaseLease();
        }
        void Prepare(string save)
        {
            string folder = Path.Combine(Root, save);
            Directory.CreateDirectory(Path.Combine(Root, route));
            leasePath = Path.Combine(Root, route, ".active");
            File.WriteAllText(leasePath, ""); nextLease = DateTime.MinValue;
            File.WriteAllText(Path.Combine(folder, Marker), "Rimling trace schema 4\n");
            File.SetLastWriteTimeUtc(Path.Combine(folder, Marker), DateTime.UtcNow);
            Prune(save);
        }
        void WriteRecord(Entry entry)
        {
            // Session metadata is already sanitized by the central boundary. Atomic replacement avoids half manifests.
            var metadata = StrictJson.Parse(entry.Line);
            if (metadata?.GetString("ev") == "session_started")
            {
                string manifest = Path.Combine(Root, route, "manifest.json"), temp = manifest + ".tmp";
                File.WriteAllText(temp, entry.Line, new UTF8Encoding(false));
                if (File.Exists(manifest)) File.Replace(temp, manifest, null); else File.Move(temp, manifest);
            }
            if (entry.Bytes.Length <= segmentLimit) { WriteSmall(entry.Bytes); return; }
            // Preserve a large sanitized record completely without exceeding the physical segment limit.
            // Consumers reassemble the base64 byte parts in order before parsing the original JSON.
            int bytesPerPart = (int)Math.Min(1024 * 1024, (segmentLimit - 2048) * 3 / 4);
            int parts = (entry.Bytes.Length + bytesPerPart - 1) / bytesPerPart;
            string id = Guid.NewGuid().ToString("N");
            for (int i = 0; i < parts; i++)
            {
                int offset = i * bytesPerPart, length = Math.Min(bytesPerPart, entry.Bytes.Length - offset);
                string line = JsonValue.NewObject().Set("ev", "trace_part").Set("schemaVersion", 4).Set("recordId", id)
                    .Set("saveLineageId", entry.Save).Set("sessionId", entry.Session).Set("part", i).Set("parts", parts)
                    .Set("contentB64", Convert.ToBase64String(entry.Bytes, offset, length)).ToJson() + "\n";
                WriteSmall(Encoding.UTF8.GetBytes(line));
            }
        }
        void WriteSmall(byte[] bytes)
        {
            if (stream == null || segmentBytes + bytes.Length > segmentLimit)
            {
                Close();
                string folder = Path.Combine(Root, route); Directory.CreateDirectory(folder);
                do { openPath = Path.Combine(folder, "events-" + (++segmentIndex).ToString("D6") + ".jsonl"); } while (File.Exists(openPath));
                stream = new FileStream(openPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
                segmentBytes = 0;
                File.WriteAllText(leasePath, Path.GetFileName(openPath)); nextLease = DateTime.MinValue;
                pendingBytes = bytes.Length; Prune(route.Split(Path.DirectorySeparatorChar)[0]); pendingBytes = 0;
            }
            stream.Write(bytes, 0, bytes.Length); segmentBytes += bytes.Length;
        }
        IEnumerable<DirectoryInfo> Owned() => new DirectoryInfo(Root).EnumerateDirectories().Where(d => File.Exists(Path.Combine(d.FullName, Marker)));
        void Prune(string active)
        {
            var saves = Owned().Where(d => d.Name != "_menu").OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d.FullName, Marker))).ToList();
            int count = saves.Count;
            foreach (var old in saves.AsEnumerable().Reverse())
                if (count > maxSaves && old.Name != active && !HasActiveSession(old.FullName)) { old.Delete(true); count--; }
            if (count > maxSaves) report?.Invoke("Trace retention deferred: more than " + maxSaves + " save lineages are active in other processes.");
            foreach (var save in Owned().ToList())
                PruneFiles(save.FullName, saveLimit, openPath, "save quota");
            PruneFiles(Root, globalLimit, openPath, "global quota");
        }
        void PruneFiles(string folder, long max, string protectedPath, string reason)
        {
            var files = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => IsOwnedFile(f) && (f.Extension == ".jsonl" || f.Extension == ".json"))
                .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name).ToList();
            long total = files.Sum(f => f.FullName == protectedPath ? Math.Max(f.Length, segmentLimit) : f.Length);
            string activeManifest = route == null ? null : Path.Combine(Root, route, "manifest.json");
            string own = route == null ? null : Path.GetFullPath(Path.Combine(Root, route));
            bool removed = false;
            try
            {
                // Finished sessions and lineages go first. Nothing of a live session (this process or another one) is
                // touched here: cutting segments out of a running session would silently lose part of that run.
                foreach (var file in files)
                {
                    if (total <= max - 1024) break; // reserve bounded marker/retention metadata
                    if (file.FullName == protectedPath || file.FullName == activeManifest || file.Name == "retention.json" || file.DirectoryName == own || InLiveSession(file)) continue;
                    total -= file.Length; file.Delete(); removed = true;
                }
                // Only this process's own session is left over the quota: the disk bound still wins, but the stream
                // says so first, so readers can tell that the oldest part of this session is gone.
                if (total > max - 1024 && stream != null && own != null && own.StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    var victims = new List<FileInfo>(); long freed = 0;
                    foreach (var file in files.Where(f => f.DirectoryName == own && f.Extension == ".jsonl" && f.FullName != protectedPath).OrderBy(f => f.Name))
                    {
                        if (total - freed <= max - 1024) break;
                        victims.Add(file); freed += file.Length;
                    }
                    if (victims.Count > 0 && Announce(reason + " (live session)", victims.Count, freed))
                        foreach (var file in victims) { file.Delete(); removed = true; }
                }
            }
            finally
            {
                // Persistent marker states explicitly that the trace no longer contains complete history.
                if (removed)
                    File.WriteAllText(Path.Combine(folder, "retention.json"), JsonValue.NewObject().Set("schemaVersion", 4).Set("ev", "trace_retention")
                        .Set("utc", DateTime.UtcNow.ToString("o")).Set("reason", reason).Set("historyIncomplete", true).ToJson());
            }
        }
        // Writes a trace_retention event into the open segment (it is fresh after a rotation) before segments are deleted.
        bool Announce(string reason, int segments, long bytes)
        {
            byte[] line = Encoding.UTF8.GetBytes(JsonValue.NewObject().Set("ev", "trace_retention").Set("schemaVersion", 4)
                .Set("utc", DateTime.UtcNow.ToString("o")).Set("runId", activeRun ?? "").Set("sessionId", route.Split(Path.DirectorySeparatorChar).Last())
                .Set("saveLineageId", route.Split(Path.DirectorySeparatorChar)[0]).Set("reason", reason)
                .Set("removedSegments", segments).Set("bytes", (double)bytes).Set("historyIncomplete", true).ToJson() + "\n");
            if (stream == null || segmentBytes + line.Length + pendingBytes > segmentLimit) return false; // never push the record about to be written over the segment limit
            stream.Write(line, 0, line.Length); segmentBytes += line.Length; stream.Flush();
            return true;
        }
        bool IsOwnedFile(FileInfo file)
        {
            var parent = file.Directory;
            while (parent != null && parent.FullName != Root)
            { if (File.Exists(Path.Combine(parent.FullName, Marker))) return true; parent = parent.Parent; }
            return false;
        }
        static bool LiveLease(string path) => File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(90);
        static bool HasActiveSession(string folder) => Directory.EnumerateFiles(folder, ".active", SearchOption.AllDirectories).Any(LiveLease);
        // Every file of a session whose lease is fresh belongs to a running process, not only its current segment.
        static bool InLiveSession(FileInfo file) => LiveLease(Path.Combine(file.DirectoryName, ".active"));
        void TouchLease()
        {
            if (leasePath == null || DateTime.UtcNow < nextLease) return;
            File.SetLastWriteTimeUtc(leasePath, DateTime.UtcNow); nextLease = DateTime.UtcNow.AddSeconds(15);
        }
        void ReleaseLease() { try { if (leasePath != null) File.Delete(leasePath); } catch { } leasePath = null; }
        void Close() { try { stream?.Dispose(); } catch { } stream = null; openPath = null; segmentBytes = 0; }
        public bool Flush(int timeoutMs = 2000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs); signal.Set();
            lock (gate)
            {
                while (queue.Count > 0 || writing)
                { int left = (int)(until - DateTime.UtcNow).TotalMilliseconds; if (left <= 0) return false; Monitor.Wait(gate, Math.Min(100, left)); }
                return true;
            }
        }
        public void Dispose()
        {
            lock (gate) stopping = true;
            signal.Set();
            if (worker.Join(2500)) { signal.Dispose(); directoryLock.Dispose(); }
            else { LastError = "Trace shutdown timed out; buffered records may be missing."; report?.Invoke(LastError); }
        }
    }
}
