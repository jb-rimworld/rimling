using System.Linq;
using Rimling.Core;
using Rimling.Llm;
using Rimling.Cli;

static class Tests
{
    static int count;
    static void Check(bool value, string name) { if (!value) throw new Exception(name); count++; }
    static ChatWire.Parsed Parse(string content, string finish, string calls = "") => ChatWire.Parse(new HttpResult
    { Status = 200, Body = "{\"choices\":[{\"finish_reason\":\"" + finish + "\",\"message\":{\"content\":" + JsonValue.Of(content).ToJson() + calls + "}}]}" }, true);
    static void OverrideChecks()
    {
        var files = new HashSet<string> { "/opt/codex", "/home/u/bin/codex", @"C:\Tools\codex.exe", "/old/OpenAI.Codex_1.0.0.0_x64__abc/app/codex.exe" };
        var dirs = new HashSet<string> { "/home/u/bin", @"C:\Tools", "/empty" };
        Func<string, bool> isFile = files.Contains, isDir = dirs.Contains;
        var names = new[] { "codex" };
        Check(CliOverrideRules.Clean("  \"/opt/codex\" ") == "/opt/codex" && CliOverrideRules.Clean("   ") == null && CliOverrideRules.Clean(null) == null, "override text is trimmed and unquoted");
        Check(CliOverrideRules.Resolve("/opt/codex", "/home/u", false, names, isFile, isDir) == "/opt/codex", "override file resolves");
        Check(CliOverrideRules.Resolve("~/bin", "/home/u", false, names, isFile, isDir) == Path.Combine("/home/u/bin", "codex"), "override folder with ~ resolves to the program inside");
        Check(CliOverrideRules.Resolve("/gone/codex", "/home/u", false, names, isFile, isDir) == null, "missing override file resolves to nothing");
        Check(CliOverrideRules.Resolve("/empty", "/home/u", false, names, isFile, isDir) == null, "override folder without the program resolves to nothing");
        Check(CliOverrideRules.Resolve(@"C:\Tools\codex", "/home/u", true, names, isFile, isDir) == @"C:\Tools\codex.exe", "Windows override without extension finds .exe");
        Check(CliOverrideRules.Classify(null, null, false) == CliOverrideState.None, "empty override is none");
        Check(CliOverrideRules.Classify("/gone", null, false) == CliOverrideState.Missing, "unresolved override is missing");
        Check(CliOverrideRules.Classify("/opt/codex", "/opt/codex", false) == CliOverrideState.Ok, "resolved override is ok");
        Check(CliOverrideRules.Classify("/x", "/x", true) == CliOverrideState.Stale, "stale flag gives stale");
        var siblings = new[] { "OpenAI.Codex_1.0.0.0_x64__abc", "OpenAI.Codex_1.10.0.0_x64__abc", "OpenAI.Codex_1.9.0.0_x64__abc", "Other.App_9.0.0.0_x64__x", "junk" };
        string old = @"C:\Program Files\WindowsApps\OpenAI.Codex_1.9.0.0_x64__abc\app\codex.exe";
        Check(CliOverrideRules.TryStorePackage(old, out string root, out string pkg) && root == @"C:\Program Files\WindowsApps" && pkg == "OpenAI.Codex_1.9.0.0_x64__abc", "Store package folder is parsed");
        Check(CliOverrideRules.IsStale(old, siblings), "older Store folder with a newer sibling is stale (1.9 < 1.10)");
        Check(!CliOverrideRules.IsStale(@"C:\Program Files\WindowsApps\OpenAI.Codex_1.10.0.0_x64__abc\app\codex.exe", siblings), "newest Store folder is not stale");
        Check(!CliOverrideRules.IsStale(@"C:\Tools\codex.exe", siblings) && !CliOverrideRules.IsStale("/opt/codex", siblings), "paths outside the Store are never stale");
        var order = CliOverrideRules.NewestFirst(siblings, "OpenAI.Codex");
        Check(order.Count == 3 && order[0].StartsWith("OpenAI.Codex_1.10") && order[2].StartsWith("OpenAI.Codex_1.0"), "Store folders are listed newest first, other apps skipped");
        Check(CliOverrideRules.Word(CliOverrideState.Missing) == "missing" && CliOverrideRules.Word(CliOverrideState.Stale) == "stale" && CliOverrideRules.Word(CliOverrideState.Ok) == "ok" && CliOverrideRules.Word(CliOverrideState.None) == "none", "support report words carry no path");
    }
    static readonly string[] Offered = { "get_overview", "invoke_tool", "discover_tools" };
    static TextToolCalls.Found X(string text) => TextToolCalls.Extract(text, Offered);
    static bool One(TextToolCalls.Found f, string name, string argsJson, string format = null) =>
        f != null && f.Calls.Count == 1 && f.Calls[0].Name == name && f.Calls[0].FromText && f.Calls[0].Id.StartsWith("call_txt_")
        && JsonValue.Parse(f.Calls[0].ArgumentsJson).ToJson() == JsonValue.Parse(argsJson).ToJson() && (format == null || f.Format == format);

