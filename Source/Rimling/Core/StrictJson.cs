using System;
using System.Text.RegularExpressions;

namespace Rimling.Core
{
    // Network tool arguments must be a complete JSON document; the legacy convenience parser is intentionally tolerant.
    public static class StrictJson
    {
        static readonly Regex Number = new Regex(@"\G-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?", RegexOptions.CultureInvariant);
        public static JsonValue Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            try { int i = 0; Value(text, ref i, 0); Space(text, ref i); return i == text.Length ? JsonValue.ParseOrNull(text) : null; }
            catch (FormatException) { return null; }
        }
        static void Space(string s, ref int i) { while (i < s.Length && (s[i] == ' ' || s[i] == '\n' || s[i] == '\r' || s[i] == '\t')) i++; }
        static void Need(bool valid) { if (!valid) throw new FormatException(); }
        static void String(string s, ref int i)
        {
            Need(i < s.Length && s[i++] == '"');
            while (i < s.Length)
            {
                char c = s[i++]; if (c == '"') return;
                Need(c >= 32);
                if (c != '\\') continue;
                Need(i < s.Length); char escape = s[i++];
                if (escape == 'u') { for (int n = 0; n < 4; n++) { Need(i < s.Length && Uri.IsHexDigit(s[i])); i++; } }
                else Need("\"\\/bfnrt".IndexOf(escape) >= 0);
            }
            throw new FormatException();
        }
        static void Value(string s, ref int i, int depth)
        {
            Need(depth < 64); Space(s, ref i); Need(i < s.Length);
            char c = s[i];
            if (c == '"') { String(s, ref i); return; }
            if (c == '{' || c == '[')
            {
                bool obj = c == '{'; char end = obj ? '}' : ']'; i++; Space(s, ref i);
                if (i < s.Length && s[i] == end) { i++; return; }
                while (true)
                {
                    Space(s, ref i);
                    if (obj) { String(s, ref i); Space(s, ref i); Need(i < s.Length && s[i++] == ':'); }
                    Value(s, ref i, depth + 1); Space(s, ref i); Need(i < s.Length);
                    char separator = s[i++]; if (separator == end) return; Need(separator == ',');
                }
            }
            foreach (string literal in new[] { "true", "false", "null" })
                if (i + literal.Length <= s.Length && string.CompareOrdinal(s, i, literal, 0, literal.Length) == 0) { i += literal.Length; return; }
            var number = Number.Match(s, i); Need(number.Success); i += number.Length;
        }
    }
}
