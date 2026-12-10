using System;
using Rimling.Core;

namespace Rimling.Llm
{
    // What a local AI server (LM Studio, Ollama) says about one model: is it loaded, with how much context, can it use
    // tools. Every field may be unknown. Pure parsing of the servers' own REST answers (no network here; see
    // LocalServerCheck for the fetching).
    public sealed class LocalModelFacts
    {
        public string Server = "";        // "LM Studio" | "Ollama"
        public string ModelId = "";       // the id as the server knows it
        public bool Found;                // the server lists this model
        public bool? Loaded;              // null = unknown
        public int LoadedContext;         // context the model runs with right now (0 = unknown). Only a loaded model counts:
                                          // LM Studio "loaded_context_length", Ollama /api/ps "context_length".
        public int ConfiguredContext;     // Ollama: num_ctx of the model file (a setting, not what runs; 0 = none)
        public int MaxContext;            // what the model could take (0 = unknown)
        public bool? Tools;               // the server says the model can / cannot use tools (null = it does not say)
        public bool ContextIsServerDefault;   // Ollama, model not loaded, no num_ctx: it will load with the server's context
                                              // (default often 4096, but OLLAMA_CONTEXT_LENGTH / the app may raise it). Hint only.
    }

    public enum ContextVerdict { Unknown, Enough, TooSmall }

    public static class LocalModelInfo
    {
        // Room Rimling keeps on top of its fixed part (instructions + tool list): the conversation, tool results and the answer.
        public const int ConversationRoom = 12000;
        // Instructions + tool list, measured in the game on 10.12.2026 (0.3.0, English, fresh colony, ContextBudget.Estimate =
        // bytes/3): a chat request 6695 + 10518 bytes (11 tools) = 5737 tokens, an autopilot request 21950 + 10518 bytes =
        // 10822 tokens. The larger one is the default until a real request of this session has been measured.
        public const int DefaultBaseTokens = 11000;
        public const int OllamaDefaultContext = 4096;

        // Tokens a model needs for Rimling: the fixed part plus room for the conversation and the answer.
        public static int Need(int baseTokens, int outputTokens)
        {
            if (baseTokens <= 0) baseTokens = DefaultBaseTokens;
            if (outputTokens <= 0) outputTokens = 4096;
            return RoundUp(baseTokens + Math.Min(outputTokens, 8192) + ConversationRoom);
        }

        static int RoundUp(int n) => (n + 1023) / 1024 * 1024;

        public static ContextVerdict Judge(LocalModelFacts f, int need)
        {
            if (f == null || !f.Found) return ContextVerdict.Unknown;
            int ctx = f.LoadedContext;   // only what a loaded model really runs with; never a guess
            if (ctx <= 0) return ContextVerdict.Unknown;
            return ctx < need ? ContextVerdict.TooSmall : ContextVerdict.Enough;
        }

        // The context the model really runs with, or 0 when unknown (not loaded, or the server does not say).
        public static int RunningContext(LocalModelFacts f) => f != null && f.Found && f.LoadedContext > 0 ? f.LoadedContext : 0;

        // The window Rimling's budget may use: the configured value, never more than a loaded model really runs with.
        // Unknown running context = the configured value, so a request is always sent (it is what makes a server load it).
        public static int Effective(int configured, LocalModelFacts f)
        {
            int running = RunningContext(f);
            if (running <= 0) return configured;
            return configured > 0 ? Math.Min(configured, running) : running;
        }

        // A soft hint only (settings and Test connection, never a limit): an Ollama model that is not loaded and has no
        // num_ctx will probably load with Ollama's default context.
        public static bool DefaultContextHint(LocalModelFacts f) => f != null && f.Found && f.LoadedContext <= 0 && f.ContextIsServerDefault;

