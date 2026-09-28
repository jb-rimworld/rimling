using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Llm
{
    // OpenRouter model catalog: fetch (no key needed), filter, price normalization, tier suggestions,
    // optional live probes, cached in settings for 24 h. Thread-safe; callbacks arrive on the main thread.
    public sealed class ModelCatalog : IModelCatalog
    {
        public static ModelCatalog Instance { get; private set; }
        static readonly string[] EffortOrder = { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };

        readonly object gate = new object();
        readonly List<Action<bool>> waiting = new List<Action<bool>>();
        volatile CatalogSnapshot snap = new CatalogSnapshot();
        volatile bool loading;
        bool probeAgain;
        int version;
        volatile string progressText, lastError, probeNote;
        readonly Dictionary<string, object> views = new Dictionary<string, object>();
        int viewsVersion = -1;

        public ModelCatalog() { Instance = this; }

        public bool Loading => loading;
        public long LoadedAtUnix => snap.LoadedAtUnix;

        public string Status
        {
            get
            {
                try
                {
                    if (loading) return progressText ?? LlmText.Get("Rimling.Llm.Status.Loading");
                    var s = snap;
                    string text;
                    if (s.LoadedAtUnix == 0)
                        text = lastError != null ? LlmText.Get("Rimling.Llm.Status.Failed", lastError) : LlmText.Get("Rimling.Llm.Status.NotLoaded");
                    else
                    {
                        text = LlmText.Get("Rimling.Llm.Status.Loaded", VisibleCount(ModelKind.Text), VisibleCount(ModelKind.Tts), VisibleCount(ModelKind.Stt), LlmText.Ago(s.LoadedAtUnix));
                        if (lastError != null) text += " " + LlmText.Get("Rimling.Llm.Status.KeptOld", lastError);
                    }
                    if (s.Widened.Count > 0)
                    {
                        var kinds = new List<string>();
                        foreach (var k in s.Widened) kinds.Add(LlmText.KindName(k));
                        text += " " + LlmText.Get("Rimling.Llm.Status.Widened", string.Join(", ", kinds));
                    }
                    if (probeNote != null) text += " " + probeNote;
                    return text;
                }
                catch (Exception e) { return e.Message; }
            }
        }

        // ---------- queries ----------
        public IReadOnlyList<ModelInfo> Models(ModelKind kind)
        {
            var s = RimlingMod.Settings;
            var tier = s?.modelTier ?? ModelTier.Balanced;
            bool free = s != null && s.allowFreeModels;
            string key = "m|" + kind + "|" + tier + "|" + free;
            lock (gate)
            {
                EnsureViews();
                if (views.TryGetValue(key, out var cached)) return (List<ModelInfo>)cached;
                var visible = Visible(snap, kind, free);
                var scores = ModelRanker.Score(ModelRanker.NonFailed(visible), tier);
                foreach (var m in visible) m.Score = scores.TryGetValue(m, out double sc) ? sc : 0;
                visible.Sort((a, b) =>
                {
                    int fa = a.ProbePassed == false ? 1 : 0, fb = b.ProbePassed == false ? 1 : 0;
                    if (fa != fb) return fa.CompareTo(fb);
                    int c = b.Score.CompareTo(a.Score);
                    return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
                });
                views[key] = visible;
                return visible;
            }
        }

        public ModelSuggestion Suggest(ModelKind kind, ModelTier tier)
        {
            bool free = RimlingMod.Settings != null && RimlingMod.Settings.allowFreeModels;
            string key = "s|" + kind + "|" + tier + "|" + free;
            lock (gate)
            {
                EnsureViews();
                if (views.TryGetValue(key, out var cached)) return (ModelSuggestion)cached;
                var s = snap;
                ModelSuggestion sug;
                try { sug = ModelRanker.Suggest(Visible(s, kind, free), kind, tier, s.Widened.Contains(kind)); }
                catch (Exception e)
                {
                    RLog.Exception("model suggestion", e);
                    sug = new ModelSuggestion { Kind = kind, Explanation = LlmText.Get("Rimling.Llm.Explain.None") };
                }
                views[key] = sug;
                return sug;
            }
        }

        public ModelInfo Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return snap.ById.TryGetValue(id.Trim(), out var m) ? m : null;
        }

        // Whether a model takes image input: true/false when the catalog knows the model, null when it does not.
        // Any thread (reads the published snapshot).
        public static bool? SupportsImages(string modelId)
        {
            var m = Instance?.Find(modelId);
            if (m == null) return null;
            if (m.SupportsImages) return true;
            // Loaded from an old cache that did not record image input yet: unknown rather than "no".
            return Instance.snap.NeedsRefresh ? (bool?)null : false;
        }

        // Reasoning effort to send for a model: the wanted one, else the nearest supported (lower first).
        // "none" is only used when explicitly wanted. Null = the catalog knows no efforts for this model.
        public static string PickEffort(string modelId, string wanted)
        {
            var inst = Instance;
            if (inst == null || string.IsNullOrEmpty(modelId)) return null;
            if (!inst.snap.Efforts.TryGetValue(modelId.Trim(), out var list) || list == null || list.Count == 0) return null;
            int w = Array.IndexOf(EffortOrder, (wanted ?? "medium").ToLowerInvariant());
            if (w < 0) w = 3;
            for (int d = 0; d < EffortOrder.Length; d++)
            {
                int lower = w - d, higher = w + d;
                if (lower >= 0 && (lower > 0 || w == 0) && list.Contains(EffortOrder[lower])) return EffortOrder[lower];
                if (d > 0 && higher < EffortOrder.Length && list.Contains(EffortOrder[higher])) return EffortOrder[higher];
            }
            return null;
        }

        public void Invalidate() { lock (gate) version++; }

        // MAIN THREAD, after the game language changed: re-translate unit labels, drop cached texts.
        // Under the lock, because a live test may be copying the published models at the same time.
        public void OnLanguageChanged()
        {
            lock (gate)
            {
                var s = snap;
                foreach (var m in s.ById.Values) if (m != null) m.CostUnitLabel = LlmText.UnitLabel(m.Kind);
                foreach (ModelKind k in new[] { ModelKind.Text, ModelKind.Tts, ModelKind.Stt })
                    foreach (var m in s.Of(k)) if (m != null) m.CostUnitLabel = LlmText.UnitLabel(m.Kind);
                version++;
            }
        }

        void EnsureViews()
        {
            if (viewsVersion == version) return;
            views.Clear();
            viewsVersion = version;
        }

        static List<ModelInfo> Visible(CatalogSnapshot s, ModelKind kind, bool allowFree)
        {
            var res = new List<ModelInfo>();
            foreach (var m in s.Of(kind)) if (allowFree || !m.IsFree) res.Add(m);
            return res;
        }

        int VisibleCount(ModelKind kind)
        {
            bool free = RimlingMod.Settings != null && RimlingMod.Settings.allowFreeModels;
            return CatalogParser.CountVisible(snap.Of(kind), free);
        }

        // ---------- cache ----------
        // MAIN THREAD at startup. Returns true when the cached list is older than 24 h (or missing).
        public bool LoadCache()
        {
            var s = RimlingMod.Settings;
            if (s == null) return true;
            try
            {
                var cached = CatalogCache.Deserialize(s.catalogCacheJson);
                if (cached != null && !cached.IsEmpty)
                {
                    snap = cached;
                    Invalidate();
                    RLog.Debug("model list loaded from cache (" + cached.Text.Count + "/" + cached.Tts.Count + "/" + cached.Stt.Count + ")");
                }
            }
            catch (Exception e) { RLog.Warn("model list cache unreadable, ignoring it: " + e.Message); }
            long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Math.Max(snap.LoadedAtUnix, s.catalogCachedAtUnix);
            return snap.IsEmpty || snap.NeedsRefresh || age > CatalogCache.TtlSeconds;
        }

        void SaveCache(CatalogSnapshot s)
        {
            RimlingMainThread.Enqueue(() =>
            {
                try
                {
                    var st = RimlingMod.Settings;
                    if (st == null) return;
                    var keep = new[] { st.orTextModel, st.orTextFallback, st.orSttModel, st.orSttFallback, st.orTtsModel, st.orTtsFallback };
                    for (int i = 0; i < keep.Length; i++) keep[i] = keep[i]?.Trim();
                    st.catalogCacheJson = CatalogCache.Serialize(s, keep);
                    st.catalogCachedAtUnix = s.LoadedAtUnix;
                    RimlingMod.SaveSettings();
                }
                catch (Exception e) { RLog.Exception("save model list cache", e); }
            });
        }

        // ---------- refresh ----------
        public void Refresh(bool probe, Action<bool> onDone)
        {
            var s = RimlingMod.Settings;
            lock (gate)
            {
                if (onDone != null) waiting.Add(onDone);
                if (loading) { if (probe) probeAgain = true; return; }
                loading = true;
                probeAgain = false;
            }
            progressText = LlmText.Get("Rimling.Llm.Status.Loading");
            var job = new RefreshJob
            {
                Probe = probe,
                Key = s?.openRouterKey?.Trim() ?? "",
                Zdr = s != null && s.privacyZdr,
                AllowFree = s != null && s.allowFreeModels,
                Tier = s?.modelTier ?? ModelTier.Balanced,
                German = IsGerman(s),
            };
            Task.Run(() => RefreshWorker(job));
        }

        sealed class RefreshJob { public bool Probe, Zdr, AllowFree, German; public string Key; public ModelTier Tier; }

        static bool IsGerman(RimlingSettings s)
        {
            string lang = "";
            try { lang = s?.EffectiveLanguageName() ?? ""; } catch { }
            return lang.IndexOf("german", StringComparison.OrdinalIgnoreCase) >= 0 || lang.IndexOf("deutsch", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void RefreshWorker(RefreshJob job)
        {
            bool ok = false, probed = false;
            CatalogSnapshot fresh = null;
            try
            {
                fresh = Fetch(job, out string error);
                lastError = error;   // on partial failure the old list of that kind is kept
                if (fresh == null) RLog.Warn("could not load the OpenRouter model list: " + RLog.Redact(error));
                else
                {
                    snap = fresh;
                    lock (gate) version++;
                    ok = true;
                }
            }
            catch (Exception e)
            {
                lastError = LlmText.Trunc(e.Message, 120);
                RLog.Exception("model list refresh", e);
            }
            // Probe if asked (also when a probe request arrived while loading). The decision to finish
            // and "loading = false" happen under one lock so no late request is lost.
            while (true)
            {
                List<Action<bool>> callbacks = null;
                bool doProbe = false;
                lock (gate)
                {
                    if (ok && !probed && (job.Probe || probeAgain)) { doProbe = true; probeAgain = false; }
                    else
                    {
                        loading = false;
                        probeAgain = false;
                        progressText = null;
                        version++;
                        callbacks = new List<Action<bool>>(waiting);
                        waiting.Clear();
                    }
                }
                if (doProbe)
                {
                    try
                    {
                        var tested = RunProbes(fresh, job);
                        if (tested != null) fresh = tested;   // the published copy with the test results
                    }
                    catch (Exception e) { RLog.Exception("model live test", e); }
                    probed = true;
                    continue;
                }
                if (ok) SaveCache(fresh);
                foreach (var cb in callbacks)
                {
                    var c = cb;
                    RimlingMainThread.Enqueue(() => { try { c(ok); } catch (Exception e) { RLog.Exception("model list callback", e); } });
                }
                return;
            }
        }

        CatalogSnapshot Fetch(RefreshJob job, out string error)
        {
            error = null;
            var headers = OpenRouterApi.Headers(job.Key);
            var old = snap;
            var fresh = new CatalogSnapshot { LoadedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            long now = fresh.LoadedAtUnix;
            int loaded = 0;
            var urls = new[] { OpenRouterApi.ModelsUrl, OpenRouterApi.ModelsUrl + "?output_modalities=speech", OpenRouterApi.ModelsUrl + "?output_modalities=transcription" };
            var kinds = new[] { ModelKind.Text, ModelKind.Tts, ModelKind.Stt };
            for (int i = 0; i < 3; i++)
            {
                var http = Http.Get(urls[i], headers, 45000);
                List<RawModel> raws = http.Ok ? CatalogParser.Parse(http.Body) : null;
                if (raws == null || raws.Count == 0)
                {
                    error = http.Error != null ? LlmText.Trunc(http.Error, 100) : LlmText.Get("Rimling.Llm.Err.Http", http.Status, LlmText.Trunc(http.Body, 80));
                    if (http.Status == 401) error = LlmText.Get("Rimling.Llm.Err.KeyRejected");
                    foreach (var m in old.Of(kinds[i])) { fresh.Of(kinds[i]).Add(m); if (!fresh.ById.ContainsKey(m.Id)) fresh.ById[m.Id] = m; }
                    if (old.NeedsRefresh) fresh.NeedsRefresh = true;   // kept models from an old cache: image input unknown
                    if (old.Widened.Contains(kinds[i])) fresh.Widened.Add(kinds[i]);
                    continue;
                }
                loaded++;
                foreach (var r in raws)
                {
                    if (!fresh.ById.ContainsKey(r.Id)) fresh.ById[r.Id] = CatalogParser.ToInfo(r, kinds[i]);
                    if (kinds[i] == ModelKind.Text && r.Efforts.Count > 0) fresh.Efforts[r.Id] = r.Efforts;
                }
                var list = CatalogParser.Candidates(raws, kinds[i], now, job.AllowFree, out bool widened);
                foreach (var m in list) { fresh.Of(kinds[i]).Add(m); fresh.ById[m.Id] = m; }
                if (widened) fresh.Widened.Add(kinds[i]);
            }
            if (loaded == 0) return null;
            // Keep efforts and extras we knew but that vanished from a failed partial fetch.
            foreach (var kv in old.Efforts) if (!fresh.Efforts.ContainsKey(kv.Key)) fresh.Efforts[kv.Key] = kv.Value;
            // Carry over live-test results.
            foreach (var m in fresh.ById.Values)
                if (old.ById.TryGetValue(m.Id, out var prev) && prev != m && prev.ProbePassed.HasValue && !m.ProbePassed.HasValue)
                {
                    m.ProbePassed = prev.ProbePassed;
                    m.ProbeLatencyMs = prev.ProbeLatencyMs;
                }
            RLog.Debug("model list: " + fresh.Text.Count + " thinking, " + fresh.Tts.Count + " speaking, " + fresh.Stt.Count + " listening candidates");
            return fresh;
        }

        // WORKER THREAD. Tests run on a private copy of the published list (the UI keeps reading the
        // published one untouched); the copy is published as a whole afterwards. Returns it, or null.
        CatalogSnapshot RunProbes(CatalogSnapshot published, RefreshJob job)
        {
            if (string.IsNullOrEmpty(job.Key)) { probeNote = LlmText.Get("Rimling.Llm.Status.ProbeNoKey"); return null; }
            CatalogSnapshot work;
            lock (gate) work = published.Clone();   // Models() writes scores under the same lock
            // An explicit live test gives earlier failures a new chance (they may have been temporary).
            foreach (var m in work.ById.Values) if (m != null && m.ProbePassed == false) m.ProbePassed = null;
            foreach (ModelKind k in new[] { ModelKind.Text, ModelKind.Tts, ModelKind.Stt })
                foreach (var m in work.Of(k)) if (m.ProbePassed == false) m.ProbePassed = null;
            var text = ModelRanker.ProbeSet(Visible(work, ModelKind.Text, job.AllowFree), ModelKind.Text, job.Tier, 5);
            var tts = ModelRanker.ProbeSet(Visible(work, ModelKind.Tts, job.AllowFree), ModelKind.Tts, job.Tier, 5);
            var stt = ModelRanker.ProbeSet(Visible(work, ModelKind.Stt, job.AllowFree), ModelKind.Stt, job.Tier, 5);
            var prober = new ModelProber(job.Key, job.Zdr, job.German);
            prober.Run(text, tts, stt, (i, n) => progressText = LlmText.Get("Rimling.Llm.Status.Testing", i, n));
            probeNote = prober.StoppedByCap
                ? LlmText.Get("Rimling.Llm.Status.ProbeCap")
                : LlmText.Get("Rimling.Llm.Status.ProbeDone", prober.Passed, prober.Tested, LlmText.Usd(prober.Spent));
            RLog.Msg("model test finished: " + prober.Passed + "/" + prober.Tested + " passed, cost $" +
                     prober.Spent.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture));
            lock (gate)
            {
                if (ReferenceEquals(snap, published))
                {
                    snap = work;
                    version++;
                    return work;
                }
            }
            RLog.Debug("model list was replaced during the live test; test results not applied");
            return null;
        }
    }
}
