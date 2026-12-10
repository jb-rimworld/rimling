using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Llm
{
    // Asks a local AI server on this computer (only when the player's own-provider address is a loopback address) what it
    // knows about the chosen model: LM Studio GET /api/v0/models, Ollama POST /api/show + GET /api/ps. Best effort: every
    // failure is silent and simply means "unknown". Used to warn when the loaded context is too small for Rimling (models
    // then forget their instructions: "[Name]" instead of names, wrong counts, failing actions), to say when the server
    // reports no tool support, and to keep Rimling's own context budget inside the window the model really has.
    public static class LocalServerCheck
    {
        sealed class Entry { public LocalModelFacts Facts; public DateTime At; public bool Busy; }

        static readonly object gate = new object();
        static readonly Dictionary<string, Entry> cache = new Dictionary<string, Entry>();
        static readonly HashSet<string> warned = new HashSet<string>();
        static volatile int lastBaseTokens;
        const int TimeoutMs = 1200;
        const double UiRefreshSeconds = 15, WorkerRefreshSeconds = 120;

        // Instructions + tool list of the largest real request on the own-provider path this session (Rimling's estimate,
        // bytes/3). Autopilot turns carry longer instructions than chat; the largest counts, so the advice does not flip.
        public static int BaseTokens => lastBaseTokens > 0 ? lastBaseTokens : LocalModelInfo.DefaultBaseTokens;
        public static bool BaseMeasured => lastBaseTokens > 0;
        public static void NoteBase(int tokens) { if (tokens > lastBaseTokens) lastBaseTokens = tokens; }

        public static int NeedFor(RimlingSettings s) => LocalModelInfo.Need(BaseTokens, s?.customMaxOutputTokens ?? 0);

        // "http://127.0.0.1:1234" for a loopback own-provider address, else null (never asks anything off this computer).
        public static string LocalRoot(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) return null;
            try
            {
                string u = baseUrl.Trim();
                if (!u.Contains("://")) u = "http://" + u;
                var uri = new Uri(u);
                string h = uri.Host;
                bool local = h == "localhost" || h == "127.0.0.1" || h == "::1" || h == "[::1]";
                if (!local) return null;
                return uri.Scheme + "://" + (h == "localhost" ? "127.0.0.1" : uri.Host) + ":" + uri.Port;
            }
            catch { return null; }
        }

        static string Key(string root, string model) => root + "|" + (model ?? "").Trim();

        public static LocalModelFacts Cached(RimlingSettings s)
        {
            string root = LocalRoot(s?.customTextBaseUrl);
            if (root == null || string.IsNullOrWhiteSpace(s.customTextModel)) return null;
            lock (gate) return cache.TryGetValue(Key(root, s.customTextModel), out var e) ? e.Facts : null;
        }

        // MAIN THREAD (settings / wizard draw): refresh in the background, at most every 15 s per model.
        public static void Touch(RimlingSettings s, bool force = false)
        {
            string root = LocalRoot(s?.customTextBaseUrl);
            string model = s?.customTextModel?.Trim();
            if (root == null || string.IsNullOrEmpty(model)) return;
            string key = Key(root, model);
            lock (gate)
            {
                if (cache.TryGetValue(key, out var e) && (e.Busy || (!force && (DateTime.UtcNow - e.At).TotalSeconds < UiRefreshSeconds))) return;
                if (e == null) cache[key] = e = new Entry();
                e.Busy = true; e.At = DateTime.UtcNow;
            }
            Task.Run(() => Store(key, Fetch(root, model)));
        }

        // WORKER THREAD (before a chat request): blocking, at most every 2 minutes per model; returns what is known.
        public static LocalModelFacts Refresh(string baseUrl, string model)
        {
            string root = LocalRoot(baseUrl);
            if (root == null || string.IsNullOrWhiteSpace(model)) return null;
            string key = Key(root, model.Trim());
            lock (gate)
            {
                if (cache.TryGetValue(key, out var e) && (e.Busy || (DateTime.UtcNow - e.At).TotalSeconds < WorkerRefreshSeconds)) return e.Facts;
                if (e == null) cache[key] = e = new Entry();
                e.Busy = true; e.At = DateTime.UtcNow;
            }
            var f = Fetch(root, model.Trim());
            Store(key, f);
            return f;
        }

        static void Store(string key, LocalModelFacts f)
        {
            lock (gate)
            {
                if (!cache.TryGetValue(key, out var e)) cache[key] = e = new Entry();
                e.Busy = false; e.At = DateTime.UtcNow;
                if (f != null) e.Facts = f;
            }
        }

        // Blocking. Never throws.
        public static LocalModelFacts Fetch(string root, string model)
        {
            try
            {
                bool ollamaFirst = root.EndsWith(":11434", StringComparison.Ordinal);
                var first = ollamaFirst ? AskOllama(root, model) : AskLmStudio(root, model);
                if (first != null && first.Found) return first;
                var second = ollamaFirst ? AskLmStudio(root, model) : AskOllama(root, model);
                if (second != null && second.Found) return second;
                return first ?? second;
            }
            catch (Exception e) { RLog.Debug("local server check: " + e.Message); return null; }
        }

        static LocalModelFacts AskLmStudio(string root, string model)
        {
            foreach (string path in new[] { "/api/v0/models", "/api/v1/models" })
            {
                var r = Http.Get(root + path, null, TimeoutMs);
                if (r == null || !r.Ok || string.IsNullOrEmpty(r.Body)) continue;
                var f = LocalModelInfo.ParseLmStudio(r.Body, model);
                if (f != null) return f;
            }
            return null;
        }

        static LocalModelFacts AskOllama(string root, string model)
        {
            var show = Http.PostJson(root + "/api/show", JsonValue.NewObject().Set("model", model).ToJson(), null, TimeoutMs);
            var ps = Http.Get(root + "/api/ps", null, TimeoutMs);
            string showBody = show != null && show.Ok ? show.Body : null, psBody = ps != null && ps.Ok ? ps.Body : null;
            if (showBody == null && psBody == null) return null;
            return LocalModelInfo.ParseOllama(showBody, psBody, model);
        }

        // The window Rimling's context budget may use: the configured value, but never more than the server says it runs.
        public static int EffectiveContext(RimlingSettings s, LocalModelFacts f)
        {
            int configured = s?.customContextTokens ?? 0;
            int running = LocalModelInfo.RunningContext(f);
            if (running <= 0) return configured;
            return configured > 0 ? Math.Min(configured, running) : running;
        }

        // After a chat request on a local model whose loaded context is too small: one plain-words notice per model and
        // context size (taken by the Brain, which shows it in the chat).
        public static void NoteTooSmall(LocalModelFacts f, int need)
        {
            if (f == null) return;
            int running = LocalModelInfo.RunningContext(f);
            string key = f.Server + "|" + f.ModelId + "|" + running;
            lock (gate)
            {
                if (!warned.Add(key)) return;
                LocalModelNotice.Post(LlmText.Get(f.ContextIsServerDefault && f.LoadedContext <= 0 ? "Rimling.Llm.Local.ContextDefaultNotice" : "Rimling.Llm.Local.ContextNotice",
                    f.Server, running, need));
            }
        }

        // Overflow errors of local servers (LM Studio, llama.cpp, Ollama, vLLM): the prompt does not fit the loaded window.
        public static bool IsOverflowMessage(string providerMessage)
        {
            string m = (providerMessage ?? "").ToLowerInvariant();
            if (m.Length == 0) return false;
            return m.Contains("context length") || m.Contains("context size") || m.Contains("context window") || m.Contains("context_length")
                || m.Contains("exceed_context") || m.Contains("tokens to keep") || m.Contains("n_ctx") || m.Contains("maximum context")
                || (m.Contains("context") && (m.Contains("overflow") || m.Contains("exceed")));
        }
    }
}
