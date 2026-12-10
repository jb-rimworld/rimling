using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Rimling.Core;

namespace Rimling.Llm
{
    // Models on the player's own computer (LM Studio, Ollama, llama.cpp …) often have a chat template without real tool
    // support. They then WRITE the call into the answer instead of returning structured tool_calls, e.g.
    //   <tool_call>{"name":"get_overview","arguments":{}}</tool_call>            (Hermes / Qwen)
    //   [TOOL_REQUEST]{"name":…,"arguments":…}[END_TOOL_REQUEST]               (LM Studio's own default tool prompt)
    //   [TOOL_CALLS][{"name":…,"arguments":…}]   or   [TOOL_CALLS]name[ARGS]{…} (Mistral)
    //   <|python_tag|>{"name":…,"parameters":…}                                (Llama 3.x)
    //   ```json {"name":…,"arguments":…} ```   or bare JSON in the text
    //   ```tool_code\nget_overview(detail="short")\n```                         (Gemma, Python call syntax)
    // Extract turns such text into real tool calls, but ONLY for names that were offered in this request, and only when
    // the whole call parses. Ordinary prose or JSON that names no offered tool is never a call. Pure: no game access.
    public static class TextToolCalls
    {
        public sealed class Found
        {
            public readonly List<LlmToolCall> Calls = new List<LlmToolCall>();
            public string Visible = "";      // the text without the calls (what the player may see)
            public string Format = "";       // hermes | lmstudio | mistral | llama | json | python | qwen_xml
        }

        sealed class Span
        {
            public int Start, End;
            public string Format;
            public readonly List<LlmToolCall> Calls = new List<LlmToolCall>();
        }

        static readonly Regex Fence = new Regex(@"```[ \t]*([A-Za-z0-9_\-]*)[ \t]*\r?\n?([\s\S]*?)```", RegexOptions.Compiled);
        static readonly Regex EmptyFence = new Regex(@"```[A-Za-z0-9_\-]*\s*```", RegexOptions.Compiled);
        static readonly Regex StrayMarkers = new Regex(@"</?tool_call>|\[/?TOOL_CALLS\]|\[END_TOOL_REQUEST\]|\[TOOL_REQUEST\]|<\|python_tag\|>|<\|eom_id\|>|<\|eot_id\|>|<\|end_of_turn\|>|<end_of_turn>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex ManyBlankLines = new Regex(@"\n{3,}", RegexOptions.Compiled);
        static readonly HashSet<string> CallKeys = new HashSet<string> { "name", "arguments", "parameters", "type", "id", "function" };
        const int MaxScan = 400;   // bare-JSON candidates looked at per answer (answers are short; this only bounds hostile input)

        // null = no recognisable call of an offered tool (the answer stays exactly as it was).
        public static Found Extract(string text, ICollection<string> offered)
        {
            if (string.IsNullOrWhiteSpace(text) || offered == null || offered.Count == 0) return null;
            var names = new HashSet<string>(offered, StringComparer.Ordinal);
            var spans = new List<Span>();
            try
            {
                Tagged(text, "<tool_call>", "</tool_call>", "hermes", names, spans);
                Tagged(text, "[TOOL_REQUEST]", "[END_TOOL_REQUEST]", "lmstudio", names, spans);
                Mistral(text, names, spans);
                PythonTag(text, names, spans);
                Fences(text, names, spans);
                PythonList(text, names, spans);
                BareJson(text, names, spans);
            }
            catch (Exception) { return null; }   // never let a parser problem cost the player the answer
            if (spans.Count == 0) return null;
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));
            var found = new Found { Format = spans[0].Format };
            var visible = new StringBuilder();
            int at = 0, n = 0;
            string batch = Guid.NewGuid().ToString("N").Substring(0, 8);
            foreach (var s in spans)
            {
                visible.Append(text, at, s.Start - at);
                visible.Append('\n');
                at = s.End;
                bool first = true;
                foreach (var c in s.Calls)
                {
                    c.Id = "call_txt_" + batch + "_" + (n++);
                    c.FromText = true;
                    c.RawText = first ? text.Substring(s.Start, s.End - s.Start).Trim() : null;
                    first = false;
                    found.Calls.Add(c);
                }
            }
            visible.Append(text, at, text.Length - at);
            string v = StrayMarkers.Replace(visible.ToString(), "");
            v = EmptyFence.Replace(v, "");
            v = ManyBlankLines.Replace(v.Replace("\r\n", "\n"), "\n\n");
            found.Visible = v.Trim();
            return found;
        }

