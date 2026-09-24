using System;
using System.Collections.Generic;
using System.Reflection;
using Rimling.Core;

namespace Rimling.Llm
{
    // One loaded state of the model catalog. Built on a worker, then published by reference swap.
    // Once published, the probe fields of its ModelInfo objects are never changed again: live tests
    // work on a private Clone() that is published as a whole when they are done.
    public sealed class CatalogSnapshot
    {
        public readonly List<ModelInfo> Text = new List<ModelInfo>();
        public readonly List<ModelInfo> Tts = new List<ModelInfo>();
        public readonly List<ModelInfo> Stt = new List<ModelInfo>();
        // Every known model (candidates, plus all parsed models after a live refresh) for Find().
        public readonly Dictionary<string, ModelInfo> ById = new Dictionary<string, ModelInfo>(StringComparer.Ordinal);
        // Supported reasoning efforts per text model id (from the catalog's "reasoning" block).
        public readonly Dictionary<string, List<string>> Efforts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        public readonly HashSet<ModelKind> Widened = new HashSet<ModelKind>();
        public long LoadedAtUnix;
        // Read from an older cache format that lacks some facts (e.g. image input): refresh in the background.
        public bool NeedsRefresh;

        public List<ModelInfo> Of(ModelKind kind)
        {
            switch (kind)
            {
                case ModelKind.Tts: return Tts;
                case ModelKind.Stt: return Stt;
                default: return Text;
            }
        }

        public bool IsEmpty => Text.Count == 0 && Tts.Count == 0 && Stt.Count == 0;

        // Every public/private instance field of ModelInfo, so the copy stays complete if the contract grows.
        static readonly FieldInfo[] InfoFields = typeof(ModelInfo).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // Deep copy with fresh ModelInfo objects (the same object stays one object across lists and ById).
        // Efforts lists are shared: they are never changed after parsing.
        public CatalogSnapshot Clone()
        {
            var copy = new CatalogSnapshot { LoadedAtUnix = LoadedAtUnix, NeedsRefresh = NeedsRefresh };
            var map = new Dictionary<ModelInfo, ModelInfo>(ReferenceComparer.Instance);
            foreach (ModelKind kind in new[] { ModelKind.Text, ModelKind.Tts, ModelKind.Stt })
                foreach (var m in Of(kind)) copy.Of(kind).Add(CopyOf(m, map));
            foreach (var kv in ById) copy.ById[kv.Key] = CopyOf(kv.Value, map);
            foreach (var kv in Efforts) copy.Efforts[kv.Key] = kv.Value;
            foreach (var k in Widened) copy.Widened.Add(k);
            return copy;
        }

        static ModelInfo CopyOf(ModelInfo m, Dictionary<ModelInfo, ModelInfo> map)
        {
            if (m == null) return null;
            if (map.TryGetValue(m, out var done)) return done;
            var c = new ModelInfo();
            foreach (var f in InfoFields) if (!f.IsInitOnly) f.SetValue(c, f.GetValue(m));
            c.Voices = m.Voices != null ? new List<string>(m.Voices) : new List<string>();
            map[m] = c;
            return c;
        }

        sealed class ReferenceComparer : IEqualityComparer<ModelInfo>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(ModelInfo a, ModelInfo b) => ReferenceEquals(a, b);
            public int GetHashCode(ModelInfo m) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m);
        }
    }
}