    static void TextCallChecks()
    {
        const string speed = "{\"tool\":\"set_time_speed\",\"args\":{\"speed\":\"fast\"}}";
        // the formats
        var hermes = X("Let me look.\n<tool_call>\n{\"name\": \"invoke_tool\", \"arguments\": " + speed + "}\n</tool_call>");
        Check(One(hermes, "invoke_tool", speed, "hermes") && hermes.Visible == "Let me look.", "Hermes <tool_call> becomes a call, visible text keeps only the prose");
        Check(One(X("<tool_call>{\"name\":\"get_overview\",\"arguments\":{}}"), "get_overview", "{}", "hermes"), "Hermes without closing tag");
        Check(One(X("<tool_call><function=invoke_tool><parameter=tool>set_time_speed</parameter><parameter=args>{\"speed\":\"fast\"}</parameter></function></tool_call>"), "invoke_tool", speed, "qwen_xml"), "Qwen3-Coder XML call");
        Check(One(X("[TOOL_REQUEST]{\"name\":\"get_overview\",\"arguments\":{}}[END_TOOL_REQUEST]"), "get_overview", "{}", "lmstudio"), "LM Studio [TOOL_REQUEST] block");
        var argString = X("{\"name\":\"invoke_tool\",\"arguments\":" + JsonValue.Of(speed).ToJson() + "}");
        Check(One(argString, "invoke_tool", speed, "json") && argString.Visible == "", "bare JSON with arguments as a JSON string");
        Check(One(X("Sure:\n```json\n{\"name\": \"get_overview\", \"parameters\": {}}\n```\nDone soon."), "get_overview", "{}", "json"), "fenced JSON with parameters");
        var arr = X("```json\n[{\"name\":\"get_overview\",\"arguments\":{}},{\"name\":\"invoke_tool\",\"arguments\":" + speed + "}]\n```");
        Check(arr != null && arr.Calls.Count == 2 && arr.Calls[1].Name == "invoke_tool" && arr.Calls[0].Id != arr.Calls[1].Id && arr.Calls[0].RawText != null && arr.Calls[1].RawText == null, "JSON array: two calls, distinct ids, the written block kept once");
        Check(One(X("[TOOL_CALLS][{\"name\":\"get_overview\",\"arguments\":{}}]"), "get_overview", "{}", "mistral"), "Mistral [TOOL_CALLS] JSON array");
        Check(One(X("[TOOL_CALLS]invoke_tool[ARGS]" + speed), "invoke_tool", speed, "mistral"), "Mistral [TOOL_CALLS]name[ARGS]{...}");
        Check(One(X("<|python_tag|>{\"name\": \"get_overview\", \"parameters\": {}}<|eom_id|>"), "get_overview", "{}", "llama"), "Llama <|python_tag|> JSON");
        var gemma = X("I will speed up the game.\n```tool_code\nprint(default_api.invoke_tool(tool='set_time_speed', args={'speed': \"fast\"}))\n```");
        Check(One(gemma, "invoke_tool", speed, "python") && gemma.Visible == "I will speed up the game.", "Gemma tool_code with print(default_api...) and a dict literal");
        Check(One(X("```tool_code\ndiscover_tools(query=\"food\", limit=5, offset=0)\n```"), "discover_tools", "{\"query\":\"food\",\"limit\":5,\"offset\":0}"), "Python call with string and number literals");
        var lits = X("```tool_code\ninvoke_tool(tool=\"x\", args={\"a\": [1, -2.5, True, None, 'q\\'s'], \"b\": (False,)},)\n```");
        Check(lits != null && lits.Calls.Count == 1 && lits.Calls[0].ArgumentsJson.Contains("[1,-2.5,true,null,\"q's\"]") && lits.Calls[0].ArgumentsJson.Contains("\"b\":[false]"), "Python literals: list, negative float, True, None, escaped quote, tuple, trailing comma");
        Check(X("[get_overview(), discover_tools(query=\"beds\")]")?.Calls.Count == 2, "pythonic list of calls as the whole answer");
        // negatives
        Check(X("Your colony has 5 colonists and {lots} of food. I can call get_overview() later if you want.") == null, "ordinary prose with braces and a call-like phrase is no call");
        Check(X("{\"name\":\"set_time_speed\",\"arguments\":{\"speed\":\"fast\"}}") == null, "JSON naming a tool that was not offered is no call");
        Check(X("{\"name\":\"Mara\",\"mood\":0.6}") == null, "JSON data with a name field is no call");
        Check(X("Here is a pawn: {\"name\":\"get_overview\"}") == null, "bare JSON without arguments key is no call");
        Check(X("<tool_call>{\"name\":\"get_overview\",\"arguments\":{}</tool_call>") == null, "malformed JSON in tags is no call");
        Check(X("<tool_call>{\"name\":\"invoke_tool\",\"arguments\":\"{not json\"}</tool_call>") == null, "arguments string that is not a JSON object is no call");
        Check(X("```tool_code\nget_overview(colonist_name)\n```") == null, "positional Python argument is no call");
        Check(X("```tool_code\ninvoke_tool(tool=some_variable)\n```") == null, "Python variable instead of a literal is no call");
        Check(X("```python\nprint('hello')\n```") == null, "plain Python code is no call");
        Check(X("```csharp\n{\"name\":\"get_overview\",\"arguments\":{}}\n```") == null, "JSON inside a code fence of another language is no call");
        Check(TextToolCalls.Extract("<tool_call>{\"name\":\"get_overview\",\"arguments\":{}}</tool_call>", new string[0]) == null, "nothing offered: nothing converted");
        Check(X("```tool_code\nprint(print(get_overview()))\n```") == null, "two print( wrappers are no call");
        string deepPrint = "```tool_code\n" + string.Concat(Enumerable.Repeat("print(", 20000)) + "get_overview()" + new string(')', 20000) + "\n```";
        Check(X(deepPrint) == null, "20000 nested print( neither crash nor convert");
        string deepPy = "```tool_code\ninvoke_tool(tool=\"x\", args=" + new string('[', 20000) + new string(']', 20000) + ")\n```";
        Check(X(deepPy) == null, "20000 nested Python lists neither crash nor convert");
        string deepJson = "<tool_call>{\"name\":\"invoke_tool\",\"arguments\":" + string.Concat(Enumerable.Repeat("{\"a\":", 20000)) + "1" + new string('}', 20000) + "}</tool_call>";
        var dj = X(deepJson);
        Check(dj == null || dj.Calls.Count == 1, "20000 nested JSON objects do not crash");
        Check(X(new string('[', 20000) + new string(']', 20000)) == null && X(new string('{', 20000)) == null, "20000 bare brackets do not crash");
        var mixed = X("```json\n[{\"name\":\"get_overview\",\"arguments\":{}},{\"name\":\"nuke_colony\",\"arguments\":{}}]\n```");
        Check(mixed != null && mixed.Calls.Count == 1 && mixed.Calls[0].Name == "get_overview", "array: only offered tools become calls");
        // wire: text calls and their results go back as text the next request (any chat template accepts it)
        var asst = LlmMessage.Assistant(hermes.Visible, hermes.Calls);
        var msgs = new List<LlmMessage> { LlmMessage.System("rules"), LlmMessage.User("speed up"), asst, LlmMessage.Tool(hermes.Calls[0].Id, "invoke_tool", "{\"ok\":true}"), LlmMessage.User("[SELF-CHECK] go on") };
        var wire = ChatWire.BuildMessages(msgs, null);
        bool noTool = true; foreach (var m in wire.Arr) if (m.GetString("role") == "tool" || m.Has("tool_calls")) noTool = false;
        Check(wire.Count == 5 && noTool && wire[2].GetString("role") == "assistant" && wire[2].GetString("content").Contains("<tool_call>") && wire[2].GetString("content").StartsWith("Let me look.")
              && wire[3].GetString("role") == "user" && wire[3].GetString("content").Contains("<tool_response name=\"invoke_tool\">") && wire[3].GetString("content").Contains("{\"ok\":true}"),
              "written call and its result are sent back as assistant text + one user message, no role tool");
        var structured = new LlmToolCall { Id = "s1", Name = "get_overview", ArgumentsJson = "{}" };
        var wire2 = ChatWire.BuildMessages(new List<LlmMessage> { LlmMessage.User("x"), LlmMessage.Assistant("", new List<LlmToolCall> { structured }), LlmMessage.Tool("s1", "get_overview", "{}") }, null);
        Check(wire2[1].Has("tool_calls") && wire2[2].GetString("role") == "tool", "structured calls keep the normal tool wire format");
    }

