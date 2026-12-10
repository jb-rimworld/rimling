using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    internal enum ErrorKind { Cancelled, Timeout, Auth, Credits, RateLimit, Network, ModelUnavailable, ContextTooSmall, Other }

    // Pure string helpers (thread-safe, no Verse/Unity calls) - except RefreshErrorSignatures, which reads the
    // translations on the main thread.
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
            t = StripControl(t);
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

        // Removes control characters (kept: newline and tab). They are invisible in the UI and would make the savegame
        // unwritable (XML), e.g. a \u0001 the model sent as a JSON escape.
        public static string StripControl(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool bad = (c < ' ' && c != '\n' && c != '\t') || c == '\u007F' || c == '\uFFFE' || c == '\uFFFF';
                if (bad) { if (sb == null) { sb = new StringBuilder(s.Length); sb.Append(s, 0, i); } continue; }
                sb?.Append(c);
            }
            return sb == null ? s : sb.ToString();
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

        // Never cuts an emoji (surrogate pair) in half: a lone surrogate would make the savegame unwritable.
        public static string Trunc(string s, int n)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= n) return s ?? "";
            return s.Substring(0, XmlSafe.SafeCutIndex(s, Math.Max(0, n))) + "…";
        }

        public static string OneLine(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Trunc(s.Replace("\r", " ").Replace("\n", " ").Trim(), n);
        }

        // Player-facing dollar amount in the game language's format ("$0.50" / "0,50 $"). MAIN THREAD (Translate).
        public static string Money(double usd)
        {
            if (double.IsNaN(usd) || double.IsInfinity(usd) || usd < 0) usd = 0;
            usd = Math.Round(usd, 6);   // float caps like 0.01f would otherwise print as 0.010
            string fmt = usd == 0 || usd >= 0.01 ? "0.00" : usd >= 0.001 ? "0.000" : "0.0000";
            string num = usd.ToString(fmt, CultureInfo.InvariantCulture);
            try
            {
                string sep = "Rimling.Brain.DecimalSeparator".Translate().RawText;
                if (!string.IsNullOrEmpty(sep) && sep != "." && sep.Length <= 2) num = num.Replace(".", sep);
                return "Rimling.Brain.UsdFormat".Translate(num).Resolve();
            }
            catch { return "$" + num; }
        }

        public static string Inv(double d, string fmt = "0.##") => d.ToString(fmt, CultureInfo.InvariantCulture);

        // ---------- errors ----------

        // The chat backends return finished, translated sentences (Rimling.Llm.Err.* / Rimling.Cli.Err.*) that say
        // what to do. To recognise them in ANY language, the literal parts of each translation (the text around the
        // {0}, {1} placeholders) are captured on the main thread; a backend error that contains all parts of a key
        // came from that key. Read from any thread (the table is replaced, never changed).
        sealed class ErrSig { public string Key; public ErrorKind Kind; public string[] Parts; public int Weight; }
        static volatile ErrSig[] errSigs = new ErrSig[0];
        static object errSigLanguage;
        static readonly Regex Placeholder = new Regex(@"\{\d+\}", RegexOptions.Compiled);
        static readonly string[] ErrPrefixes = { "Rimling.Llm.Err.", "Rimling.Cli.Err." };

        // MAIN THREAD. Cheap when the language did not change.
        public static void RefreshErrorSignatures()
        {
            try
            {
                var active = LanguageDatabase.activeLanguage;
                if (active == null || ReferenceEquals(active, errSigLanguage)) return;
                var keys = new HashSet<string>();
                foreach (var lang in new[] { active, LanguageDatabase.defaultLanguage })
                {
                    if (lang?.keyedReplacements == null) continue;
                    foreach (var k in lang.keyedReplacements.Keys)
                        if (k != null && (k.StartsWith(ErrPrefixes[0], StringComparison.Ordinal) || k.StartsWith(ErrPrefixes[1], StringComparison.Ordinal))) keys.Add(k);
                }
                var list = new List<ErrSig>();
                foreach (var k in keys)
                {
                    string raw;
                    try { raw = k.Translate().RawText; } catch { continue; }
                    if (string.IsNullOrEmpty(raw) || raw == k) continue;
                    var parts = new List<string>();
                    int weight = 0;
                    foreach (var piece in Placeholder.Split(raw))
                    {
                        string t = piece.Trim();
                        if (t.Length < 4) continue;   // "(", ": " … say nothing
                        parts.Add(t);
                        weight += t.Length;
                    }
                    if (parts.Count == 0 || weight < 8) continue;
                    list.Add(new ErrSig { Key = k, Kind = KindOfKey(k), Parts = parts.ToArray(), Weight = weight });
                }
                errSigs = list.ToArray();
                errSigLanguage = active;
            }
            catch (Exception e) { BrainLog.Exception("error texts", e); }
        }

        static ErrorKind KindOfKey(string key)
        {
            string n = key.Substring(key.LastIndexOf('.') + 1);
            switch (n)
            {
                case "Cancelled": return ErrorKind.Cancelled;
                case "Timeout": return ErrorKind.Timeout;
                case "KeyRejected": case "KeyRejectedCustom": case "NotSignedIn": case "AgyNotSignedIn": return ErrorKind.Auth;
                case "NoCredits": case "NoCreditsCustom": return ErrorKind.Credits;
                case "RateLimited": case "Limit": return ErrorKind.RateLimit;
                case "Network": return ErrorKind.Network;
                case "ModelUnavailable": case "Model": return ErrorKind.ModelUnavailable;
                case "LocalContext": case "LocalContextUnknown": return ErrorKind.ContextTooSmall;
                default: return ErrorKind.Other;
            }
        }

        // Finds the backend error text this error was made from. friendly = it is one of the backends' translated,
        // player-facing sentences (show it as it is). Any thread.
        public static ErrorKind Classify(string error, out bool friendly)
        {
            friendly = false;
            if (string.IsNullOrEmpty(error)) return ErrorKind.Other;
            ErrSig best = null;
            foreach (var sig in errSigs)
            {
                bool all = true;
                foreach (var part in sig.Parts)
                    if (error.IndexOf(part, StringComparison.Ordinal) < 0) { all = false; break; }
                if (!all) continue;
                // Wrappers ("Something went wrong: {0}", "{0} The backup model didn't work either.") lose against
                // the specific error inside them.
                if (best == null || (best.Kind == ErrorKind.Other && sig.Kind != ErrorKind.Other)
                    || ((best.Kind == ErrorKind.Other) == (sig.Kind == ErrorKind.Other) && sig.Weight > best.Weight)) best = sig;
            }
            if (best != null)
            {
                friendly = true;
                return best.Kind != ErrorKind.Other ? best.Kind : ClassifyEnglish(error);
            }
            return ClassifyEnglish(error);
        }

        public static ErrorKind Classify(string error) => Classify(error, out _);

        // Keyword fallback for untranslated texts (exceptions, provider messages, the Brain's own English errors).
        static ErrorKind ClassifyEnglish(string error)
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
