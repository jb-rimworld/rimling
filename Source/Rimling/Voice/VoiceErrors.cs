using System;
using System.Text.RegularExpressions;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // What went wrong with a voice request, in categories we can explain to non-technical players.
    public enum VoiceErrorKind
    {
        None, NotConfigured, Auth, Credits, RateLimit, Timeout, Network, BadVoice, BadModel,
        Privacy, Unsupported, NoAudio, Process, Cancelled, Provider
    }

    public static class VoiceErrors
    {
        // Classifies an HTTP failure. Worker-safe (no Verse/Unity calls).
        public static VoiceErrorKind Classify(HttpResult r, out string detail)
        {
            detail = null;
            if (r == null) { detail = "no response"; return VoiceErrorKind.Network; }
            if (r.Error != null)
            {
                detail = Clean(r.Error);
                if (r.Error == "cancelled") return VoiceErrorKind.Cancelled;
                if (r.Error.StartsWith("timeout", StringComparison.OrdinalIgnoreCase)) return VoiceErrorKind.Timeout;
                return VoiceErrorKind.Network;
            }
            string msg = ExtractMessage(r.Body);
            detail = Clean(string.IsNullOrEmpty(msg) ? "HTTP " + r.Status : "HTTP " + r.Status + ": " + msg);
            string low = (msg ?? "").ToLowerInvariant();
            bool privacy = low.Contains("zdr") || low.Contains("data policy") || low.Contains("data retention") || low.Contains("no endpoints");
            switch (r.Status)
            {
                case 401: return VoiceErrorKind.Auth;
                case 402: return VoiceErrorKind.Credits;
                case 403: return privacy ? VoiceErrorKind.Privacy : (low.Contains("limit") ? VoiceErrorKind.Credits : VoiceErrorKind.Auth);
                case 408: case 504: case 524: return VoiceErrorKind.Timeout;
                case 429: return VoiceErrorKind.RateLimit;
            }
            if (privacy) return VoiceErrorKind.Privacy;
            if (low.Contains("voice")) return VoiceErrorKind.BadVoice;
            if (low.Contains("response_format") || low.Contains("format")) return VoiceErrorKind.Unsupported;
            if (r.Status == 404 || low.Contains("not a valid model") || low.Contains("model not found") || low.Contains("invalid model") || low.Contains("no such model"))
                return VoiceErrorKind.BadModel;
            return VoiceErrorKind.Provider;
        }

        // Whether trying another model could help (as opposed to key/credit/network problems).
        public static bool WorthFallback(VoiceErrorKind k)
        {
            switch (k)
            {
                case VoiceErrorKind.BadModel:
                case VoiceErrorKind.BadVoice:
                case VoiceErrorKind.Provider:
                case VoiceErrorKind.Timeout:
                case VoiceErrorKind.Privacy:
                case VoiceErrorKind.Unsupported:
                case VoiceErrorKind.NoAudio:
                case VoiceErrorKind.RateLimit:
                    return true;
                default:
                    return false;
            }
        }

        // Pulls a human message out of a provider error body ({"error":{"message":…}} and friends).
        public static string ExtractMessage(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            var j = JsonValue.ParseOrNull(body);
            if (j != null && j.IsObject)
            {
                var err = j["error"];
                if (err != null)
                {
                    if (err.IsObject)
                    {
                        var m = err.GetString("message");
                        if (!string.IsNullOrEmpty(m)) return m;
                    }
                    else if (err.IsString) return err.Str;
                }
                var msg = j.GetString("message") ?? j.GetString("detail");
                if (!string.IsNullOrEmpty(msg)) return msg;
                var det = j["detail"];
                if (det != null && !det.IsNull) return det.ToJson();
            }
            return body.Length > 160 ? body.Substring(0, 160) : body;
        }

        // Makes a detail string safe for logs and for GrammarResolver formatting (no braces/newlines/keys).
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = RLog.Redact(s);
            s = Regex.Replace(s, @"[\{\}\[\]\r\n\t]+", " ");
            s = Regex.Replace(s, @"\s{2,}", " ").Trim();
            return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
        }

        // MAIN THREAD: plain-language explanation for the player.
        public static string Explain(VoiceErrorKind kind, string detail)
        {
            switch (kind)
            {
                case VoiceErrorKind.None: return "Rimling.Voice.Err.Provider".Translate().Formatted(Clean(detail));
                case VoiceErrorKind.Provider: return "Rimling.Voice.Err.Provider".Translate().Formatted(Clean(detail));
                case VoiceErrorKind.Process: return "Rimling.Voice.Err.Process".Translate().Formatted(Clean(detail));
                default: return ("Rimling.Voice.Err." + kind).Translate();
            }
        }
    }
}