    static void NeverActsChecks()
    {
        var names = new HashSet<string> { "get_overview", "invoke_tool", "notebook" };
        // what counts as "an action was clearly expected"
        Check(!ToolUseWatch.ActionExpected(true, false, false, false, "Hi! The colony looks calm today.", names), "a greeting / plain answer is not an action turn");
        Check(!ToolUseWatch.ActionExpected(true, false, false, false, "Thanks! I keep notes in my notebook, by the way.", names), "the word 'notebook' in prose does not count");
        Check(ToolUseWatch.ActionExpected(true, false, false, false, "On it.\n<tool_call>{\"name\":\"build_wall\",\"arguments\":{}}</tool_call>", names), "a written call Rimling could not run counts");
        Check(ToolUseWatch.ActionExpected(true, false, false, false, "I will now use get_overview to check.", names), "naming an offered snake_case tool counts");
        Check(ToolUseWatch.ActionExpected(true, false, false, false, "```tool_code\nbuild(x=1)\n```", names), "a tool_code block counts");
        Check(ToolUseWatch.ActionExpected(true, false, true, false, "Sure!", names), "a turn the player started by accepting a help offer counts");
        Check(!ToolUseWatch.ActionExpected(false, true, false, false, "All quiet, nothing to do.", names), "a quiet autopilot cycle does not count");
        Check(ToolUseWatch.ActionExpected(false, true, false, true, "All quiet.", names), "an autopilot cycle that must act (defence/orientation) counts");
        Check(!ToolUseWatch.ActionExpected(false, false, true, true, "<tool_call>", names), "other wakes never count");
        // the counter
        var w = new ToolUseWatch();
        Check(!w.NoteTurn(true, true, "m1", 0) && !w.NoteTurn(true, true, "m1", 0) && w.NoteTurn(true, true, "m1", 0), "third action turn in a row without any tool call raises the notice");
        Check(!w.NoteTurn(true, true, "m1", 0) && !w.NoteTurn(true, true, "m1", 0) && !w.NoteTurn(true, true, "m1", 0), "the notice comes once per model and session");
        var c = new ToolUseWatch();
        for (int i = 0; i < 10; i++) c.NoteTurn(true, false, "m", 0);
        Check(c.Streak == 0 && !c.Shown, "ten chat-only turns never count");
        var v = new ToolUseWatch();
        v.NoteTurn(true, true, "m", 0); v.NoteTurn(true, true, "m", 0);
        Check(!v.NoteTurn(true, false, "m", 2) && v.Streak == 0, "a tool call in any turn resets the count");
        Check(!v.NoteTurn(true, true, "m", 0) && !v.NoteTurn(true, true, "m", 0) && !v.NoteTurn(true, true, "m", 0) && !v.NoteTurn(true, true, "m", 0), "a model that has acted is never told it never acts");
        Check(!v.NoteTurn(false, true, "m", 0) && !v.NoteTurn(false, true, "m", 0), "turns that are not eligible (other path, no tools offered) never count");
        var u = new ToolUseWatch();
        u.NoteTurn(true, true, "a", 0); u.NoteTurn(true, true, "a", 0); u.NoteTurn(true, true, "a", 0);
        Check(!u.NoteTurn(true, true, "b", 0) && !u.NoteTurn(true, true, "b", 0) && u.NoteTurn(true, true, "b", 0), "another model starts over and may be told once");
        var z = new ToolUseWatch();
        Check(!z.NoteTurn(true, true, "m", 0) && !z.NoteTurn(true, false, "m", 0) && !z.NoteTurn(false, true, "m", 0) && !z.NoteTurn(true, true, "m", 0) && z.NoteTurn(true, true, "m", 0), "small talk and other turns neither count nor break the streak");
    }

