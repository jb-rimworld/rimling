using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Llm
{
    // Thread-safe record of money spent (USD) with timestamps, for the hourly/daily caps.
    // Persisted to <RimWorld config>/Rimling/spend.json so a restart does not reset "today".
    public sealed class SpendLedger
    {
        struct Entry { public DateTime Utc; public double Usd; public string Purpose; }

        readonly List<Entry> entries = new List<Entry>();
        readonly object gate = new object();
        string filePath;
        bool dirty;
        DateTime lastWriteUtc = DateTime.MinValue;
        int writing;

        // MAIN THREAD (GenFilePaths may create folders).
        public void Load()
        {
            try
            {
                string dir = Path.Combine(Verse.GenFilePaths.ConfigFolderPath, "Rimling");
                Directory.CreateDirectory(dir);
                filePath = Path.Combine(dir, "spend.json");
                if (!File.Exists(filePath)) return;
                var j = JsonValue.Parse(File.ReadAllText(filePath));
                var arr = j?["entries"];
                if (arr == null || !arr.IsArray) return;
                var cutoff = DateTime.UtcNow.AddHours(-26);
                lock (gate)
                {
                    foreach (var e in arr.Arr)
                    {
                        if (e == null || !e.IsArray || e.Count < 2) continue;
                        var t = DateTimeOffset.FromUnixTimeMilliseconds((long)e[0].AsDouble()).UtcDateTime;
                        double usd = e[1].AsDouble();
                        if (t < cutoff || usd <= 0 || double.IsNaN(usd)) continue;
                        entries.Add(new Entry { Utc = t, Usd = usd, Purpose = e[2]?.AsString("") ?? "" });
                    }
                }
            }
            catch (Exception e) { RLog.Warn("could not read the spend log (starting fresh): " + e.Message); }
        }

        public void Record(double usd, string purpose)
        {
            if (usd <= 0 || double.IsNaN(usd) || double.IsInfinity(usd)) return;
            lock (gate)
            {
                entries.Add(new Entry { Utc = DateTime.UtcNow, Usd = usd, Purpose = purpose ?? "" });
                Prune();
                dirty = true;
            }
        }

        public double LastHour() => SumSince(DateTime.UtcNow.AddHours(-1), null);
        public double Today() => SumSince(DateTime.Today.ToUniversalTime(), null);
        public double LastHourFor(string purpose) => SumSince(DateTime.UtcNow.AddHours(-1), purpose);

        double SumSince(DateTime utc, string purpose)
        {
            double sum = 0;
            lock (gate)
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    var e = entries[i];
                    if (e.Utc < utc) break;   // entries are chronological
                    if (purpose == null || e.Purpose == purpose) sum += e.Usd;
                }
            return sum;
        }

        void Prune()
        {
            var cutoff = DateTime.UtcNow.AddHours(-26);
            int n = 0;
            while (n < entries.Count && entries[n].Utc < cutoff) n++;
            if (n > 0) entries.RemoveRange(0, n);
        }

        // Any thread. Writes at most every few seconds, off the main thread.
        public void FlushIfDirty(bool force = false)
        {
            if (filePath == null) return;
            string json;
            lock (gate)
            {
                if (!dirty) return;
                if (!force && (DateTime.UtcNow - lastWriteUtc).TotalSeconds < 5) return;
                dirty = false;
                lastWriteUtc = DateTime.UtcNow;
                Prune();
                var arr = JsonValue.NewArray();
                foreach (var e in entries)
                {
                    var row = JsonValue.NewArray();
                    row.Add(JsonValue.Of((double)new DateTimeOffset(e.Utc).ToUnixTimeMilliseconds()));
                    row.Add(JsonValue.Of(e.Usd));
                    row.Add(JsonValue.Of(e.Purpose));
                    arr.Add(row);
                }
                json = JsonValue.NewObject().Set("v", 1).Set("entries", arr).ToJson();
            }
            string path = filePath;
            if (force) { Write(path, json); return; }
            if (System.Threading.Interlocked.CompareExchange(ref writing, 1, 0) != 0) { lock (gate) dirty = true; return; }
            Task.Run(() => { try { Write(path, json); } finally { writing = 0; } });
        }

        static void Write(string path, string json)
        {
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception e) { RLog.Debug("spend log write failed: " + e.Message); }
        }
    }
}