        static bool SameModel(string listed, string wanted)
        {
            if (string.IsNullOrEmpty(listed) || string.IsNullOrEmpty(wanted)) return false;
            listed = listed.Trim(); wanted = wanted.Trim();
            if (string.Equals(listed, wanted, StringComparison.OrdinalIgnoreCase)) return true;
            if (listed.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase) || wanted.EndsWith("/" + listed, StringComparison.OrdinalIgnoreCase)) return true;
            // Ollama: "gemma3" = "gemma3:latest"
            if (string.Equals(listed, wanted + ":latest", StringComparison.OrdinalIgnoreCase) || string.Equals(wanted, listed + ":latest", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // LM Studio GET /api/v0/models: {"data":[{"id","type","state":"loaded"|"not-loaded","max_context_length",
        // "loaded_context_length","capabilities":["tool_use"]}]}. Also tolerates the newer /api/v1/models shape
        // ({"models":[{"key","max_context_length","capabilities":{"trained_for_tool_use":true},"loaded_instances":[{"config":{"context_length"}}]}]}).
        public static LocalModelFacts ParseLmStudio(string json, string model)
        {
            var root = JsonValue.ParseOrNull(json);
            if (root == null || !root.IsObject) return null;
            var list = root["data"] != null && root["data"].IsArray ? root["data"] : root["models"];
            if (list == null || !list.IsArray) return null;
            var f = new LocalModelFacts { Server = "LM Studio" };
            JsonValue hit = null;
            foreach (var m in list.Arr)
            {
                if (m == null || !m.IsObject) continue;
                string id = m.GetString("id") ?? m.GetString("key");
                if (!SameModel(id, model)) continue;
                // several entries for one model (e.g. "x" and "x:2" instances): prefer the loaded one
                if (hit == null || (!IsLoadedLm(hit) && IsLoadedLm(m))) hit = m;
            }
            if (hit == null) return f;
            f.Found = true;
            f.ModelId = hit.GetString("id") ?? hit.GetString("key") ?? "";
            f.MaxContext = hit.GetInt("max_context_length");
            f.LoadedContext = hit.GetInt("loaded_context_length");
            var inst = hit["loaded_instances"];
            if (f.LoadedContext <= 0 && inst != null && inst.IsArray && inst.Count > 0)
                f.LoadedContext = inst[0]?["config"]?.GetInt("context_length") ?? 0;
            if (hit.Has("state")) f.Loaded = hit.GetString("state") == "loaded";
            else if (inst != null && inst.IsArray) f.Loaded = inst.Count > 0;
            var caps = hit["capabilities"];
            if (caps != null && caps.IsArray)
            {
                bool tools = false;
                foreach (var c in caps.Arr) if (c != null && c.IsString && (c.Str == "tool_use" || c.Str == "tools")) tools = true;
                f.Tools = tools;
            }
            else if (caps != null && caps.IsObject && (caps.Has("trained_for_tool_use") || caps.Has("tool_use")))
                f.Tools = caps.GetBool("trained_for_tool_use") || caps.GetBool("tool_use");
            if (f.Loaded == false) f.LoadedContext = 0;   // not loaded: LM Studio loads it on demand with its default
            return f;
        }

        static bool IsLoadedLm(JsonValue m) => m.GetString("state") == "loaded" || (m["loaded_instances"]?.Count ?? 0) > 0;

        // Ollama POST /api/show {"model"} → {"capabilities":["completion","tools"],"model_info":{"<arch>.context_length":N},
        // "parameters":"num_ctx 8192\n…"} and GET /api/ps → {"models":[{"name","model","context_length"}]} (the loaded ones).
        public static LocalModelFacts ParseOllama(string showJson, string psJson, string model)
        {
            var show = JsonValue.ParseOrNull(showJson);
            var ps = JsonValue.ParseOrNull(psJson);
            if ((show == null || !show.IsObject) && (ps == null || !ps.IsObject)) return null;
            var f = new LocalModelFacts { Server = "Ollama", ModelId = model ?? "" };
            if (show != null && show.IsObject && !show.Has("error"))
            {
                f.Found = true;
                var caps = show["capabilities"];
                if (caps != null && caps.IsArray)
                {
                    bool tools = false;
                    foreach (var c in caps.Arr) if (c != null && c.IsString && c.Str == "tools") tools = true;
                    f.Tools = tools;
                }
                var info = show["model_info"];
                if (info != null && info.IsObject)
                    foreach (var k in info.Keys)
                        if (k.EndsWith(".context_length", StringComparison.Ordinal)) { f.MaxContext = info.GetInt(k); break; }
                string parameters = show.GetString("parameters") ?? "";
                foreach (var line in parameters.Split('\n'))
                {
                    var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[0] == "num_ctx" && int.TryParse(parts[1], out int n) && n > 0) f.ConfiguredContext = n;
                }
            }
            var models = ps?["models"];
            if (models != null && models.IsArray)
            {
                f.Loaded = false;
                foreach (var m in models.Arr)
                {
                    if (m == null || !SameModel(m.GetString("name") ?? m.GetString("model"), model)) continue;
                    f.Found = true;
                    f.Loaded = true;
                    int ctx = m.GetInt("context_length");
                    if (ctx > 0) f.LoadedContext = ctx;
                }
            }
            if (f.Found && f.LoadedContext <= 0 && f.ConfiguredContext <= 0) f.ContextIsServerDefault = true;
            return f;
        }
    }
}
