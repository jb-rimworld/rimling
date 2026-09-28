using System;
using System.Text.RegularExpressions;
using Verse;

namespace Rimling.Core
{
    // Central logging. Verbose output only when Settings.debugLog is on. Every line is passed through Redact
    // before it reaches the log (players upload Player.log with bug reports), but never pass secrets here anyway.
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
                line = Redact(line);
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

        // Key-shaped tokens of common providers (OpenAI/OpenRouter/Anthropic "sk-", Google "AIza", Groq "gsk_",
        // xAI "xai-"), bearer headers and key/token query parameters in URLs.
        static readonly Regex SecretPatterns = new Regex(
            @"(?<![A-Za-z0-9])(sk-[A-Za-z0-9_\-]{6})[A-Za-z0-9_\-]+" +
            @"|(Bearer\s+)[A-Za-z0-9_\-\.=/+]{8,}" +
            @"|(?<![A-Za-z0-9])(AIza[0-9A-Za-z_\-]{4})[0-9A-Za-z_\-]{8,}" +
            @"|(?<![A-Za-z0-9])(gsk_[A-Za-z0-9]{4})[A-Za-z0-9]{8,}" +
            @"|(?<![A-Za-z0-9])(xai-[A-Za-z0-9]{4})[A-Za-z0-9]{8,}" +
            @"|([?&](?i:key|api_key|apikey|api-key|token|access_token|auth)=)[^&\s""'<>\\]+",
            RegexOptions.Compiled);

        // Redacts the secrets Rimling knows (configured keys, the MCP tokens) exactly, plus anything that looks
        // like a key or token. Safe on any thread.
        public static string Redact(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            try
            {
                var st = RimlingMod.Settings;
                if (st != null)
                {
                    s = Mask(s, st.openRouterKey);
                    s = Mask(s, st.customTextKey);
                    s = Mask(s, st.customSttKey);
                    s = Mask(s, st.customTtsKey);
                    s = Mask(s, st.cliCompatKey);
                }
                var mcp = RimlingServices.Mcp;
                if (mcp != null)
                {
                    s = Mask(s, mcp.Token);
                    s = Mask(s, mcp.AgentToken);
                }
            }
            catch { }
            return SecretPatterns.Replace(s, m =>
            {
                for (int g = 1; g < m.Groups.Count; g++)
                    if (m.Groups[g].Success) return m.Groups[g].Value + "…";
                return "…";
            });
        }

        static string Mask(string s, string secret)
        {
            if (string.IsNullOrEmpty(secret)) return s;
            secret = secret.Trim();
            if (secret.Length < 8 || s.IndexOf(secret, StringComparison.Ordinal) < 0) return s;
            return s.Replace(secret, "[redacted]");
        }
    }
}