        // ---------------------------------------------------------------- detectors

        static bool Free(List<Span> spans, int start, int end)
        {
            foreach (var s in spans) if (start < s.End && end > s.Start) return false;
            return true;
        }

        static void Add(List<Span> spans, Span s)
        {
            if (s != null && s.Calls.Count > 0 && s.End > s.Start && Free(spans, s.Start, s.End)) spans.Add(s);
        }

        // <tool_call> … </tool_call> (closing tag optional: then one balanced JSON value after the opening tag)
        static void Tagged(string text, string open, string close, string format, HashSet<string> names, List<Span> spans)
        {
            int from = 0;
            while (from < text.Length)
            {
                int a = text.IndexOf(open, from, StringComparison.OrdinalIgnoreCase);
                if (a < 0) return;
                int bodyStart = a + open.Length;
                int b = text.IndexOf(close, bodyStart, StringComparison.OrdinalIgnoreCase);
                var span = new Span { Start = a, Format = format };
                if (b >= 0)
                {
                    string body = text.Substring(bodyStart, b - bodyStart).Trim();
                    span.End = b + close.Length;
                    if (!JsonCalls(body, names, span.Calls, false))
                    {
                        span.Calls.Clear();
                        if (QwenXml(body, names, span.Calls)) span.Format = "qwen_xml";
                    }
                    from = span.End;
                }
                else
                {
                    int j = SkipWs(text, bodyStart);
                    int end = Balanced(text, j);
                    if (end < 0) return;
                    if (!JsonCalls(text.Substring(j, end - j), names, span.Calls, false)) span.Calls.Clear();
                    span.End = end;
                    from = end;
                }
                Add(spans, span);
            }
        }

        // [TOOL_CALLS] [ {…}, … ]   or   [TOOL_CALLS]name[ARGS]{…}  (optionally [CALL_ID]id between), repeated
        static void Mistral(string text, HashSet<string> names, List<Span> spans)
        {
            const string marker = "[TOOL_CALLS]";
            int from = 0;
            while (from < text.Length)
            {
                int a = text.IndexOf(marker, from, StringComparison.Ordinal);
                if (a < 0) return;
                int j = SkipWs(text, a + marker.Length);
                var span = new Span { Start = a, Format = "mistral" };
                if (j < text.Length && (text[j] == '[' || text[j] == '{'))
                {
                    int end = Balanced(text, j);
                    if (end < 0) return;
                    if (!JsonCalls(text.Substring(j, end - j), names, span.Calls, false)) span.Calls.Clear();
                    span.End = end;
                }
                else
                {
                    int k = j;
                    while (k < text.Length && (char.IsLetterOrDigit(text[k]) || text[k] == '_' || text[k] == '-' || text[k] == '.')) k++;
                    string name = text.Substring(j, k - j);
                    int args = text.IndexOf("[ARGS]", k, StringComparison.Ordinal);
                    if (name.Length == 0 || args < 0 || args - k > 80) { from = a + marker.Length; continue; }
                    int jj = SkipWs(text, args + 6);
                    int end = Balanced(text, jj);
                    if (end < 0) return;
                    var call = MakeCall(name, StrictJson.Parse(text.Substring(jj, end - jj)), true, names);
                    if (call != null) span.Calls.Add(call);
                    span.End = end;
                }
                Add(spans, span);
                from = Math.Max(span.End, a + marker.Length);
            }
        }

