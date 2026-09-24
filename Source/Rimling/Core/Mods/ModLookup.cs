using System;
using System.Collections.Generic;
using System.Linq;

namespace Rimling.Core.Mods
{
    // Finds a running mod by packageId, name, workshop id or alias from the notes.
    internal static class ModLookup
    {
        public static ModInfo Find(string query, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(query)) { error = "Missing mod (packageId, name or workshop id; see list_mods)."; return null; }
            List<ModInfo> all;
            try { all = ModCatalog.All; } catch (Exception e) { error = "The mod list is not available: " + e.Message; return null; }
            string q = query.Trim();
            string nq = ModKnowledgeStore.NormalizeId(q);
            foreach (var m in all)
                if (ModKnowledgeStore.NormalizeId(m.PackageId) == nq || ModKnowledgeStore.NormalizeId(m.PackageIdPlayerFacing) == nq) return m;
            var hit = FuzzyFind(all, q, out error);
            if (hit == null) error = (error ?? "Unknown mod '" + q + "'.") + " Use list_mods (filter=...) to see the running mods.";
            return hit;
        }


        // Same matching as the editor tools' Kit.Find (exact, case-insensitive, normalized, substring, suggestions),
        // kept here so Core does not depend on a tool module.
        static ModInfo FuzzyFind(List<ModInfo> list, string q, out string error)
        {
            error = null;
            string nq = Norm(q);
            foreach (var x in list) foreach (var n in Names(x)) if (n != null && n == q) return x;
            foreach (var x in list) foreach (var n in Names(x)) if (n != null && string.Equals(n, q, StringComparison.OrdinalIgnoreCase)) return x;
            if (nq.Length == 0) { error = "Unknown mod '" + q + "'."; return null; }
            var norm = list.Where(x => Names(x).Any(n => Norm(n) == nq)).Distinct().ToList();
            if (norm.Count == 1) return norm[0];
            var sub = list.Where(x => Names(x).Any(n => { var nn = Norm(n); return nn.Length > 0 && (nn.Contains(nq) || (nq.Length >= 5 && nq.Contains(nn) && nn.Length >= 4)); })).Distinct().ToList();
            if (norm.Count == 0 && sub.Count == 1) return sub[0];
            var cands = (norm.Count > 1 ? norm : sub).Take(8).Select(Display).ToList();
            if (cands.Count > 0) { error = "'" + q + "' is ambiguous or unknown as mod. Candidates: " + string.Join(", ", cands) + "."; return null; }
            var near = list.Where(x => Names(x).Any(n => { var nn = Norm(n); return nn.Length >= 3 && nq.Length >= 3 && nn.Substring(0, 3) == nq.Substring(0, 3); }))
                           .Take(8).Select(Display).ToList();
            error = "Unknown mod '" + q + "'." + (near.Count > 0 ? " Similar: " + string.Join(", ", near) + "." : "");
            return null;
        }

        static string Norm(string s) => s == null ? "" : new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        static IEnumerable<string> Names(ModInfo m)
        {
            yield return m.Name;
            yield return m.PackageId;
            yield return m.PackageIdPlayerFacing;
            if (m.WorkshopId != null) yield return m.WorkshopId;
            if (m.Knowledge != null)
            {
                if (m.Knowledge.Name != null) yield return m.Knowledge.Name;
                foreach (var a in m.Knowledge.Aliases) yield return a;
            }
        }

        public static string Display(ModInfo m) => m.Name + " [" + m.PackageIdPlayerFacing + "]";

        public static bool IsRimling(ModInfo m)
        {
            if (m == null) return false;
            try
            {
                if (RimlingMod.Content != null && m.Pack == RimlingMod.Content) return true;
                var asms = m.Pack?.assemblies?.loadedAssemblies;
                if (asms != null && asms.Contains(typeof(ModLookup).Assembly)) return true;
            }
            catch { }
            return ModKnowledgeStore.NormalizeId(m.PackageId) == "juliusberger00.rimling";
        }
    }
}