    static void LocalFactsChecks()
    {
        const string lm = "{\"object\":\"list\",\"data\":[{\"id\":\"qwen3-8b\",\"type\":\"llm\",\"state\":\"loaded\",\"max_context_length\":40960,\"loaded_context_length\":25000,\"capabilities\":[\"tool_use\"]},"
            + "{\"id\":\"google/gemma-3-12b\",\"type\":\"vlm\",\"state\":\"loaded\",\"max_context_length\":131072,\"loaded_context_length\":131072,\"capabilities\":[]},"
            + "{\"id\":\"other\",\"type\":\"llm\",\"state\":\"not-loaded\",\"max_context_length\":32768}]}";
        var q = LocalModelInfo.ParseLmStudio(lm, "qwen3-8b");
        Check(q.Found && q.Server == "LM Studio" && q.Loaded == true && q.LoadedContext == 25000 && q.MaxContext == 40960 && q.Tools == true, "LM Studio: loaded context, max context and tool_use read");
        var g = LocalModelInfo.ParseLmStudio(lm, "gemma-3-12b");
        Check(g.Found && g.LoadedContext == 131072 && g.Tools == false, "LM Studio: publisher prefix matched, empty capabilities = no tool support");
        var o = LocalModelInfo.ParseLmStudio(lm, "other");
        Check(o.Found && o.Loaded == false && o.LoadedContext == 0 && o.Tools == null, "LM Studio: not loaded = running context unknown, no capabilities key = tools unknown");
        Check(!LocalModelInfo.ParseLmStudio(lm, "missing").Found && LocalModelInfo.ParseLmStudio("<html>", "x") == null, "LM Studio: unknown model / unreadable answer");
        var v1 = LocalModelInfo.ParseLmStudio("{\"models\":[{\"key\":\"m\",\"max_context_length\":8192,\"capabilities\":{\"trained_for_tool_use\":true},\"loaded_instances\":[{\"config\":{\"context_length\":4096}}]}]}", "m");
        Check(v1.Found && v1.Loaded == true && v1.LoadedContext == 4096 && v1.Tools == true, "LM Studio newer /api/v1 shape");
        int need = LocalModelInfo.Need(14000, 4096);
        Check(need >= 14000 + 4096 + LocalModelInfo.ConversationRoom && need % 1024 == 0, "need = instructions + tools + answer + conversation room, rounded up (" + need + ")");
        Check(LocalModelInfo.Judge(q, need) == ContextVerdict.TooSmall && LocalModelInfo.Judge(g, need) == ContextVerdict.Enough && LocalModelInfo.Judge(o, need) == ContextVerdict.Unknown, "LM Studio verdicts: 25000 too small, 131072 enough, not loaded unknown");
        const string show = "{\"capabilities\":[\"completion\",\"vision\"],\"model_info\":{\"general.architecture\":\"gemma3\",\"gemma3.context_length\":131072},\"parameters\":\"stop \\\"<end_of_turn>\\\"\\ntemperature 1\"}";
        var og = LocalModelInfo.ParseOllama(show, "{\"models\":[]}", "gemma3");
        Check(og.Found && og.Server == "Ollama" && og.Tools == false && og.MaxContext == 131072 && og.Loaded == false && LocalModelInfo.RunningContext(og) == 0, "Ollama, model not loaded: no 'tools' capability, model max read, running context unknown (never the 4096 guess)");
        Check(LocalModelInfo.Judge(og, need) == ContextVerdict.Unknown && LocalModelInfo.DefaultContextHint(og), "Ollama, model not loaded, no num_ctx: verdict unknown, only a soft hint");
        Check(LocalModelInfo.Effective(65536, og) == 65536, "Ollama, model not loaded: the budget keeps the configured 65536, so a request is sent and loads the model");
        var noPs = LocalModelInfo.ParseOllama(show, null, "gemma3");
        Check(noPs.Found && noPs.Loaded == null && LocalModelInfo.RunningContext(noPs) == 0 && LocalModelInfo.Judge(noPs, need) == ContextVerdict.Unknown && LocalModelInfo.Effective(65536, noPs) == 65536, "Ollama /api/show without /api/ps (unloaded after keep-alive): unknown, the request is still sent");
        var ps4k = LocalModelInfo.ParseOllama(show, "{\"models\":[{\"name\":\"gemma3:latest\",\"context_length\":4096}]}", "gemma3");
        Check(ps4k.Loaded == true && LocalModelInfo.RunningContext(ps4k) == 4096 && LocalModelInfo.Judge(ps4k, need) == ContextVerdict.TooSmall && LocalModelInfo.Effective(65536, ps4k) == 4096 && !LocalModelInfo.DefaultContextHint(ps4k), "Ollama loaded with 4096 (from /api/ps): too small, the budget uses 4096");
        Check(LocalModelInfo.Effective(65536, null) == 65536 && LocalModelInfo.Effective(65536, q) == 25000 && LocalModelInfo.Effective(16384, g) == 16384, "budget: unknown keeps the setting, a loaded model caps it, the smaller of both wins");
        var ol = LocalModelInfo.ParseOllama("{\"capabilities\":[\"completion\",\"tools\"],\"parameters\":\"num_ctx 32768\"}", "{\"models\":[{\"name\":\"qwen3:latest\",\"model\":\"qwen3:latest\",\"context_length\":65536}]}", "qwen3");
        Check(ol.Found && ol.Tools == true && ol.Loaded == true && ol.LoadedContext == 65536 && ol.ConfiguredContext == 32768 && !ol.ContextIsServerDefault && LocalModelInfo.Judge(ol, need) == ContextVerdict.Enough, "Ollama: tools capability, loaded context from /api/ps, 'qwen3' = 'qwen3:latest'");
        var onum = LocalModelInfo.ParseOllama("{\"capabilities\":[\"tools\"],\"parameters\":\"num_ctx 8192\"}", null, "x");
        Check(onum.ConfiguredContext == 8192 && onum.LoadedContext == 0 && !onum.ContextIsServerDefault && LocalModelInfo.Judge(onum, need) == ContextVerdict.Unknown && LocalModelInfo.Effective(65536, onum) == 65536, "Ollama: num_ctx of the model file is only a setting, never a hard limit");
        Check(LocalModelInfo.ParseOllama(null, null, "x") == null, "Ollama: nothing answered = nothing known");
    }