        // <|python_tag|>{"name":…,"parameters":…}[; {…}]   or   <|python_tag|>name(key=value)
        static void PythonTag(string text, HashSet<string> names, List<Span> spans)
        {
            const string marker = "<|python_tag|>";
            int a = text.IndexOf(marker, StringComparison.Ordinal);
            if (a < 0) return;
            int j = SkipWs(text, a + marker.Length);
            var span = new Span { Start = a, Format = "llama" };
            if (j < text.Length && (text[j] == '{' || text[j] == '['))
            {
                int end = j;
                while (j < text.Length && (text[j] == '{' || text[j] == '['))
                {
                    int e = Balanced(text, j);
                    if (e < 0) break;
                    if (!JsonCalls(text.Substring(j, e - j), names, span.Calls, false)) { span.Calls.Clear(); return; }
                    end = e;
                    j = SkipWs(text, e);
                    if (j < text.Length && text[j] == ';') j = SkipWs(text, j + 1);
                }
                span.End = end;
            }
            else
            {
                int stop = text.IndexOf("<|", j, StringComparison.Ordinal);
                if (stop < 0) stop = text.Length;
                if (!PyCalls(text.Substring(j, stop - j), names, span.Calls)) return;
                span.End = stop;
            }
            Add(spans, span);
        }

        // ```lang … ``` : json-ish languages hold JSON calls, tool_code/python hold Python calls
        static void Fences(string text, HashSet<string> names, List<Span> spans)
        {
            foreach (Match m in Fence.Matches(text))
            {
                if (!Free(spans, m.Index, m.Index + m.Length)) continue;
                string lang = m.Groups[1].Value.ToLowerInvariant();
                string body = m.Groups[2].Value.Trim();
                if (body.Length == 0) continue;
                var span = new Span { Start = m.Index, End = m.Index + m.Length };
                bool explicitCall = lang == "tool_call" || lang == "tool_calls" || lang == "function_call" || lang == "tool_code" || lang == "tool";
                bool py = lang == "tool_code" || lang == "python" || lang == "py";
                if (py && PyCalls(body, names, span.Calls)) span.Format = "python";
                else
                {
                    span.Calls.Clear();
                    if (lang.Length > 0 && lang != "json" && !explicitCall && !py) continue;   // ```csharp etc. is code, not a call
                    if (!JsonCalls(body, names, span.Calls, !explicitCall)) continue;
                    span.Format = "json";
                }
                Add(spans, span);
            }
        }

        // The whole answer is a Python list of calls: [get_overview(), set_time_speed(speed="fast")]  (Llama 3.2 "pythonic")
        static void PythonList(string text, HashSet<string> names, List<Span> spans)
        {
            string t = text.Trim();
            if (t.Length < 4 || t[0] != '[' || t[t.Length - 1] != ']') return;
            int start = text.IndexOf('[');
            var span = new Span { Start = start, End = text.LastIndexOf(']') + 1, Format = "python" };
            if (!Free(spans, span.Start, span.End)) return;
            if (PyCalls(t, names, span.Calls)) Add(spans, span);
        }

        // A JSON object/array anywhere in the text that is exactly a call: {"name": offered, "arguments"|"parameters": …}
        static void BareJson(string text, HashSet<string> names, List<Span> spans)
        {
            // code in a fence of another language (```csharp, ```xml …) is code the model shows, never a call
            var code = new List<Span>();
            foreach (Match m in Fence.Matches(text))
            {
                string lang = m.Groups[1].Value.ToLowerInvariant();
                if (lang.Length > 0 && lang != "json" && lang != "tool_call" && lang != "tool_calls" && lang != "function_call" && lang != "tool")
                    code.Add(new Span { Start = m.Index, End = m.Index + m.Length });
            }
            int looked = 0;
            for (int i = 0; i < text.Length && looked < MaxScan; i++)
            {
                char c = text[i];
                if (c != '{' && c != '[') continue;
                if (!Free(spans, i, i + 1) || !Free(code, i, i + 1)) continue;
                looked++;
                int end = Balanced(text, i);
                if (end < 0) continue;
                var span = new Span { Start = i, End = end, Format = "json" };
                if (Free(spans, i, end) && JsonCalls(text.Substring(i, end - i), names, span.Calls, true))
                {
                    Add(spans, span);
                    i = end - 1;
                }
            }
        }

