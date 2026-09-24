using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Rimling.Brain
{
    internal enum ErrorKind { Cancelled, Timeout, Auth, Credits, RateLimit, Network, ModelUnavailable, Other }

    // Pure string helpers (thread-safe, no Verse/Unity calls).
    internal static class BrainText
    {
        public const string ActionsMarker = "\n[actions: ";

        static readonly Regex ContextEcho = new Regex(@"\[CONTEXT\][\s\S]*?(\[/CONTEXT\]|$)", RegexOptions.Compiled);
        static readonly Regex Headings = new Regex(@"^\s{0,3}#{1,6}\s+", RegexOptions.Compiled | RegexOptions.Multiline);
        static readonly Regex Emphasis = new Regex(@"(\*\*|__|`)", RegexOptions.Compiled);
        static readonly Regex ManyNewlines = new Regex(@"\n{3,}", RegexOptions.Compiled);
        static readonly Regex ManySpaces = new Regex(@"[ \t]{2,}", RegexOptions.Compiled);
        static readonly Regex BookkeepingTags = new Regex(@"^\s*\[(actions|autopilot|OBSERVATION|RANDOM|AUTOPILOT)[^\]]*\]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // True when the model chose to stay quiet ("[silent]") or produced nothing.
        public static bool IsSilent(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            var t = text.Trim().Trim('"', '\'', '*', '`', '.', ' ').ToLowerInvariant();
            if (t.Length == 0) return true;
            return t == "[silent]" || t == "silent" || t.StartsWith("[silent]", StringComparison.Ordinal);
        }

        // Makes model output safe and tidy for the RimWorld UI: no markdown noise, no emojis, no echoed context.
        public static string CleanForDisplay(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string t = text.Replace("\r\n", "\n").Replace('\r', '\n');
            int markerAt = t.IndexOf(ActionsMarker, StringComparison.Ordinal);
            if (markerAt >= 0) t = t.Substring(0, markerAt);
            t = ContextEcho.Replace(t, "");
            t = BookkeepingTags.Replace(t, "");
            t = Headings.Replace(t, "");
            t = Emphasis.Replace(t, "");
            t = StripEmoji(t);
            t = ManySpaces.Replace(t, " ");
            t = ManyNewlines.Replace(t, "\n\n");
            return t.Trim();
        }

        // Removes characters RimWorld's font cannot render (emoji, pictographs, joiners, variation selectors).
        public static string StripEmoji(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c)) { if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++; continue; }
                if (char.IsLowSurrogate(c)) continue;
                if (c == '\u200D' || (c >= '\uFE00' && c <= '\uFE0F')) continue;
                if (c >= '\u2600' && c <= '\u27BF') continue;   // misc symbols + dingbats
                if (c >= '\u2B00' && c <= '\u2BFF') continue;   // arrows/stars used as emoji
                sb.Append(c);
            }
            return sb.ToString();
        }

        // Shortens text for the speech bubble: prefers a sentence end, then a word boundary.
        public static string BubbleText(string text, int max = 260)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string t = text.Trim();
            if (t.Length <= max) return t;
            int cut = -1;
            for (int i = max - 1; i >= max / 2; i--)
            {
                char c = t[i];
                if ((c == '.' || c == '!' || c == '?' || c == '\n') && (i + 1 >= t.Length || char.IsWhiteSpace(t[i + 1]))) { cut = i + 1; break; }
            }
            if (cut > 0) return t.Substring(0, cut).Trim() + " …";
            int sp = t.LastIndexOf(' ', max - 1);
            if (sp < max / 2) sp = max - 1;
            return t.Substring(0, sp).TrimEnd(',', ';', ':', ' ') + " …";
        }

        public static string Trunc(string s, int n)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= n) return s ?? "";
            return s.Substring(0, Math.Max(0, n)) + "…";
        }

        public static string OneLine(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Trunc(s.Replace("\r", " ").Replace("\n", " ").Trim(), n);
        }

        public static string Money(double usd)
        {
            if (usd <= 0) return "0 $";
            string fmt = usd < 0.01 ? "0.0000" : usd < 1 ? "0.000" : "0.00";
            return usd.ToString(fmt, CultureInfo.InvariantCulture) + " $";
        }

        public static string Inv(double d, string fmt = "0.##") => d.ToString(fmt, CultureInfo.InvariantCulture);

        public static ErrorKind Classify(string error)
        {
            if (string.IsNullOrEmpty(error)) return ErrorKind.Other;
            string e = error.ToLowerInvariant();
            if (e.Contains("cancel")) return ErrorKind.Cancelled;
            if (e.Contains("timeout") || e.Contains("timed out") || e.Contains("did not respond")) return ErrorKind.Timeout;
            if (e.Contains("401") || e.Contains("403") || e.Contains("unauthorized") || e.Contains("invalid api key") || e.Contains("no auth")
                || e.Contains("not logged in") || e.Contains("login") || e.Contains("authentication")) return ErrorKind.Auth;
            if (e.Contains("402") || e.Contains("credit") || e.Contains("insufficient") || e.Contains("quota") || e.Contains("payment")) return ErrorKind.Credits;
            if (e.Contains("429") || e.Contains("rate limit") || e.Contains("rate-limit") || e.Contains("too many requests") || e.Contains("usage limit")) return ErrorKind.RateLimit;
            if (e.Contains("404") || e.Contains("no endpoints") || e.Contains("model not found") || e.Contains("not a valid model")) return ErrorKind.ModelUnavailable;
            if (e.Contains("name resolution") || e.Contains("could not resolve") || e.Contains("connection") || e.Contains("network")
                || e.Contains("unreachable") || e.Contains("ssl") || e.Contains("socket")) return ErrorKind.Network;
            return ErrorKind.Other;
        }
    }
}
