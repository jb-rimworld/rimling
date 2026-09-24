using System;
using Verse;

namespace Rimling.Core
{
    // Central logging. Verbose output only when Settings.debugLog is on. Never pass secrets here.
    public static class RLog
    {
        const string P = "[Rimling] ";
        public static bool Verbose => RimlingMod.Settings != null && RimlingMod.Settings.debugLog;
        // Verse.Log is not thread-safe (the debug log window enumerates it while drawing), so lines written
        // from worker threads are handed to the main thread.
        static void Write(int level, string line)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => Write(level, line)); return; }
            try
            {
                if (level == 0) Log.Message(line);
                else if (level == 1) Log.Warning(line);
                else Log.Error(line);
            }
            catch { }
        }
        public static void Msg(string s) => Write(0, P + s);
        public static void Debug(string s) { if (Verbose) Msg(s); }
        public static void Warn(string s) => Write(1, P + s);
        public static void Error(string s) => Write(2, P + s);
        public static void Exception(string where, Exception e) => Write(1, P + where + ": " + e);

        // Redacts anything that looks like a key/token before logging.
        public static string Redact(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return System.Text.RegularExpressions.Regex.Replace(s, @"(sk-[A-Za-z0-9_\-]{6})[A-Za-z0-9_\-]+|(Bearer\s+)[A-Za-z0-9_\-\.]+", m => m.Groups[1].Success ? m.Groups[1].Value + "…" : m.Groups[2].Value + "…");
        }
    }
}
