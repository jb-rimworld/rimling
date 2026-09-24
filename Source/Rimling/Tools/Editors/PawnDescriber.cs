using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // Model-facing descriptions of the new game's starting colonists (compact and detailed).
    internal static class PawnDescriber
    {
        public static string Name(Pawn p)
        {
            if (p == null) return "?";
            try
            {
                if (p.Name is NameTriple nt) return nt.First + (string.IsNullOrEmpty(nt.Nick) || nt.Nick == nt.First || nt.Nick == nt.Last ? "" : " '" + nt.Nick + "'") + " " + nt.Last;
                return p.Name?.ToStringFull ?? p.LabelShort;
            }
            catch { return p.LabelShort; }
        }

        public static string Stage(Pawn p)
        {
            var st = p.DevelopmentalStage;
            return st.Baby() ? "baby" : st.Child() ? "child" : "adult";
        }

        public static string Xenotype(Pawn p)
        {
            if (!ModsConfig.BiotechActive || p.genes == null) return null;
            try { return p.genes.XenotypeLabel; } catch { return null; }
        }

        public static string SkillsLine(Pawn p)
        {
            if (p.skills?.skills == null) return "";
            var parts = new List<string>();
            foreach (var s in p.skills.skills)
            {
                if (s?.def == null) continue;
                if (s.TotallyDisabled) { parts.Add(s.def.defName + " -"); continue; }
                parts.Add(s.def.defName + " " + s.Level + (s.passion == Passion.Major ? " (major)" : s.passion == Passion.Minor ? " (minor)" : ""));
            }
            return string.Join("; ", parts);
        }

        public static List<string> Traits(Pawn p, bool ids)
        {
            var res = new List<string>();
            if (p.story?.traits?.allTraits == null) return res;
            foreach (var t in p.story.traits.allTraits)
            {
                if (t?.def == null) continue;
                string s = t.Label;
                if (ids) s += " [" + t.def.defName + (t.def.degreeDatas.Count > 1 ? ":" + t.Degree : "") + "]";
                if (t.sourceGene != null) s += " (from gene)";
                if (t.Suppressed) s += " (suppressed)";
                res.Add(s);
            }
            return res;
        }

        public static JsonValue Compact(Pawn p, int index, int startingCount)
        {
            var o = JsonValue.NewObject();
            try
            {
                o.Set("i", index).Set("name", Name(p)).Set("group", index < startingCount ? "starting" : "optional");
                o.Set("gender", p.gender.ToString().ToLowerInvariant()).Set("age", p.ageTracker.AgeBiologicalYears);
                var st = Stage(p); if (st != "adult") o.Set("stage", st);
                var x = Xenotype(p); if (x != null) o.Set("xenotype", x);
                o["traits"] = Kit.StrArr(Traits(p, false));
                o.Set("skills", SkillsLine(p));
                var bs = new List<string>();
                if (p.story?.Childhood != null) bs.Add(p.story.Childhood.TitleCapFor(p.gender));
                if (p.story?.Adulthood != null) bs.Add(p.story.Adulthood.TitleCapFor(p.gender));
                o.Set("backstory", Kit.Join(bs, " / "));
                var dis = p.GetDisabledWorkTypes(true);
                if (dis != null && dis.Count > 0) o.Set("incapable_of", Kit.Join(dis.Select(w => w.defName)));
            }
            catch (Exception e) { o.Set("error", e.Message); }
            return o;
        }

        public static JsonValue Detailed(Pawn p, int index, int startingCount)
        {
            var o = Compact(p, index, startingCount);
            try
            {
                if (p.Name is NameTriple nt) o["name_parts"] = JsonValue.NewObject().Set("first", nt.First ?? "").Set("nick", nt.Nick ?? "").Set("last", nt.Last ?? "");
                o.Set("age_chronological", p.ageTracker.AgeChronologicalYears);
                o["traits"] = Kit.StrArr(Traits(p, true));
                var bs = JsonValue.NewObject();
                if (p.story?.Childhood != null) bs.Set("childhood", p.story.Childhood.defName + " (" + p.story.Childhood.TitleFor(p.gender) + ")");
                if (p.story?.Adulthood != null) bs.Set("adulthood", p.story.Adulthood.defName + " (" + p.story.Adulthood.TitleFor(p.gender) + ")");
                o["backstory"] = bs;
                var hed = p.health?.hediffSet?.hediffs?.Where(h => h != null && h.Visible).Select(h => h.LabelCap).ToList();
                if (hed != null && hed.Count > 0) o["health"] = Kit.StrArr(hed);
                if (Find.GameInitData?.startingPossessions != null && Find.GameInitData.startingPossessions.TryGetValue(p, out var poss) && poss != null && poss.Count > 0)
                    o["possessions"] = Kit.StrArr(poss.Where(x => x.ThingDef != null).Select(x => x.Count + "x " + x.ThingDef.label));
                o["generation_rules"] = RequestInfo(index);
            }
            catch (Exception e) { o.Set("error", e.Message); }
            return o;
        }

        // Constraints stored in the pawn's generation request; they persist through "Randomize".
        static JsonValue RequestInfo(int index)
        {
            var o = JsonValue.NewObject();
            try
            {
                var req = StartingPawnUtility.GetGenerationRequest(index);
                if (req.FixedGender.HasValue) o.Set("fixed_gender", req.FixedGender.Value.ToString().ToLowerInvariant());
                if (req.FixedBiologicalAge.HasValue) o.Set("fixed_age", (int)req.FixedBiologicalAge.Value);
                o.Set("allowed_stages", req.AllowedDevelopmentalStages.ToString());
                if (ModsConfig.BiotechActive)
                {
                    string x = req.ForcedCustomXenotype != null ? req.ForcedCustomXenotype.name + " (custom)" : req.ForcedXenotype != null ? req.ForcedXenotype.defName : !req.AllowedXenotypes.NullOrEmpty() ? "any non-archite" : "any";
                    o.Set("xenotype_rule", x);
                }
            }
            catch { }
            return o;
        }
    }
}
