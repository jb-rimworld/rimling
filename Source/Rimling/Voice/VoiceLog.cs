using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Voice
{
    // Thread-safe, throttled logging for the voice module: a repeating problem is logged at most once per minute.
    public static class VoiceLog
    {
        static readonly Dictionary<string, DateTime> lastByKey = new Dictionary<string, DateTime>();
        const double MinGapSeconds = 60;

        static bool Allow(string key)
        {
            var now = DateTime.UtcNow;
            lock (lastByKey)
            {
                if (lastByKey.TryGetValue(key, out var t) && (now - t).TotalSeconds < MinGapSeconds) return false;
                lastByKey[key] = now;
                return true;
            }
        }

        public static void Warn(string key, string message)
        {
            if (Allow(key)) RLog.Warn("[Voice] " + RLog.Redact(message));
        }

        public static void Error(string key, string message)
        {
            if (Allow(key)) RLog.Error("[Voice] " + RLog.Redact(message));
        }

        public static void Exception(string key, string where, Exception e)
        {
            if (Allow(key)) RLog.Warn("[Voice] " + where + ": " + RLog.Redact((e?.GetType().Name ?? "") + ": " + (e?.Message ?? "")) + (RLog.Verbose ? "\n" + e : ""));
        }

        public static void Debug(string message)
        {
            if (RLog.Verbose) RLog.Msg("[Voice] " + RLog.Redact(message));
        }
    }
}