    static void Main()
    {
        var settings = new RimlingSettings { agentEffort = "high" };
        Check(EffortProfile.ForSettings(settings).Level == "high", "shared effort respected");
        settings.billingPath = BillingPath.Cli; settings.cliEffort = "max";
        Check(EffortProfile.ForSettings(settings).Level == "max", "explicit CLI effort preserved");
        Check(EffortProfile.For("max").ContextTokens > EffortProfile.For("low").ContextTokens, "effort scales context");
        Check(EffortProfile.For("max").HistoryTurns > EffortProfile.For("low").HistoryTurns && EffortProfile.For("max").HistoryTurns <= 120, "history depth follows effort and save retention");
        Check(new[] { "low", "medium", "high", "max", "ultra" }.All(l => EffortProfile.For(l).WakeIntervalSeconds >= EffortProfile.MinWakeIntervalSeconds), "periodic cadence never below 20 s");
        Check(ContextBudget.OutputAllowance(32768, 8192, 65536) == 8192, "provider output limit respected");
        Check(ContextBudget.OutputAllowance(32768, 0, 16000) == 8000, "shared context retains input room");
        var codexLow = new CliSessionSpec { Exe = "codex", Model = "model", Effort = "low", SessionEffort = "", McpUrl = "local", McpToken = "token" };
        var codexHigh = new CliSessionSpec { Exe = "codex", Model = "model", Effort = "high", SessionEffort = "", McpUrl = "local", McpToken = "token" };
        Check(codexLow.Signature == codexHigh.Signature, "Codex effort preserves native process/thread");
        codexLow.SessionEffort = "low"; codexHigh.SessionEffort = "high";
        Check(codexLow.Signature != codexHigh.Signature && codexLow.ConversationKey == codexHigh.ConversationKey, "start-only option restarts transport with resume-compatible conversation");

        var cut = Parse("unfinished", "length");
        Check(cut.Response.Ok && cut.Response.ContinuationRequired, "nonempty length is continuation not completion");
        var cutTool = Parse("", "length", ",\"tool_calls\":[{\"id\":\"a\",\"function\":{\"name\":\"build\",\"arguments\":\"{}\"}}]");
        Check(!cutTool.Response.Ok && cutTool.Response.ToolCalls.Count == 0, "nonstream truncated tool call never executes");
        var stream = new ChatStream();
        stream.Line("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"x\",\"function\":{\"name\":\"build\",\"arguments\":\"{\\\"x\\\":\"}}]},\"finish_reason\":\"length\"}],\"usage\":{\"cost\":0.1}}"); stream.Line(""); stream.Line("data: [DONE]"); stream.Line("");
        var streamed = ChatWire.Parse(new HttpResult { Status = 200, Body = stream.Finish() }, true);
        Check(!streamed.Response.Ok && streamed.Response.ToolCalls.Count == 0 && streamed.FinishReason == "length" && streamed.Response.CostUsd == .1, "stream cutoff retains accounting/end reason without partial tools");
        Check(ChatWire.StripThinking("Visible <think>secret unfinished") == "Visible", "dangling private block stripped");
        Check(ChatWire.StripThinking("<thinking>secret</thinking>Done") == "Done", "complete private block stripped");
        Check(ChatWire.StripThinking("<analysis>secret</analysis>Done") == "Done", "analysis tag stripped from public model text");
        var providerError = ChatWire.Parse(new HttpResult { Status = 400, Body = "{\"error\":{\"message\":\"bad input\",\"metadata\":{\"raw\":{\"message\":\"public detail\",\"reasoning_details\":[{\"text\":\"secret model thinking\"}]}}}}" }, true);
        Check(providerError.ProviderMessage.Contains("public detail") && !providerError.ProviderMessage.Contains("secret"), "provider error extracts public message without raw envelope");

        var turn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, int.MaxValue);
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state A"));
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state A"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "unchanged repeated read recognized");
        turn.RecordObservation("read", "{}", ToolResult.NoChange("state B"));
        Check(turn.ConsecutiveRepeatedCalls == 0, "new read evidence resets stagnation without mutation");
        turn.RecordObservation("read", "{}", ToolResult.Fail("blocked", "same"));
        turn.RecordObservation("read", "{}", ToolResult.Fail("blocked", "same"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "unchanged failure recognized");
        Check(ObservationFingerprint.Content("{\"data\":{\"food\":10},\"gameTick\":1,\"result_id\":\"a\"}") ==
              ObservationFingerprint.Content("{\"result_id\":\"b\",\"gameTick\":999,\"data\":{\"food\":10}}"), "volatile ticks/result references do not disguise repeated evidence");
        turn.RecordObservation("repeat_order", "{}", ToolResult.Success("accepted"));
        turn.RecordObservation("repeat_order", "{}", ToolResult.Success("accepted"));
        Check(turn.ConsecutiveRepeatedCalls == 1, "changed flag alone does not disguise unchanged repeated command evidence");
        Check(ObservationFingerprint.Content("{\"status\":\"blocked\",\"updatedTick\":5,\"nextCheckTick\":100,\"checks\":1}") ==
            ObservationFingerprint.Content("{\"status\":\"blocked\",\"updatedTick\":25,\"nextCheckTick\":125,\"checks\":2}"), "automatic task check metadata alone is not progress");
        Check(ObservationFingerprint.Content("{\"data\":{\"food\":10}}") != ObservationFingerprint.Content("{\"data\":{\"food\":9}}"), "substantive changed state remains new evidence");

        var req = new LlmRequest { ReasoningEffort = "low", ProtectedMessageCount = 2 };
        req.Messages.Add(LlmMessage.System("System must survive")); req.Messages.Add(LlmMessage.User("Player task and colony_tasks IDs must survive"));
        for (int i = 0; i < 45; i++)
        {
            req.Messages.Add(LlmMessage.Assistant("", new List<LlmToolCall> { new LlmToolCall { Id = "call-" + i, Name = "get_pawn", ArgumentsJson = "{\"id\":" + i + "}" } }));
            req.Messages.Add(LlmMessage.Tool("call-" + i, "get_pawn", JsonValue.NewObject().Set("ok", true).Set("status", "running").Set("result", new string('x', 5000)).Set("data", JsonValue.NewObject().Set("operation_id", "op-" + i)).ToJson()));
        }
        Check(ContextBudget.Prepare(req, 64000, 4096, out _), "45-round context compacts before window exhaustion");
        Check(req.Messages[0].Content == "System must survive" && req.Messages[1].Content.StartsWith("Player task"), "original instructions and task preserved");
        Check(req.Messages[req.Messages.Count - 1].ToolCallId == "call-44", "newest tool result preserved");
        var receipt = StrictJson.Parse(req.Messages[2].Content);
        Check(receipt?.GetString("result_id") != null && receipt["observations"].IsArray, "compaction produces valid retrievable evidence envelope");
        var archive = ToolResultPages.Read(JsonValue.NewObject().Set("result_id", receipt.GetString("result_id")).Set("path", "/1"));
        Check(archive.Ok && archive.Data["value"].GetString("content").Contains("op-0"), "full old tool output retrievable after compaction");
        var wire = ChatWire.BuildMessages(req.Messages, null);
        int calls = 0, results = 0;
        foreach (var m in wire.Arr) { calls += m["tool_calls"]?.Count ?? 0; if (m.GetString("role") == "tool") results++; }
        Check(calls == results, "no orphaned tool call/result pairs after compaction");
        var tooBig = new LlmRequest { ProtectedMessageCount = 2, Messages = new List<LlmMessage> { LlmMessage.System("rules"), LlmMessage.User(new string('z', 100000)) } };
        Check(!ContextBudget.Prepare(tooBig, 8000, 2000, out var error) && error.StartsWith("context_limit") && tooBig.Messages[1].Content.Length == 100000, "oversized protected input fails explicitly without silent deletion");
        var softTarget = new LlmRequest { ReasoningEffort = "low", ProtectedMessageCount = 2, Messages = new List<LlmMessage> { LlmMessage.System("rules"), LlmMessage.User(new string('z', 100000)) } };
        Check(ContextBudget.Prepare(softTarget, 200000, 4096, out var softError) && softError == null && softTarget.Messages[1].Content.Length == 100000, "effort context target is soft: protected input above it still fits the real window");
        Check(ContextBudget.Prepare(softTarget, 0, 4096, out _), "unknown provider window adds no Rimling-side hard ceiling");
        Check(EffortProfile.For("low").TurnBackstopSeconds == 900 && EffortProfile.For("max").TurnBackstopSeconds == 4 * EffortProfile.For("max").IdleSeconds, "CLI turn backstop is max(900 s, 4x idle)");
        foreach (var level in new[] { "low", "medium", "high", "max" })
            Check(EffortProfile.For(level).TurnBackstopSeconds > EffortProfile.For(level).IdleSeconds, "backstop exceeds idle limit at " + level);
        var busyTurn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 5);
        var silentTurn = new AgentTurn(ToolCaller.Autopilot, AgentTurnPolicy.Full, 5);
        Thread.Sleep(80);
        busyTurn.NoteActivity();
        Check(busyTurn.MsSinceActivity < 60 && silentTurn.MsSinceActivity >= 70, "turn liveness is per turn: another turn's (or client's) tool calls never refresh a silent turn");
        string replay = CliPrompt.ComposeTurn("new", null, new List<LlmMessage> { LlmMessage.User(new string('a', 3000)), LlmMessage.Assistant(new string('b', 3000)) }, "", EffortProfile.For("high"));
        Check(replay.Contains(new string('a', 3000)) && replay.Contains(new string('b', 3000)), "fresh CLI replay no longer clips every message to 500 chars");
        string oversizeReplay = CliPrompt.ComposeTurn("Latest request stays intact", null, new List<LlmMessage> { LlmMessage.User(new string('z', 20000)) }, "", EffortProfile.For("low"));
        Check(oversizeReplay.Contains("result_id=") && oversizeReplay.EndsWith("Latest request stays intact"), "oversized CLI history is retrievable rather than silently dropped");
        Check(NativeOrderRules.Reconcile("accepted", true, false) == "in_progress", "native current job verifies running");
        Check(NativeOrderRules.Reconcile("in_progress", false, true) == "accepted", "rebound queued job stays pending");
        Check(NativeOrderRules.Reconcile("in_progress", false, false) == "unknown", "missing rebound job never invents completion");
        Check(NativeOrderRules.Reconcile("completed", false, false) == "completed", "recorded native end proof survives reload");
        Check(NativeOrderRules.EndStatus(true, false) == "completed" && NativeOrderRules.EndStatus(false, true) == "superseded" && NativeOrderRules.EndStatus(false, false) == "blocked", "native end conditions preserve distinct outcomes");
        Check(!NativeOrderRules.FollowUpAllowed(true, 4, 5, true) && !NativeOrderRules.FollowUpAllowed(false, 4, 4, true), "delayed follow-ups reject reload and different game");
        Check(!NativeOrderRules.FollowUpAllowed(true, 4, 4, false) && NativeOrderRules.FollowUpAllowed(true, 4, 4, true), "follow-up requires available pawn in original game");
        var limited = new ChatWire.Parsed(); ChatWire.MapError(limited, 429, "Rate limit exceeded. Please retry in 20s.", true);
        Check(!limited.Response.Ok && limited.Retryable && limited.Response.Error.StartsWith("Rimling.Llm.Err.RateLimited") && limited.Response.Error.Contains("(retry in 20s)"), "429 keeps the provider's retry hint for the autopilot backoff");
        var plain = new ChatWire.Parsed(); ChatWire.MapError(plain, 429, "Rate limit exceeded: free-models-per-day.", true);
        Check(plain.Response.Error == "Rimling.Llm.Err.RateLimited" && plain.Retryable, "429 without hint keeps the plain text; the backup model is still tried");
        OverrideChecks();
        TextCallChecks();
        NeverActsChecks();
        LocalFactsChecks();
        Console.WriteLine(count + " runtime checks passed; no game process or provider calls.");
    }
}

