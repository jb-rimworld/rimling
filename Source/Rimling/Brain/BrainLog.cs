using System;
using System.Collections.Generic;
using System.Diagnostics;
using Rimling.Core;

namespace Rimling.Brain
{
    // Throttled logging for the Brain: a repeating problem is logged at most once per minute per key.
    // Safe to call from any thread. Messages are redacted (keys/tokens) before they reach the log.
    internal static class BrainLog
    {
        static readonly Dictionary<string, double> last = new Dictionary<string, double>();
        static readonly object gate = new object();
        static readonly Stopwatch clock = Stopwatch.StartNew();

        public static void Warn(string key, string message)
        {
            if (!ShouldLog(key)) return;
            RLog.Warn(RLog.Redact(message ?? key));
        }

        public static void Exception(string key, Exception e)
        {
            if (!ShouldLog(key)) return;
            RLog.Warn(RLog.Redact("Brain " + key + ": " + e));
        }

        public static void Debug(string message)
        {
            if (RLog.Verbose) RLog.Debug(RLog.Redact("Brain: " + message));
        }

        static bool ShouldLog(string key)
        {
            key = key ?? "";
            double now = clock.Elapsed.TotalSeconds;
            lock (gate)
            {
                if (last.TryGetValue(key, out var t) && now - t < 60.0) return false;
                last[key] = now;
                if (last.Count > 200) last.Clear();
            }
            return true;
        }
    }
}