        // ---------------------------------------------------------------- JSON calls

        // requireArgs: in free text a call must say "arguments"/"parameters" (a bare {"name": "x"} is too ambiguous).
        static bool JsonCalls(string body, HashSet<string> names, List<LlmToolCall> into, bool requireArgs)
        {
            var v = StrictJson.Parse(body);
            if (v == null) return false;
            if (v.IsObject) return OneJsonCall(v, names, into, requireArgs);
            if (!v.IsArray || v.Count == 0) return false;
            int before = into.Count;
            foreach (var item in v.Arr)
            {
                if (item == null || !item.IsObject || !CallShaped(item)) { into.RemoveRange(before, into.Count - before); return false; }
                OneJsonCall(item, names, into, requireArgs);   // calls of tools that were not offered are left out
            }
            return into.Count > before;
        }

        static bool CallShaped(JsonValue o)
        {
            if (o.Has("function") && o["function"].IsObject) return o["function"]["name"]?.IsString == true;
            if (o["name"]?.IsString != true) return false;
            foreach (var k in o.Keys) if (!CallKeys.Contains(k)) return false;
            return true;
        }

        static bool OneJsonCall(JsonValue o, HashSet<string> names, List<LlmToolCall> into, bool requireArgs)
        {
            if (!CallShaped(o)) return false;
            var fn = o.Has("function") && o["function"].IsObject ? o["function"] : o;
            if (!ReferenceEquals(fn, o)) foreach (var k in fn.Keys) if (!CallKeys.Contains(k)) return false;
            string name = fn.GetString("name");
            bool hasArgs = fn.Obj.ContainsKey("arguments") || fn.Obj.ContainsKey("parameters");
            if (requireArgs && !hasArgs && ReferenceEquals(fn, o)) return false;
            var args = fn.Obj.ContainsKey("arguments") ? fn["arguments"] : fn.Obj.ContainsKey("parameters") ? fn["parameters"] : null;
            var call = MakeCall(name, args, true, names);
            if (call == null) return false;
            into.Add(call);
            return true;
        }

        // args: object, a JSON string holding an object, or null/absent (= no arguments).
        static LlmToolCall MakeCall(string name, JsonValue args, bool allowMissing, HashSet<string> names)
        {
            name = (name ?? "").Trim();
            if (name.StartsWith("functions.", StringComparison.Ordinal)) name = name.Substring(10);
            if (name.Length == 0 || !names.Contains(name)) return null;
            string json;
            if (args == null || args.IsNull) { if (!allowMissing) return null; json = "{}"; }
            else if (args.IsObject) json = args.ToJson();
            else if (args.IsString)
            {
                string s = (args.Str ?? "").Trim();
                if (s.Length == 0) json = "{}";
                else
                {
                    var inner = StrictJson.Parse(s);
                    if (inner == null || !inner.IsObject) return null;
                    json = inner.ToJson();
                }
            }
            else return null;
            return new LlmToolCall { Name = name, ArgumentsJson = json };
        }

        // ---------------------------------------------------------------- Qwen3-Coder XML

        static readonly Regex QwenFunction = new Regex(@"^\s*<function=([A-Za-z0-9_.\-]+)>([\s\S]*?)</function>\s*$", RegexOptions.Compiled);
        static readonly Regex QwenParameter = new Regex(@"<parameter=([A-Za-z0-9_\-]+)>([\s\S]*?)</parameter>", RegexOptions.Compiled);

