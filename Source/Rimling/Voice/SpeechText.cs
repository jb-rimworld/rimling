using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Rimling.Voice
{
    // Turns chat text into something a voice can read aloud: strips markdown/markup/emojis, replaces URLs,
    // and splits into sentence chunks (≤ MaxChunkChars) so the first sentence can play while the rest is
    // still being synthesized. Pure functions (worker-safe).
    public static class SpeechText
    {
        public const int MaxChunkChars = 220;
        public const int MaxTotalChars = 2000;
        const int FirstChunkMinChars = 24;
        const int FirstChunkMergeLimit = 120;

        static readonly Regex codeBlock = new Regex(@"```[\s\S]*?(```|$)", RegexOptions.Compiled);
        static readonly Regex richTag = new Regex(@"</?(?:color|b|i|size|material|quad|u|s)(?:=[^>]*)?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex rwTag = new Regex(@"\(\*[A-Za-z_]+\)|\(/[A-Za-z_]+\)", RegexOptions.Compiled);
        static readonly Regex mdImage = new Regex(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
        static readonly Regex mdLink = new Regex(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
        static readonly Regex url = new Regex(@"\b(?:https?://|www\.)[^\s<>()\[\]]*[^\s<>()\[\].,;:!?'""]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex heading = new Regex(@"(?m)^[ \t]{0,3}#{1,6}[ \t]*", RegexOptions.Compiled);
        static readonly Regex quote = new Regex(@"(?m)^[ \t]*>[ \t]?", RegexOptions.Compiled);
        static readonly Regex bullet = new Regex(@"(?m)^[ \t]*(?:[-*+•]|\d{1,2}[.)])[ \t]+", RegexOptions.Compiled);
        static readonly Regex rule = new Regex(@"(?m)^[ \t]*[-*_=]{3,}[ \t]*$", RegexOptions.Compiled);
        static readonly Regex emphasis = new Regex(@"\*\*|__|~~|(?<!\w)[*_]+|[*_]+(?!\w)", RegexOptions.Compiled);
        static readonly Regex lineBreakNoPunct = new Regex(@"([^\s.!?…:;,])[ \t]*(?:\r?\n)+[ \t]*", RegexOptions.Compiled);
        static readonly Regex anyBreak = new Regex(@"\s*(?:\r?\n)+\s*", RegexOptions.Compiled);
        static readonly Regex spaces = new Regex(@"[ \t ]{2,}", RegexOptions.Compiled);
        static readonly Regex spaceBeforePunct = new Regex(@"\s+([.,!?;:…])", RegexOptions.Compiled);
        static readonly Regex dupPunct = new Regex(@"([.,;:])\1+", RegexOptions.Compiled);
        static readonly Regex emptyBrackets = new Regex(@"\(\s*\)|\[\s*\]", RegexOptions.Compiled);

        static readonly HashSet<string> abbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "e.g", "i.e", "z.b", "d.h", "u.a", "bzw", "ca", "dr", "mr", "mrs", "ms", "st", "vs", "nr", "prof", "inkl", "evtl", "ggf", "usw", "etc", "vgl", "sog", "approx"
        };

        // linkWord replaces URLs (e.g. "link"/"Link").
        public static string Sanitize(string text, string linkWord)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = text.Replace("\r\n", "\n");
            s = codeBlock.Replace(s, " ");
            s = richTag.Replace(s, "");
            s = rwTag.Replace(s, "");
            s = mdImage.Replace(s, "$1");
            s = mdLink.Replace(s, "$1");
            s = url.Replace(s, " " + (linkWord ?? "link") + " ");
            s = rule.Replace(s, "");
            s = heading.Replace(s, "");
            s = quote.Replace(s, "");
            s = bullet.Replace(s, "");
            s = emphasis.Replace(s, "");
            s = s.Replace("`", "").Replace("|", ", ").Replace("_", " ").Replace("*", "").Replace("#", "");
            s = StripSymbols(s);
            s = lineBreakNoPunct.Replace(s, "$1. ");
            s = anyBreak.Replace(s, " ");
            s = emptyBrackets.Replace(s, "");
            s = spaces.Replace(s, " ");
            s = spaceBeforePunct.Replace(s, "$1");
            s = dupPunct.Replace(s, "$1");
            s = s.Trim(' ', ',', ';', ':');
            if (s.Length > MaxTotalChars) s = CutAtSentence(s, MaxTotalChars);
            return s;
        }

        // Removes emojis (astral-plane chars), dingbats, arrows, shapes and invisible joiners.
        static string StripSymbols(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
                    continue;
                }
                if (char.IsLowSurrogate(c)) continue;
                int code = c;
                if ((code >= 0x2190 && code <= 0x21FF) ||   // arrows
                    (code >= 0x2300 && code <= 0x23FF) ||   // misc technical (⌛ ⏰)
                    (code >= 0x25A0 && code <= 0x27BF) ||   // shapes, misc symbols, dingbats
                    (code >= 0x2900 && code <= 0x297F) ||   // supplemental arrows
                    (code >= 0x2B00 && code <= 0x2BFF) ||   // misc symbols and arrows
                    (code >= 0xFE00 && code <= 0xFE0F) ||   // variation selectors
                    code == 0x200D || code == 0x20E3 || code == 0x200B || code == 0x2122 || code == 0x00AE || code == 0x00A9)
                {
                    sb.Append(' ');
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        static string CutAtSentence(string s, int max)
        {
            int cut = -1;
            for (int i = Math.Min(max, s.Length) - 1; i > max / 2; i--)
                if (s[i] == '.' || s[i] == '!' || s[i] == '?' || s[i] == '…') { cut = i + 1; break; }
            if (cut < 0) { cut = s.LastIndexOf(' ', Math.Min(max, s.Length) - 1); if (cut < max / 2) cut = max; }
            return s.Substring(0, Math.Min(cut, s.Length)).TrimEnd();
        }

        public static List<string> SplitSentences(string text)
        {
            var res = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return res;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c != '.' && c != '!' && c != '?' && c != '…') continue;
                // absorb runs like "?!" / "..." and closing quotes/brackets
                int j = i + 1;
                while (j < text.Length && (text[j] == '.' || text[j] == '!' || text[j] == '?' || text[j] == '…' || text[j] == '"' || text[j] == '\'' || text[j] == '»' || text[j] == '“' || text[j] == '”' || text[j] == ')')) j++;
                if (j < text.Length && !char.IsWhiteSpace(text[j])) { i = j - 1; continue; }   // "1.5", "v1.6"
                if (c == '.' && IsAbbreviationBefore(text, i)) { i = j - 1; continue; }
                string sentence = text.Substring(start, j - start).Trim();
                if (sentence.Length > 0) res.Add(sentence);
                start = j;
                i = j - 1;
            }
            if (start < text.Length)
            {
                string tail = text.Substring(start).Trim();
                if (tail.Length > 0) res.Add(tail);
            }
            return res;
        }

        static bool IsAbbreviationBefore(string text, int dotIndex)
        {
            int k = dotIndex - 1;
            while (k >= 0 && (char.IsLetter(text[k]) || text[k] == '.')) k--;
            string word = text.Substring(k + 1, dotIndex - k - 1);
            if (word.Length == 0) return false;
            if (abbreviations.Contains(word)) return true;
            if (word.Length == 1 && char.IsLetter(word[0])) return true;          // initials: "J. R. R."
            return word.Contains(".") && word.Length <= 5;                          // "z.B", "u.s"
        }

        // Sentence chunks for streaming synthesis. The first chunk stays short so audio starts quickly;
        // later chunks bundle sentences up to maxChars to save requests.
        public static List<string> SplitChunks(string text, int maxChars = MaxChunkChars)
        {
            var chunks = new List<string>();
            var sentences = new List<string>();
            foreach (var sen in SplitSentences(text))
            {
                if (sen.Length <= maxChars) sentences.Add(sen);
                else sentences.AddRange(SplitLong(sen, maxChars));
            }
            if (sentences.Count == 0) return chunks;

            int idx = 0;
            string first = sentences[idx++];
            while (idx < sentences.Count && first.Length < FirstChunkMinChars && first.Length + 1 + sentences[idx].Length <= FirstChunkMergeLimit)
                first = first + " " + sentences[idx++];
            chunks.Add(first);

            var cur = new StringBuilder();
            for (; idx < sentences.Count; idx++)
            {
                string sen = sentences[idx];
                if (cur.Length > 0 && cur.Length + 1 + sen.Length > maxChars)
                {
                    chunks.Add(cur.ToString());
                    cur.Clear();
                }
                if (cur.Length > 0) cur.Append(' ');
                cur.Append(sen);
            }
            if (cur.Length > 0) chunks.Add(cur.ToString());
            return chunks;
        }

        // Splits an over-long sentence at clause boundaries, then spaces, then hard.
        static List<string> SplitLong(string s, int maxChars)
        {
            var res = new List<string>();
            string rest = s;
            string[] seps = { "; ", ": ", ", ", " – ", " - ", " — " };
            while (rest.Length > maxChars)
            {
                int cut = -1;
                foreach (var sep in seps)
                {
                    int at = rest.LastIndexOf(sep, maxChars - 1, StringComparison.Ordinal);
                    if (at >= maxChars * 2 / 5) { cut = at + sep.TrimEnd().Length; break; }
                }
                if (cut < 0)
                {
                    int sp = rest.LastIndexOf(' ', maxChars - 1);
                    cut = sp >= maxChars / 3 ? sp : maxChars;
                }
                string part = rest.Substring(0, cut).Trim();
                if (part.Length > 0) res.Add(part);
                rest = rest.Substring(cut).Trim();
            }
            if (rest.Length > 0) res.Add(rest);
            return res;
        }
    }
}