namespace Rimling.Core
{
    public enum BillingPath { OpenRouter, Custom, Cli }
    public enum CliKind { Codex }
    public sealed class RimlingSettings { public string agentEffort, cliEffort; public BillingPath billingPath; public CliKind cliKind; public ToolTier maxTier; public bool allowDestructive; public string CliEffortFor(CliKind kind) => cliEffort; }
    public static class RimlingMod { public static RimlingSettings Settings = new RimlingSettings(); }
    public static class ToolRegistry { public static string SchemaWithReserved(ToolDef t) => t.ParametersSchema; }
    public static class RLog { public static string Redact(string s) => s; public static void Debug(string s) { } public static void Exception(string s, Exception e) { } }
    public static class SessionLog { public static void Write(string name, Action<JsonValue> fill) { } }
    public static class PlanBroker { public static void ReleaseTurn(AgentTurn t) { } }
    public static class MapContext { public static Verse.Map Current; public static Verse.Map Resolve(int id) => Current; }
    public class RimlingStartupAttribute : Attribute { public RimlingStartupAttribute(int n) { } }
    public static class GameWatcher { public static event Action GameChanged; }
    public sealed class HttpResult { public int Status; public string Body, Error; public double LatencyMs; public bool Ok => Status >= 200 && Status < 300 && Error == null; }
}
namespace Verse { public class Game { } public class Map { } public static class Current { public static Game Game; } }
namespace Rimling.Llm { public static class LlmText { public static string Get(string s, params object[] p) => s; public static string Trunc(string s, int n) => s; } }