        static bool QwenXml(string body, HashSet<string> names, List<LlmToolCall> into)
        {
            var m = QwenFunction.Match(body);
            if (!m.Success) return false;
            var args = JsonValue.NewObject();
            string rest = QwenParameter.Replace(m.Groups[2].Value, pm =>
            {
                string raw = pm.Groups[2].Value.Trim();
                args[pm.Groups[1].Value] = StrictJson.Parse(raw) ?? JsonValue.Of(raw);
                return "";
            });
            if (rest.Trim().Length > 0) return false;
            var call = MakeCall(m.Groups[1].Value, args, true, names);
            if (call == null) return false;
            into.Add(call);
            return true;
        }

        // ---------------------------------------------------------------- Python call syntax (Gemma tool_code, Llama pythonic)

        // One or more calls: name(key=literal, …), separated by newlines or ';', or a list [call, call]. An optional
        // print( … ) wrapper and a module prefix (default_api.name) are accepted. Positional arguments are not: the
        // names of the parameters would have to be guessed.
        public static bool PyCalls(string body, ICollection<string> offered, List<LlmToolCall> into)
        {
            var names = offered as HashSet<string> ?? new HashSet<string>(offered ?? new string[0], StringComparer.Ordinal);
            int before = into.Count;
            try
            {
                var p = new Py(body);
                p.Ws();
                bool list = p.Eat('[');
                while (true)
                {
                    p.Ws();
                    if (p.End) break;
                    if (list && p.Peek == ']') { p.Pos++; p.Ws(); break; }
                    var call = p.Call();
                    var made = MakeCall(call.Key, call.Value, true, names);
                    if (made == null) throw new FormatException();
                    into.Add(made);
                    p.Ws();
                    if (p.Eat(',') || p.Eat(';')) continue;
                    if (list && p.Peek == ']') continue;
                    if (!list && !p.End) continue;   // newline-separated calls (Ws ate the newline)
                }
                if (!p.End) throw new FormatException();
            }
            catch (FormatException) { into.RemoveRange(before, into.Count - before); return false; }
            return into.Count > before;
        }

        sealed class Py
        {
            readonly string s;
            public int Pos;
            public Py(string s) { this.s = s ?? ""; }
            public bool End => Pos >= s.Length;
            public char Peek => Pos < s.Length ? s[Pos] : '\0';
            public void Ws() { while (Pos < s.Length && char.IsWhiteSpace(s[Pos])) Pos++; }
            public bool Eat(char c) { Ws(); if (Peek != c) return false; Pos++; return true; }
            void Need(char c) { if (!Eat(c)) throw new FormatException(); }

            string Ident()
            {
                Ws();
                int a = Pos;
                while (Pos < s.Length && (char.IsLetterOrDigit(s[Pos]) || s[Pos] == '_' || s[Pos] == '.')) Pos++;
                if (Pos == a || char.IsDigit(s[a])) throw new FormatException();
                return s.Substring(a, Pos - a);
            }

            // One print( … ) wrapper is allowed (Gemma writes print(default_api.x(...))); a second one is no call. This also
            // bounds the recursion: nested print( cannot run the stack out.
            public KeyValuePair<string, JsonValue> Call(bool wrapped = false)
            {
                string name = Ident();
                if (name == "print")
                {
                    if (wrapped) throw new FormatException();
                    Need('(');
                    var inner = Call(true);
                    Need(')');
                    return inner;
                }
                int dot = name.LastIndexOf('.');
                if (dot >= 0) name = name.Substring(dot + 1);
                Need('(');
                var args = JsonValue.NewObject();
                Ws();
                if (!Eat(')'))
                {
                    while (true)
                    {
                        string key = Ident();
                        if (key.IndexOf('.') >= 0) throw new FormatException();
                        Need('=');
                        args[key] = Literal(0);
                        if (Eat(',')) { if (Eat(')')) break; continue; }
                        Need(')');
                        break;
                    }
                }
                return new KeyValuePair<string, JsonValue>(name, args);
            }

