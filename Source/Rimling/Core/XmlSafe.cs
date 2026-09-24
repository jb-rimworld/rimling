using System.Text;

namespace Rimling.Core
{
    // Text that goes into a savegame or the settings file must be valid XML 1.0: RimWorld writes saves with an
    // XmlWriter that checks characters, so ONE control character (valid in JSON as \u0001) or a lone surrogate
    // (an emoji cut in half) makes every later save fail. Pure string helpers, safe on any thread.
    public static class XmlSafe
    {
        // Drops every character XML 1.0 cannot hold: C0 controls except tab/LF/CR, U+FFFE/U+FFFF and surrogates
        // that are not part of a valid pair. Returns the same instance when nothing had to change.
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int i = 0;
            while (i < s.Length)
            {
                int w = Width(s, i);
                if (w == 0) break;
                i += w;
            }
            if (i >= s.Length) return s;   // fast path: nothing to remove
            var sb = new StringBuilder(s.Length);
            sb.Append(s, 0, i);
            while (i < s.Length)
            {
                int w = Width(s, i);
                if (w == 0) { i++; continue; }
                sb.Append(s, i, w);
                i += w;
            }
            return sb.ToString();
        }

        // Length of the valid XML character (1, or 2 for a surrogate pair) starting at i; 0 = invalid.
        static int Width(string s, int i)
        {
            char c = s[i];
            if (c == '\t' || c == '\n' || c == '\r') return 1;
            if (c < ' ') return 0;
            if (char.IsHighSurrogate(c)) return i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 0;
            if (char.IsLowSurrogate(c)) return 0;
            if (c == '￾' || c == '￿') return 0;
            return 1;
        }

        // A cut position <= n that never splits a surrogate pair.
        public static int SafeCutIndex(string s, int n)
        {
            if (s == null) return 0;
            if (n <= 0) return 0;
            if (n >= s.Length) return s.Length;
            return char.IsHighSurrogate(s[n - 1]) && char.IsLowSurrogate(s[n]) ? n - 1 : n;
        }

        // First n characters (fewer if that would split an emoji), without an ellipsis.
        public static string SafeCut(string s, int n)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= n) return s ?? "";
            return s.Substring(0, SafeCutIndex(s, n));
        }
    }
}
