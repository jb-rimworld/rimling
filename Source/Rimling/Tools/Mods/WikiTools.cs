using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Rimling.Core;
using Verse;

namespace Rimling.Tools.Mods
{
    // get_info_wiki: offline copy of the RimWorld Wiki (Wiki/wiki.json.gz, CC BY-SA 3.0) as a reference the model can look up -
    // mechanics, strategies, guides, events, items. Loaded lazily on a worker thread (no game access at all).
    [RimlingToolProvider]
    public static class WikiTools
    {
        sealed class Page
        {
            public string Title, Lead;
            public List<string> Cats = new List<string>();
            public List<KeyValuePair<string, string>> Facts = new List<KeyValuePair<string, string>>();
            public List<KeyValuePair<string, string>> Sections = new List<KeyValuePair<string, string>>();
            public string TitleLow;
        }

        static readonly object gate = new object();
        static List<Page> pages;
        static Dictionary<string, Page> byTitle;
        static string loadError;
        static string rootDir;
        sealed class CacheEntry { public bool Ok; public string Error, Text; }
        static readonly Dictionary<string, CacheEntry> cache = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

        public static void Register()
        {
            try { rootDir = RimlingMod.Content?.RootDir; } catch { }
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_info_wiki",
                Category = "observe",
                Description =
                    "Look things up in an offline copy of the RimWorld Wiki: game mechanics (mood, temperature, raid points, research), strategy guides " +
                    "('Colony Building Guide', 'Intermediate Midgame Guide', 'Defense tactics', 'Events Guide', 'Extreme Cold Guide', 'Advanced Endgame Guide'), " +
                    "events and threats (e.g. 'Toxic fallout', 'Mechanoid', 'Siege'), animals, plants, items and buildings. query: a page name or keywords. " +
                    "Returns at most three matching pages; the chosen page includes facts, lead, at most 20 section names and matching text. section reads one named section. " +
                    "Use only when a missing mechanic blocks the next decision, at most once per calm turn and normally four times per run. Inspect live state first; " +
                    "never delay urgent combat/medical work, never pause for a lookup, and prefer live defs/get_mod_info for mods. Cached identical queries are reused.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"query\":{\"type\":\"string\",\"description\":\"Page name or keywords, e.g. 'Defense tactics', 'freezer temperature', 'siege'.\"}," +
                                   "\"section\":{\"type\":\"string\",\"description\":\"Optional section name of that page to read.\"}," +
                                   "\"list\":{\"type\":\"boolean\",\"description\":\"Only list matching page names.\"}," +
                                   "\"max_chars\":{\"type\":\"integer\",\"minimum\":500,\"maximum\":4000,\"description\":\"Text budget (default 1800; request more only when needed).\"}}," +
                                   "\"required\":[\"query\"]}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                ExecuteWorker = Lookup
            });
        }

        static bool EnsureLoaded()
        {
            lock (gate)
            {
                if (pages != null) return true;
                if (loadError != null) return false;
                try
                {
                    string path = Path.Combine(Path.Combine(rootDir ?? "", "Wiki"), "wiki.json.gz");
                    if (!File.Exists(path)) { loadError = "The wiki data file is missing (" + path + ")."; return false; }
                    string json;
                    using (var fs = File.OpenRead(path))
                    using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                    using (var sr = new StreamReader(gz, Encoding.UTF8)) json = sr.ReadToEnd();
                    var root = JsonValue.Parse(json);
                    var list = new List<Page>();
                    var map = new Dictionary<string, Page>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in root["pages"].Arr)
                    {
                        var pg = new Page { Title = p.GetString("t") ?? "", Lead = p.GetString("l") ?? "" };
                        pg.TitleLow = pg.Title.ToLowerInvariant();
                        var c = p["c"]; if (c != null && c.IsArray) foreach (var x in c.Arr) pg.Cats.Add(x.AsString(""));
                        var f = p["f"]; if (f != null && f.IsObject) foreach (var kv in f.Obj) pg.Facts.Add(new KeyValuePair<string, string>(kv.Key, kv.Value.AsString("")));
                        var s = p["s"]; if (s != null && s.IsArray) foreach (var x in s.Arr) if (x.IsArray && x.Arr.Count >= 2) pg.Sections.Add(new KeyValuePair<string, string>(x.Arr[0].AsString(""), x.Arr[1].AsString("")));
                        list.Add(pg);
                        map[pg.Title] = pg;
                    }
                    var al = root["aliases"];
                    if (al != null && al.IsObject)
                        foreach (var kv in al.Obj)
                            if (!map.ContainsKey(kv.Key) && map.TryGetValue(kv.Value.AsString(""), out var target)) map[kv.Key] = target;
                    pages = list;
                    byTitle = map;
                    RLog.Debug("wiki: " + list.Count + " pages loaded");
                    return true;
                }
                catch (Exception e) { loadError = "Could not read the wiki data: " + e.Message; return false; }
            }
        }

        static string[] Tokens(string q) =>
            (q ?? "").ToLowerInvariant().Split(new[] { ' ', ',', '.', ';', ':', '-', '_', '/', '?', '!', '(', ')', '\'' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length > 1 && !Stop.Contains(t)).ToArray();

        static readonly HashSet<string> Stop = new HashSet<string> { "the", "a", "an", "of", "to", "in", "and", "or", "for", "how", "what", "is", "do", "does", "with", "my", "on" };

        static List<KeyValuePair<Page, int>> Search(string q)
        {
            var res = new List<KeyValuePair<Page, int>>();
            if (byTitle.TryGetValue(q.Trim(), out var exact)) res.Add(new KeyValuePair<Page, int>(exact, 1000000));
            var toks = Tokens(q);
            if (toks.Length == 0) return res;
            foreach (var p in pages)
            {
                if (exact != null && ReferenceEquals(p, exact)) continue;
                int score = 0, titleHits = 0;
                foreach (var t in toks)
                {
                    if (p.TitleLow.Contains(t)) { score += 60; titleHits++; }
                    if (p.Lead.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) score += 6;
                    foreach (var s in p.Sections) if (s.Key.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) { score += 12; break; }
                }
                if (titleHits == toks.Length) score += 120;
                if (p.TitleLow.Contains("guide") || p.TitleLow.Contains("tactics")) score += score > 0 ? 15 : 0;
                // With several search words, title coverage is the primary ordering criterion. Lead/section text then
                // breaks ties, so a generic guide cannot outrank a title containing more of the requested concepts.
                if (score > 0) res.Add(new KeyValuePair<Page, int>(p, titleHits * 10000 + score - Math.Min(40, p.Title.Length / 4)));
            }
            return res.OrderByDescending(x => x.Value).Take(12).ToList();
        }

        static ToolResult Lookup(ToolContext ctx, JsonValue a)
        {
            int call = SessionLog.CountWikiCall();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string scope = !string.IsNullOrEmpty(AutopilotTelemetry.RunId) ? "run:" + AutopilotTelemetry.RunId
                : ctx?.Turn != null ? "turn:" + ctx.Turn.BrainTurnId : "session";
            string key = scope + "|" + (a?.GetString("query") ?? "").Trim().ToLowerInvariant() + "|" +
                         (a?.GetString("section") ?? "").Trim().ToLowerInvariant() + "|" + (a?.GetBool("list") ?? false) + "|" + (a?.GetInt("max_chars", 1800) ?? 1800);
            CacheEntry hit;
            lock (gate) cache.TryGetValue(key, out hit);
            if (hit != null)
            {
                var cached = hit.Ok ? ToolResult.Success(hit.Text) : ToolResult.Fail(hit.Error, hit.Text);
                SessionLog.Write("wiki_lookup", o => o.Set("wiki_calls", call).Set("cache_hit", true).Set("scope", scope)
                    .Set("query", a?.GetString("query") ?? "").Set("ms", sw.ElapsedMilliseconds).Set("chars", hit.Text?.Length ?? 0));
                return cached;
            }
            ToolResult result;
            try
            {
                var task = Task.Run(() => LookupCore(ctx, a));
                result = task.Wait(5000) ? task.Result : ToolResult.Fail("timeout", "Wiki lookup exceeded 5 seconds; continue without retrying this turn.");
            }
            catch (Exception e) { result = ToolResult.Fail("failed", "Wiki lookup failed: " + e.GetBaseException().Message); }
            if (result.Error != "timeout")
            {
                lock (gate)
                {
                    if (cache.Count >= 64) cache.Remove(cache.Keys.First());
                    cache[key] = new CacheEntry { Ok = result.Ok, Error = result.Error, Text = result.Text };
                }
            }
            SessionLog.Write("wiki_lookup", o => o.Set("wiki_calls", call).Set("cache_hit", false).Set("scope", scope)
                .Set("query", a?.GetString("query") ?? "").Set("ms", sw.ElapsedMilliseconds).Set("chars", result.Text?.Length ?? 0)
                .Set("ok", result.Ok).Set("error", result.Error ?? ""));
            return result;
        }

        static ToolResult LookupCore(ToolContext ctx, JsonValue a)
        {
            string q = (a?.GetString("query") ?? "").Trim();
            if (q.Length == 0) return ToolResult.Fail("invalid_args", "query is required.");
            if (!EnsureLoaded()) return ToolResult.Fail("unavailable", loadError ?? "Wiki not available.");
            var hits = Search(q);
            if (hits.Count == 0) return ToolResult.Fail("not_found", "No wiki page matches '" + q + "'. Try other words or a page name like 'Defense tactics'.");
            int budget = Math.Max(500, Math.Min(4000, a.GetInt("max_chars", 1800)));
            if (a.GetBool("list"))
                return ToolResult.Success("Wiki pages for '" + q + "': " + string.Join("; ", hits.Take(3).Select(h => h.Key.Title).ToArray()));
            var p = hits[0].Key;
            var sb = new StringBuilder();
            sb.Append("WIKI: ").Append(p.Title);
            if (p.Cats.Count > 0) sb.Append(" [").Append(string.Join(", ", p.Cats.Take(5).ToArray())).Append(']');
            sb.Append('\n');
            if (p.Facts.Count > 0) sb.Append("Facts: ").Append(string.Join("; ", p.Facts.Take(15).Select(f => f.Key + "=" + f.Value).ToArray())).Append('\n');
            string want = a.GetString("section");
            var toks = Tokens(q);
            if (!string.IsNullOrEmpty(want))
            {
                var sec = p.Sections.FirstOrDefault(s => string.Equals(s.Key, want, StringComparison.OrdinalIgnoreCase));
                if (sec.Key == null) sec = p.Sections.FirstOrDefault(s => s.Key.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0);
                if (sec.Key == null) return ToolResult.Fail("not_found", "Page '" + p.Title + "' has no section '" + want + "'. Sections: " + string.Join(", ", p.Sections.Take(20).Select(s => s.Key).ToArray()));
                sb.Append("== ").Append(sec.Key).Append(" ==\n").Append(Cut(sec.Value, budget));
            }
            else
            {
                sb.Append(Cut(p.Lead, Math.Min(1200, budget / 2))).Append('\n');
                if (p.Sections.Count > 0) sb.Append("Sections: ").Append(string.Join(" | ", p.Sections.Take(20).Select(s => s.Key).ToArray())).Append('\n');
                int left = budget - sb.Length;
                // sections whose name or text match the query words (beyond the page title)
                var extra = toks.Where(t => !p.TitleLow.Contains(t)).ToArray();
                var ranked = p.Sections.Select(s => new { s, score = extra.Sum(t => (s.Key.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 5 : 0) + (s.Value.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0)) })
                    .Where(x => extra.Length == 0 ? true : x.score > 0).OrderByDescending(x => x.score).Take(3);
                foreach (var r in ranked)
                {
                    if (left < 200) break;
                    string part = "== " + r.s.Key + " ==\n" + Cut(r.s.Value, left - 20) + "\n";
                    sb.Append(part);
                    left -= part.Length;
                }
            }
            if (hits.Count > 1) sb.Append("Other pages: ").Append(string.Join("; ", hits.Skip(1).Take(2).Select(h => h.Key.Title).ToArray())).Append('\n');
            const string source = "(Source: RimWorld Wiki, CC BY-SA 3.0 - may lag behind the current version; live game data and mods win.)";
            return ToolResult.Success(Cut(sb.ToString(), Math.Max(300, budget - source.Length - 1)) + "\n" + source);
        }

        static string Cut(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= max) return s;
            int cut = s.LastIndexOf('\n', Math.Max(0, max - 1));
            if (cut < max / 2) cut = max;
            return s.Substring(0, cut) + " …";
        }
    }
}
