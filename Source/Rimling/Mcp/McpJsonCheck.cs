namespace Rimling.Mcp
{
    // Strict RFC 8259 syntax check for MCP request bodies, run BEFORE Core's JsonValue.Parse.
    //
    // Why: Core's parser is deliberately tolerant (it silently returns a partial object for input such as
    // {"a": ) which is right for sloppy LLM provider output but wrong for JSON-RPC, where malformed input must
    // be answered with -32700 "Parse error" instead of a misleading -32600. The check also caps the nesting
    // depth, so a hostile or buggy client cannot push the recursive Core parser into a stack overflow (which
    // would take the whole game down on Mono). Recursion here is bounded by MaxDepth as well.
    //
    // One small object plus the error message per call; linear in the body length (bodies are capped at 1 MB).
    internal sealed class McpJsonCheck
    {
        public const int MaxDepth = 64;

        readonly string s;
        int p;
        string error;

        McpJsonCheck(string text) { s = text; }

        // Returns null when `text` is exactly one well-formed JSON value, else a short English reason
        // including the character offset (for the JSON-RPC error message).
        public static string Validate(string text)
        {
            if (string.IsNullOrEmpty(text)) return "the request body is empty";
            var c = new McpJsonCheck(text);
            if (!c.Value(0)) return c.error;
            c.Ws();
            if (c.p < c.s.Length) return "unexpected data after the JSON value at character " + c.p;
            return null;
        }

        bool Fail(string reason)
        {
            if (error == null) error = reason + " at character " + p;
            return false;
        }

        void Ws()
        {
            while (p < s.Length)
            {
                char ch = s[p];
                if (ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r') p++;
                else break;
            }
        }

        bool Value(int depth)
        {
            Ws();
            if (p >= s.Length) return Fail("unexpected end of input");
            char c = s[p];
            switch (c)
            {
                case '{': return Obj(depth + 1);
                case '[': return Arr(depth + 1);
                case '"': return Str();
                case 't': return Lit("true");
                case 'f': return Lit("false");
                case 'n': return Lit("null");
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return Num();
                    return Fail("unexpected character");
            }
        }

        bool Obj(int depth)
        {
            if (depth > MaxDepth) return Fail("nesting deeper than " + MaxDepth + " levels");
            p++;   // {
            Ws();
            if (p < s.Length && s[p] == '}') { p++; return true; }
            while (true)
            {
                Ws();
                if (p >= s.Length) return Fail("unexpected end of input (unclosed object)");
                if (s[p] != '"') return Fail("expected a quoted key");
                if (!Str()) return false;
                Ws();
                if (p >= s.Length || s[p] != ':') return Fail("expected ':' after a key");
                p++;
                if (!Value(depth)) return false;
                Ws();
                if (p >= s.Length) return Fail("unexpected end of input (unclosed object)");
                if (s[p] == ',') { p++; continue; }
                if (s[p] == '}') { p++; return true; }
                return Fail("expected ',' or '}'");
            }
        }

        bool Arr(int depth)
        {
            if (depth > MaxDepth) return Fail("nesting deeper than " + MaxDepth + " levels");
            p++;   // [
            Ws();
            if (p < s.Length && s[p] == ']') { p++; return true; }
            while (true)
            {
                if (!Value(depth)) return false;
                Ws();
                if (p >= s.Length) return Fail("unexpected end of input (unclosed array)");
                if (s[p] == ',') { p++; continue; }
                if (s[p] == ']') { p++; return true; }
                return Fail("expected ',' or ']'");
            }
        }

        bool Str()
        {
            p++;   // opening quote
            while (p < s.Length)
            {
                char c = s[p];
                if (c == '"') { p++; return true; }
                if (c < 0x20) return Fail("unescaped control character in a string");
                if (c != '\\') { p++; continue; }
                p++;   // backslash
                if (p >= s.Length) break;
                char e = s[p];
                switch (e)
                {
                    case '"': case '\\': case '/': case 'b': case 'f': case 'n': case 'r': case 't':
                        p++;
                        break;
                    case 'u':
                        p++;
                        for (int i = 0; i < 4; i++, p++)
                            if (p >= s.Length || !IsHex(s[p])) return Fail("invalid \\u escape");
                        break;
                    default:
                        return Fail("invalid escape sequence");
                }
            }
            return Fail("unterminated string");
        }

        bool Num()
        {
            if (s[p] == '-') p++;
            if (p >= s.Length) return Fail("incomplete number");
            if (s[p] == '0') p++;
            else if (s[p] >= '1' && s[p] <= '9') { while (p < s.Length && IsDigit(s[p])) p++; }
            else return Fail("invalid number");
            if (p < s.Length && s[p] == '.')
            {
                p++;
                if (p >= s.Length || !IsDigit(s[p])) return Fail("invalid number (digit expected after '.')");
                while (p < s.Length && IsDigit(s[p])) p++;
            }
            if (p < s.Length && (s[p] == 'e' || s[p] == 'E'))
            {
                p++;
                if (p < s.Length && (s[p] == '+' || s[p] == '-')) p++;
                if (p >= s.Length || !IsDigit(s[p])) return Fail("invalid number (digit expected in exponent)");
                while (p < s.Length && IsDigit(s[p])) p++;
            }
            return true;
        }

        bool Lit(string word)
        {
            if (p + word.Length <= s.Length && string.CompareOrdinal(s, p, word, 0, word.Length) == 0)
            {
                p += word.Length;
                return true;
            }
            return Fail("invalid literal");
        }

        static bool IsDigit(char c) => c >= '0' && c <= '9';
        static bool IsHex(char c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    }
}
