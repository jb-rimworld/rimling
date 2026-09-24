using System;
using Verse;

namespace Rimling.Core
{
    // Central logging. Verbose output only when Settings.debugLog is on. Never pass secrets here.
    public static class RLog
    {
        const string P = "[Rimling] ";
        public static bool Verbose => RimlingMod.Settings != null && RimlingMod.Settings.debugLog;
        public static void Msg(string s) { try { Log.Message(P + s); } catch { } }
        public static void Debug(string s) { if (Verbose) Msg(s); }
        public static void Warn(string s) { try { Log.Warning(P + s); } catch { } }
        public static void Error(string s) { try { Log.Error(P + s); } catch { } }
        public static void Exception(string where, Exception e) { try { Log.Warning(P + where + ": " + e); } catch { } }

        // Redacts anything that looks like a key/token before logging.
        public static string Redact(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return System.Text.RegularExpressions.Regex.Replace(s, @"(sk-[A-Za-z0-9_\-]{6})[A-Za-z0-9_\-]+|(Bearer\s+)[A-Za-z0-9_\-\.]+", m => m.Groups[1].Success ? m.Groups[1].Value + "…" : m.Groups[2].Value + "…");
        }
    }
}