            JsonValue Literal(int depth)
            {
                if (depth > 32) throw new FormatException();
                Ws();
                char c = Peek;
                if (c == '"' || c == '\'') return JsonValue.Of(Str());
                if (c == '[' || c == '(')
                {
                    char close = c == '[' ? ']' : ')';
                    Pos++;
                    var arr = JsonValue.NewArray();
                    if (Eat(close)) return arr;
                    while (true)
                    {
                        arr.Add(Literal(depth + 1));
                        if (Eat(',')) { if (Eat(close)) break; continue; }
                        Need(close);
                        break;
                    }
                    return arr;
                }
                if (c == '{')
                {
                    Pos++;
                    var obj = JsonValue.NewObject();
                    if (Eat('}')) return obj;
                    while (true)
                    {
                        Ws();
                        string key = Peek == '"' || Peek == '\'' ? Str() : throw new FormatException();
                        Need(':');
                        obj[key] = Literal(depth + 1);
                        if (Eat(',')) { if (Eat('}')) break; continue; }
                        Need('}');
                        break;
                    }
                    return obj;
                }
                if (c == '-' || c == '+' || char.IsDigit(c) || c == '.')
                {
                    int a = Pos;
                    Pos++;
                    while (Pos < s.Length && (char.IsDigit(s[Pos]) || s[Pos] == '.' || s[Pos] == 'e' || s[Pos] == 'E' || s[Pos] == '_' ||
                                              ((s[Pos] == '-' || s[Pos] == '+') && (s[Pos - 1] == 'e' || s[Pos - 1] == 'E')))) Pos++;
                    string num = s.Substring(a, Pos - a).Replace("_", "");
                    if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || double.IsNaN(d) || double.IsInfinity(d)) throw new FormatException();
                    return JsonValue.Of(d);
                }
                string word = Ident();
                switch (word)
                {
                    case "True": case "true": return JsonValue.Of(true);
                    case "False": case "false": return JsonValue.Of(false);
                    case "None": case "null": return JsonValue.Null();
                    default: throw new FormatException();   // a variable or expression is not a literal
                }
            }

            string Str()
            {
                char q = s[Pos++];
                var sb = new StringBuilder();
                while (Pos < s.Length)
                {
                    char c = s[Pos++];
                    if (c == q) return sb.ToString();
                    if (c == '\n') throw new FormatException();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (Pos >= s.Length) throw new FormatException();
                    char e = s[Pos++];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case '\\': sb.Append('\\'); break;
                        case '\'': sb.Append('\''); break;
                        case '"': sb.Append('"'); break;
                        case 'u':
                            if (Pos + 4 > s.Length || !int.TryParse(s.Substring(Pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp)) throw new FormatException();
                            sb.Append((char)cp); Pos += 4; break;
                        default: sb.Append('\\').Append(e); break;
                    }
                }
                throw new FormatException();
            }
        }

        // ---------------------------------------------------------------- helpers

        static int SkipWs(string s, int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; return i; }

        // End (exclusive) of the JSON object/array starting at i, respecting strings; -1 when it never closes.
        static int Balanced(string s, int i)
        {
            if (i >= s.Length || (s[i] != '{' && s[i] != '[')) return -1;
            int depth = 0;
            bool inStr = false;
            for (int k = i; k < s.Length; k++)
            {
                char c = s[k];
                if (inStr)
                {
                    if (c == '\\') k++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{' || c == '[') { if (++depth > 64) return -1; }
                else if (c == '}' || c == ']') { if (--depth == 0) return k + 1; }
            }
            return -1;
        }
    }
}
