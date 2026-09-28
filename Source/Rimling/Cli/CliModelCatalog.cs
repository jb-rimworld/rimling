using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Cli
{
    // Models and effort levels per CLI (ICliService.ListModels) + the rules that turn the player's choice into
    // what each CLI accepts. Asks the installed CLI itself where that costs no tokens (checked 24.09.2026):
    //  - Claude Code 2.1.173: stream-json control_request {subtype:"initialize"} answers with "models"
    //    [{value, displayName, supportsEffort, supportedEffortLevels}] before any message (the answer also holds
    //    the account e-mail: it is parsed, never logged).
    //  - Codex 0.153.4: `codex debug models` prints the catalog as JSON (slug, visibility, priority,
    //    supported_reasoning_levels[].effort), ~0.5 s, no network turn.
    //  - Antigravity 1.2.10: `agy models` prints "id<TAB>label" lines; ids carry the level as a suffix
    //    (gemini-3.8-flash-low/-medium/-high, gemini-3.1-pro-high/-low, …). `--model <family> --effort <level>`
    //    resolves to the variant, a full id with a different --effort is rejected ("conflicts with --effort"), so
    //    Rimling shows families + levels and passes the full variant id (AgyModelId). Only with the player's
    //    Antigravity OK and login (it may open a browser when signed out).
    //  - Qwen Code: stream-json control_request {subtype:"get_available_models"} after "initialize"
    //    (source-checked on github.com/QwenLM/qwen-code main, NOT tested with an installed qwen).
    //  - ClaudeCompatible: the chosen provider preset's models (CliCompat), no process.
    // Results are cached (30 min; a failed ask is retried after 60 s, meanwhile a built-in list is shown).
    public static class CliModelCatalog
    {
        static readonly TimeSpan LiveTtl = TimeSpan.FromMinutes(30);
        static readonly TimeSpan FailTtl = TimeSpan.FromSeconds(60);

        // Low → high. Used to pick the closest supported level.
        static readonly string[] EffortOrder = { "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };
        static readonly string[] ClaudeEfforts = { "low", "medium", "high", "xhigh", "max" };
        // "ultra" (automatic task delegation) needs Codex's multi-agent feature, which Rimling switches off.
        static readonly string[] CodexEfforts = { "low", "medium", "high", "xhigh", "max" };
        static readonly string[] AgyLevels = { "low", "medium", "high" };

        sealed class Entry
        {
            public CliModelOptions Options;
            // model id → supported levels (missing key = unknown, pass the choice through; empty = no effort switch)
            public Dictionary<string, List<string>> ModelEfforts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // agy: model family → levels it offers (as suffixes)
            public Dictionary<string, List<string>> Variants = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // Claude: model id → (family, version) parsed from the id / display name (newest-model choice, ResolveModel)
            public Dictionary<string, ModelVer> Versions = new Dictionary<string, ModelVer>(StringComparer.OrdinalIgnoreCase);
            public DateTime ExpiresUtc, FetchedUtc;
            public string Exe;
        }

        struct ModelVer
        {
            public string Family; public int Major, Minor;
            public int CompareTo(ModelVer o) => Major != o.Major ? Major.CompareTo(o.Major) : Minor.CompareTo(o.Minor);
        }

        static readonly System.Text.RegularExpressions.Regex VerRx = new System.Text.RegularExpressions.Regex(
            @"(opus|sonnet|fable|haiku)[\s\-]+(\d+)(?:[.\-](\d{1,2})(?!\d))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // "claude-opus-5-5" / "Opus 5.5" → opus 5.5; "claude-sonnet-5" → sonnet 5.0; "opus" alone has no version.
        static bool TryParseVer(string idOrName, out ModelVer v)
        {
            v = default(ModelVer);
            if (string.IsNullOrEmpty(idOrName)) return false;
            var m = VerRx.Match(idOrName);
            if (!m.Success) return false;
            v.Family = m.Groups[1].Value.ToLowerInvariant();
            v.Major = int.Parse(m.Groups[2].Value);
            v.Minor = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
            return true;
        }

        static readonly object gate = new object();
        static readonly Dictionary<CliKind, Entry> cache = new Dictionary<CliKind, Entry>();
        static readonly Dictionary<CliKind, object> fetchLocks = new Dictionary<CliKind, object>();
        static readonly HashSet<CliKind> warming = new HashSet<CliKind>();

        // ---------------- listing ----------------

        // An explicit ask (settings page, "Refresh") reuses an answer only this long; the session-start checks
        // (Supported) use whatever is cached.
        static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(60);

        // WORKER THREAD (may start the CLI for a few seconds). Never null.
        public static CliModelOptions List(CliKind kind) => List(kind, AskAgainAfter);

        static CliModelOptions List(CliKind kind, TimeSpan reuseFor)
        {
            if (kind == CliKind.ClaudeCompatible) return WithCurrent(CompatOptions(), kind);
            object fl;
            lock (gate)
            {
                if (!fetchLocks.TryGetValue(kind, out fl)) { fl = new object(); fetchLocks[kind] = fl; }
            }
            lock (fl)
            {
                string exe = null;
                try { exe = CliLocator.Find(kind); } catch (Exception e) { RLog.Exception("cli: models locate", e); }
                Entry old;
                lock (gate) cache.TryGetValue(kind, out old);
                if (old != null && old.ExpiresUtc > DateTime.UtcNow && old.Exe == exe
                    && (!old.Options.Live || DateTime.UtcNow - old.FetchedUtc < reuseFor)) return WithCurrent(Clone(old.Options), kind);

                Entry fresh = null;
                if (exe != null)
                {
                    try { fresh = Fetch(kind, exe); }
                    catch (Exception e) { RLog.Exception("cli: list models " + kind, e); }
                }
                if (fresh != null && fresh.Options.Models.Count > 0)
                {
                    fresh.Options.Live = true;
                    fresh.FetchedUtc = DateTime.UtcNow;
                    fresh.ExpiresUtc = DateTime.UtcNow + LiveTtl;
                }
                else if (old != null && old.Options.Live && old.Exe == exe)
                {
                    fresh = old; // keep the last good answer, ask again a bit later
                    fresh.FetchedUtc = DateTime.UtcNow - reuseFor + FailTtl;
                    fresh.ExpiresUtc = DateTime.UtcNow + FailTtl;
                }
                else
                {
                    fresh = BuiltIn(kind); // Live = false: the settings page says it is a built-in list
                    fresh.ExpiresUtc = DateTime.UtcNow + FailTtl;
                }
                fresh.Exe = exe;
                if (kind == CliKind.Antigravity && fresh.Options.Live) fresh.Options.Note = CliText.T("Rimling.Cli.Models.AgyLevels");
                if (kind == CliKind.QwenCode && fresh.Options.Models.Count == 0) fresh.Options.Note = CliText.T("Rimling.Cli.Models.QwenOwn");
                lock (gate) cache[kind] = fresh;
                RLog.Debug("cli: models for " + kind + ": " + fresh.Options.Models.Count + (fresh.Options.Live ? " (asked the program)" : " (built-in)"));
                return WithCurrent(Clone(fresh.Options), kind);
            }
        }

        // Drop the cached list (e.g. after the player changed the program's path or signed in).
        public static void Forget(CliKind kind)
        {
            lock (gate) cache.Remove(kind);
        }

        // Fill the cache in the background (session start uses it to check model/effort combinations).
        public static void WarmInBackground(CliKind kind)
        {
            if (kind == CliKind.ClaudeCompatible || kind == CliKind.QwenCode) return;
            lock (gate)
            {
                if (cache.ContainsKey(kind) || warming.Contains(kind)) return;
                warming.Add(kind);
            }
            Task.Run(() =>
            {
                try { List(kind, LiveTtl); }
                catch (Exception e) { RLog.Exception("cli: warm models", e); }
                finally { lock (gate) warming.Remove(kind); }
            });
        }

        // The player's saved model is always offered (even if the program no longer lists it).
        static CliModelOptions WithCurrent(CliModelOptions o, CliKind kind)
        {
            try
            {
                string cur = RimlingMod.Settings?.CliModelFor(kind)?.Trim();
                if (kind == CliKind.Antigravity && !string.IsNullOrEmpty(cur)) cur = SplitLevel(cur, out _);
                if (!string.IsNullOrEmpty(cur) && !o.Models.Any(m => string.Equals(m, cur, StringComparison.OrdinalIgnoreCase))) o.Models.Add(cur);
            }
            catch (Exception) { }
            return o;
        }

        static CliModelOptions Clone(CliModelOptions o)
        {
            return new CliModelOptions
            {
                Kind = o.Kind,
                Models = new List<string>(o.Models),
                Efforts = new List<string>(o.Efforts),
                DefaultModel = o.DefaultModel,
                DefaultEffort = o.DefaultEffort,
                Live = o.Live,
                Note = o.Note,
            };
        }

        static Entry Fetch(CliKind kind, string exe)
        {
            switch (kind)
            {
                case CliKind.ClaudeCode: return FetchClaude(exe);
                case CliKind.Codex: return FetchCodex(exe);
                case CliKind.Antigravity: return FetchAgy(exe);
                case CliKind.QwenCode: return FetchQwen(exe);
                default: return null;
            }
        }

        // ---------------- Claude Code ----------------

        static Entry FetchClaude(string exe)
        {
            var env = CliEnv.ForBinary(exe);
            env["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1";
            env["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
            env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            env["DISABLE_AUTOUPDATER"] = "1";
            var args = new List<string>
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--tools", "", "--setting-sources", "", "--strict-mcp-config", "--disable-slash-commands",
            };
            var answers = Probe("claude-models", exe, args, CliPaths.WorkDir(CliKind.ClaudeCode), env,
                new List<JsonValue> { CliJson.Obj("subtype", "initialize") }, 25000);
            var models = answers.Count > 0 ? answers[0]?["models"] : null;
            if (models == null || !models.IsArray) return null;

            var e = new Entry { Options = NewOptions(CliKind.ClaudeCode) };
            e.Options.Efforts.AddRange(ClaudeEfforts);
            e.Options.DefaultEffort = CliKinds.DefaultEffort(CliKind.ClaudeCode);
            string def = CliKinds.DefaultModel(CliKind.ClaudeCode);
            e.Options.DefaultModel = def;
            e.Options.Models.Add(def);
            List<string> defaultEntryEfforts = null;
            bool defaultIsOpus = false;
            foreach (var m in models.Arr)
            {
                string id = m?.GetString("value");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var levels = new List<string>();
                if (m.GetBool("supportsEffort"))
                    foreach (var l in m.GetStringList("supportedEffortLevels"))
                        if (ClaudeEfforts.Contains(l)) levels.Add(l);
                if (id == "default")
                {
                    defaultEntryEfforts = levels;
                    defaultIsOpus = (m.GetString("description") ?? "").IndexOf("Opus", StringComparison.OrdinalIgnoreCase) >= 0;
                    continue; // Rimling has its own default; "opus" is offered below
                }
                if (!e.Options.Models.Contains(id)) e.Options.Models.Add(id);
                e.ModelEfforts[id] = levels;
                if (TryParseVer(m.GetString("displayName"), out var ver) || TryParseVer(id, out ver)) e.Versions[id] = ver;
            }
            WarnIfCliBehind(e);
            // Exact current model ids first: the short aliases below can point to OLDER models depending on the CLI
            // version (tested 28.09.2026: CLI 2.1.173 "sonnet" -> claude-sonnet-4-6, "opus" -> claude-opus-4-8).
            foreach (var exact in CurrentClaudeIds)
            {
                if (!e.Options.Models.Contains(exact)) e.Options.Models.Insert(0, exact);
                if (!e.ModelEfforts.ContainsKey(exact)) e.ModelEfforts[exact] = new List<string>(ClaudeEfforts);
            }
            // The CLI documents the aliases fable / opus / sonnet (and haiku). "opus" is hidden behind "default" on
            // plans where Opus is the default model.
            foreach (var alias in new[] { "sonnet", "opus", "fable", "haiku" })
                if (!e.Options.Models.Contains(alias)) e.Options.Models.Add(alias);
            if (defaultIsOpus && defaultEntryEfforts != null && !e.ModelEfforts.ContainsKey("opus")) e.ModelEfforts["opus"] = defaultEntryEfforts;
            return e;
        }

        // ---------------- Codex ----------------

        static Entry FetchCodex(string exe)
        {
            var r = CliProcess.Run(exe, new List<string> { "debug", "models" }, CliPaths.WorkDir(CliKind.Codex), CliEnv.ForBinary(exe), 20000,
                maxStdoutChars: 8 * 1024 * 1024);
            string text = r.Stdout ?? "";
            int brace = text.IndexOf('{');
            if (brace < 0) { RLog.Debug("cli: codex debug models gave no JSON (exit " + r.ExitCode + ")"); return null; }
            var j = JsonValue.Parse(text.Substring(brace));
            var models = j?["models"];
            if (models == null || !models.IsArray) return null;

            var rows = new List<KeyValuePair<double, JsonValue>>();
            foreach (var m in models.Arr)
            {
                if (m == null || !m.IsObject) continue;
                string vis = m.GetString("visibility");
                if (!string.IsNullOrEmpty(vis) && vis != "list") continue;
                if (string.IsNullOrWhiteSpace(m.GetString("slug"))) continue;
                rows.Add(new KeyValuePair<double, JsonValue>(m.GetDouble("priority", 1000), m));
            }
            if (rows.Count == 0) return null;
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));

            var e = new Entry { Options = NewOptions(CliKind.Codex) };
            var union = new HashSet<string>();
            foreach (var row in rows)
            {
                var m = row.Value;
                string slug = m.GetString("slug").Trim();
                if (e.Options.Models.Contains(slug)) continue;
                e.Options.Models.Add(slug);
                var levels = new List<string>();
                var sup = m["supported_reasoning_levels"];
                if (sup != null && sup.IsArray)
                    foreach (var l in sup.Arr)
                    {
                        string eff = l?.GetString("effort");
                        if (eff != null && CodexEfforts.Contains(eff)) { levels.Add(eff); union.Add(eff); }
                    }
                e.ModelEfforts[slug] = levels;
            }
            foreach (var eff in CodexEfforts) if (union.Contains(eff)) e.Options.Efforts.Add(eff);
            string def = CliKinds.DefaultModel(CliKind.Codex);
            // Newest = the program's own top-priority listed model (gpt-6-astra on 28.09.2026), not a fixed name.
            e.Options.DefaultModel = e.Options.Models[0];
            e.Options.DefaultEffort = e.Options.Efforts.Contains("low") ? "low" : (e.Options.Efforts.FirstOrDefault() ?? "");
            return e;
        }

        // ---------------- Antigravity ----------------

        static Entry FetchAgy(string exe)
        {
            // Needs the player's OK (it uses their Google login) and an existing login: when signed out,
            // `agy models` may open a browser window.
            if (!AgyHome.Consent || !AgyHome.UserSignedIn) return null;
            var r = CliProcess.Run(exe, new List<string> { "models" }, CliPaths.WorkDir(CliKind.Antigravity), CliEnv.ForBinary(exe), 20000);
            var ids = new List<string>();
            // The list normally goes to stdout; with some output setups agy prints it on stderr (seen 24.09.2026).
            foreach (var raw in ((r.Stdout ?? "") + "\n" + (r.Stderr ?? "")).Split('\n'))
            {
                string line = raw.Trim('\r', ' ');
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue; // "Fetching available models..." and blank lines
                string id = line.Substring(0, tab).Trim();
                if (id.Length > 0 && id.IndexOf(' ') < 0 && !ids.Contains(id)) ids.Add(id);
            }
            if (ids.Count == 0) { RLog.Debug("cli: agy models gave no list (exit " + r.ExitCode + ")"); return null; }
            return AgyEntry(ids);
        }

        static Entry AgyEntry(IEnumerable<string> ids)
        {
            var e = new Entry { Options = NewOptions(CliKind.Antigravity) };
            foreach (var id in ids)
            {
                string fam = SplitLevel(id, out string level);
                if (!e.Options.Models.Contains(fam)) e.Options.Models.Add(fam);
                if (level.Length > 0)
                {
                    if (!e.Variants.TryGetValue(fam, out var lv)) { lv = new List<string>(); e.Variants[fam] = lv; }
                    if (!lv.Contains(level)) lv.Add(level);
                }
            }
            foreach (var kv in e.Variants) e.ModelEfforts[kv.Key] = kv.Value;
            // Plain ids (e.g. claude-sonnet-4-6) have no level switch.
            foreach (var m in e.Options.Models) if (!e.ModelEfforts.ContainsKey(m)) e.ModelEfforts[m] = new List<string>();
            e.Options.Efforts.AddRange(AgyLevels);
            string def = NewestGeminiFlash(e.Options.Models) ?? CliKinds.DefaultModel(CliKind.Antigravity);
            e.Options.DefaultModel = e.Options.Models.Contains(def) ? def : e.Options.Models[0];
            e.Options.DefaultEffort = CliKinds.DefaultEffort(CliKind.Antigravity);
            return e;
        }

        static readonly System.Text.RegularExpressions.Regex FlashRx = new System.Text.RegularExpressions.Regex(
            @"^gemini-(\d+)\.(\d+)-flash$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // The highest gemini-N.M-flash family in the list (the fast everyday tier), null when none.
        static string NewestGeminiFlash(IEnumerable<string> families)
        {
            string best = null; int bMaj = -1, bMin = -1;
            foreach (var f in families)
            {
                var m = FlashRx.Match(f ?? "");
                if (!m.Success) continue;
                int maj = int.Parse(m.Groups[1].Value), min = int.Parse(m.Groups[2].Value);
                if (maj > bMaj || (maj == bMaj && min > bMin)) { best = f; bMaj = maj; bMin = min; }
            }
            return best;
        }

        // "gemini-3.8-flash-low" → "gemini-3.8-flash" + "low"; ids without a level suffix are returned unchanged.
        public static string SplitLevel(string id, out string level)
        {
            level = "";
            if (string.IsNullOrEmpty(id)) return id ?? "";
            foreach (var l in AgyLevels)
            {
                string suffix = "-" + l;
                if (id.Length > suffix.Length && id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    level = l;
                    return id.Substring(0, id.Length - suffix.Length);
                }
            }
            return id;
        }

        // The full agy model id for a family (or full id) + level. Unknown families/levels: the model is kept as the
        // player wrote it (agy reports a model error that CliErrors turns into "pick another model").
        public static string AgyModelId(string model, string effort)
        {
            model = (model ?? "").Trim();
            if (model.Length == 0) return model;
            string fam = SplitLevel(model, out string level);
            var levels = Supported(CliKind.Antigravity, fam);
            if (levels == null || levels.Count == 0) return model; // plain id or not known
            string want = Normalize(effort);
            if (want.Length == 0) want = level.Length > 0 ? level : CliKinds.DefaultEffort(CliKind.Antigravity);
            if (!levels.Contains(want)) want = Closest(want, levels);
            return fam + "-" + want;
        }

        // ---------------- Qwen Code ----------------

        static Entry FetchQwen(string exe)
        {
            var args = new List<string> { "--input-format", "stream-json", "--output-format", "stream-json", "--channel=SDK" };
            var answers = Probe("qwen-models", exe, args, CliPaths.WorkDir(CliKind.QwenCode), QwenEnv.Build(exe),
                new List<JsonValue> { CliJson.Obj("subtype", "initialize"), CliJson.Obj("subtype", "get_available_models") }, 30000);
            var models = answers.Count > 1 ? answers[1]?["models"] : null;
            if (models == null || !models.IsArray) return null;
            var e = new Entry { Options = NewOptions(CliKind.QwenCode) };
            foreach (var m in models.Arr)
            {
                string id = m?.GetString("id");
                if (!string.IsNullOrWhiteSpace(id) && !e.Options.Models.Contains(id.Trim())) e.Options.Models.Add(id.Trim());
            }
            e.Options.DefaultModel = ""; // the model the player chose in Qwen Code itself
            return e;
        }

        // ---------------- compatible endpoints ----------------

        static CliModelOptions CompatOptions()
        {
            var s = RimlingMod.Settings;
            var o = NewOptions(CliKind.ClaudeCompatible);
            o.Models.AddRange(CliCompat.Models(s));
            o.Efforts.AddRange(CliCompat.Efforts);
            o.DefaultModel = CliCompat.DefaultModel(s);
            o.DefaultEffort = "";
            string provider = CliCompat.ProviderName(s);
            o.Note = o.Models.Count > 0 ? CliText.T("Rimling.Cli.Models.Compat", provider) : CliText.T("Rimling.Cli.Models.CompatCustom");
            return o;
        }

        // ---------------- built-in lists (verified live on 24.09.2026) ----------------

        static CliModelOptions NewOptions(CliKind kind) => new CliModelOptions { Kind = kind, Live = false };

        // Newest Claude models by exact id (newest CLIs needed: Opus 5.5 requires Claude Code 2.1.280+).
        static readonly string[] CurrentClaudeIds = { "claude-fable-5-1", "claude-sonnet-5-5", "claude-opus-5-5" };

        static Entry BuiltIn(CliKind kind)
        {
            var e = new Entry { Options = NewOptions(kind) };
            switch (kind)
            {
                case CliKind.ClaudeCode:
                    e.Options.Models.AddRange(new[] { CliKinds.DefaultModel(kind) });
                    foreach (var exact in CurrentClaudeIds)
                        if (!e.Options.Models.Contains(exact))
                        {
                            e.Options.Models.Add(exact); e.ModelEfforts[exact] = new List<string>(ClaudeEfforts);
                            if (TryParseVer(exact, out var bv)) e.Versions[exact] = bv;
                        }
                    e.Options.Models.AddRange(new[] { "sonnet", "opus", "fable", "haiku" });
                    e.Options.Efforts.AddRange(ClaudeEfforts);
                    e.ModelEfforts["sonnet"] = new List<string> { "low", "medium", "high", "max" };
                    e.ModelEfforts["haiku"] = new List<string>();
                    break;
                case CliKind.Codex:
                    e.Options.Models.AddRange(new[] { "gpt-6-astra", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna", "gpt-5.5" });
                    e.Options.Efforts.AddRange(CodexEfforts);
                    e.ModelEfforts["gpt-5.5"] = new List<string> { "low", "medium", "high", "xhigh" };
                    break;
                case CliKind.Antigravity:
                    return AgyEntry(new[]
                    {
                        "gemini-3.8-flash-high", "gemini-3.8-flash-medium", "gemini-3.8-flash-low",
                        "gemini-3.7-flash-high", "gemini-3.7-flash-medium", "gemini-3.7-flash-low",
                        "gemini-3.6-flash-high", "gemini-3.6-flash-medium", "gemini-3.6-flash-low",
                        "gemini-3.1-pro-high", "gemini-3.1-pro-low",
                        "claude-sonnet-4-6", "claude-opus-4-6-thinking", "gpt-oss-120b-medium",
                    });
            }
            e.Options.DefaultModel = CliKinds.DefaultModel(kind);
            e.Options.DefaultEffort = CliKinds.DefaultEffort(kind);
            return e;
        }

        // ---------------- newest model (automatic default) ----------------

        // What to start the program with. Nothing chosen ("" / default / auto / latest) or a family alias
        // (Claude: opus / sonnet / fable) means "the NEWEST model of that family the installed program offers"
        // (asked live; Claude Code's own alias can lag behind, so the highest listed version wins). An exact id or a
        // model the player picked in the list is kept as chosen, so an older model is always one deliberate click away.
        // WORKER THREAD (a cold cache asks the program once, no tokens).
        public static string ResolveModel(CliKind kind, string chosen)
        {
            chosen = (chosen ?? "").Trim();
            string fallback = chosen.Length > 0 ? chosen : (CliKinds.DefaultModel(kind) ?? "");
            try
            {
                if (kind == CliKind.ClaudeCompatible || kind == CliKind.QwenCode) return fallback;
                string low = chosen.ToLowerInvariant();
                bool auto = low.Length == 0 || low == "default" || low == "auto" || low == "latest";
                Entry e = EntryFor(kind);
                if (e == null) return fallback;
                switch (kind)
                {
                    case CliKind.ClaudeCode:
                    {
                        string fam = auto ? "sonnet" : low;
                        if (fam != "opus" && fam != "sonnet" && fam != "fable") return fallback;
                        string best = NewestClaude(e, fam);
                        return best ?? fallback;
                    }
                    case CliKind.Codex:
                        return auto && !string.IsNullOrEmpty(e.Options.DefaultModel) ? e.Options.DefaultModel : fallback;
                    case CliKind.Antigravity:
                        return auto && !string.IsNullOrEmpty(e.Options.DefaultModel) ? e.Options.DefaultModel : fallback;
                }
            }
            catch (Exception ex) { RLog.Exception("cli: resolve model", ex); }
            return fallback;
        }

        // The cached answer of the program (asked once when nothing is cached), else the built-in list.
        static Entry EntryFor(CliKind kind)
        {
            Entry e;
            lock (gate) cache.TryGetValue(kind, out e);
            if (e == null)
            {
                try { List(kind, LiveTtl); } catch (Exception ex) { RLog.Exception("cli: ask models", ex); }
                lock (gate) cache.TryGetValue(kind, out e);
            }
            return e ?? BuiltIn(kind);
        }

        // Highest version of the family among the models the program lists; on a tie the alias wins (the program keeps
        // it current itself). Null when nothing of that family has a known version.
        static string NewestClaude(Entry e, string family)
        {
            string best = null; ModelVer bv = default(ModelVer);
            foreach (var m in e.Options.Models)
            {
                if (!e.Versions.TryGetValue(m, out var v) || v.Family != family) continue;
                bool alias = string.Equals(m, family, StringComparison.OrdinalIgnoreCase);
                if (best == null) { best = m; bv = v; continue; }
                int c = v.CompareTo(bv);
                if (c > 0 || (c == 0 && alias)) { best = m; bv = v; }
            }
            return best;
        }

        // The newest models Rimling knows are newer than what this Claude Code lists → it needs `claude update`.
        static void WarnIfCliBehind(Entry e)
        {
            try
            {
                foreach (var known in CurrentClaudeIds)
                {
                    if (!TryParseVer(known, out var kv)) continue;
                    string best = NewestClaude(e, kv.Family);
                    if (best == null || !e.Versions.TryGetValue(best, out var lv)) continue;
                    if (lv.CompareTo(kv) < 0)
                        RLog.Warn("cli: this Claude Code lists " + kv.Family + " " + lv.Major + "." + lv.Minor + " as its newest, but " + known + " exists - run `claude update` to use it");
                }
            }
            catch (Exception) { }
        }

        // ---------------- effort rules ----------------

        public static string Normalize(string effort) => (effort ?? "").Trim().ToLowerInvariant();

        // Levels the program accepts at all (independent of the model).
        public static IList<string> AllowedEfforts(CliKind kind)
        {
            switch (kind)
            {
                case CliKind.ClaudeCode: return ClaudeEfforts;
                case CliKind.Codex: return CodexEfforts;
                case CliKind.Antigravity: return AgyLevels;
                case CliKind.ClaudeCompatible: return CliCompat.Efforts;
                default: return new string[0];
            }
        }

        // Levels the given model supports: null = not known (pass the choice through), empty = no effort switch.
        // Uses the cached answer of the program, else the built-in list; starts a background ask when nothing
        // is cached yet.
        public static List<string> Supported(CliKind kind, string model)
        {
            if (string.IsNullOrEmpty(model) || kind == CliKind.ClaudeCompatible || kind == CliKind.QwenCode) return null;
            Entry e;
            lock (gate) cache.TryGetValue(kind, out e);
            if (e == null)
            {
                WarmInBackground(kind);
                e = BuiltIn(kind);
            }
            string key = model.Trim();
            if (kind == CliKind.Antigravity) key = SplitLevel(key, out _);
            return e.ModelEfforts.TryGetValue(key, out var l) ? new List<string>(l) : null;
        }

        // The effort to send for kind/model ("" = leave it out). effort "" means the player chose none: the
        // caller has already applied CliKinds.DefaultEffort.
        public static string EffectiveEffort(CliKind kind, string model, string effort)
        {
            string want = Normalize(effort);
            if (want.Length == 0) return "";
            var allowed = AllowedEfforts(kind);
            if (allowed.Count == 0) return "";
            if (!allowed.Contains(want)) want = Closest(want, allowed);
            var sup = Supported(kind, model);
            if (sup == null) return want;
            if (sup.Count == 0) return "";
            return sup.Contains(want) ? want : Closest(want, sup);
        }

        // Highest supported level not above the wanted one; if all are higher, the lowest supported one.
        static string Closest(string want, IList<string> supported)
        {
            if (supported == null || supported.Count == 0) return "";
            int w = Array.IndexOf(EffortOrder, want);
            if (w < 0) w = Array.IndexOf(EffortOrder, "low");
            string best = null, lowest = null;
            int bestIdx = -1, lowestIdx = int.MaxValue;
            foreach (var s in supported)
            {
                int i = Array.IndexOf(EffortOrder, s);
                if (i < 0) continue;
                if (i <= w && i > bestIdx) { best = s; bestIdx = i; }
                if (i < lowestIdx) { lowest = s; lowestIdx = i; }
            }
            return best ?? lowest ?? supported[0];
        }

        // ---------------- stream-json probe (Claude Code, Qwen Code) ----------------

        // Starts the CLI in stream-json mode, sends the control requests one after another (each waits for its
        // answer), returns each answer's payload (null where it failed) and stops the CLI. No user message is sent,
        // so no tokens are used. Answers are never logged (Claude's holds the account e-mail).
        static List<JsonValue> Probe(string label, string exe, IList<string> args, string cwd, Dictionary<string, string> env,
            IList<JsonValue> requests, int timeoutMs)
        {
            var result = new List<JsonValue>();
            var answers = new Dictionary<string, JsonValue>();
            var signal = new ManualResetEventSlim(false);
            bool exited = false;
            var p = CliProcess.Start(label, exe, args, cwd, env,
                line =>
                {
                    var v = JsonValue.Parse(line);
                    if (v == null || !v.IsObject || v.GetString("type") != "control_response") return;
                    var resp = v["response"];
                    string rid = resp?.GetString("request_id");
                    if (rid == null) return;
                    lock (answers) answers[rid] = resp;
                    signal.Set();
                },
                () => { exited = true; signal.Set(); }, null, out string err);
            if (p == null)
            {
                RLog.Debug("cli: " + label + " could not start: " + CliErrors.Short(err));
                return result;
            }
            try
            {
                var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                for (int i = 0; i < requests.Count; i++)
                {
                    string rid = "rimling-" + label + "-" + i;
                    if (!p.SendJson(CliJson.Obj("type", "control_request", "request_id", rid, "request", requests[i]))) break;
                    JsonValue got = null;
                    while (DateTime.UtcNow < until)
                    {
                        lock (answers) answers.TryGetValue(rid, out got);
                        if (got != null || exited) break;
                        signal.Wait(200);
                        signal.Reset();
                    }
                    if (got == null) { RLog.Debug("cli: " + label + " gave no answer" + (exited ? " (stopped: " + CliErrors.Short(p.StderrTail(), 200) + ")" : "")); break; }
                    if (got.GetString("subtype") != "success")
                    {
                        RLog.Debug("cli: " + label + " refused request " + i + ": " + CliErrors.Short(CliJson.Str(got, "error") ?? "error", 200));
                        result.Add(null);
                        break;
                    }
                    result.Add(got["response"]);
                }
            }
            finally
            {
                p.CloseStdin();
                p.Stop(300);
            }
            return result;
        }
    }
}
