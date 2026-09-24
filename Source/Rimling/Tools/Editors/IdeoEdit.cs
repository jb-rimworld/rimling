using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // A parsed edit_ideo request. Parse resolves and checks everything that can be checked up front
    // (memes as a whole set, names, culture); precept changes are checked against the ideoligion as it is
    // after the meme change, exactly like the vanilla editor. Apply runs the same follow-up calls the
    // vanilla UI makes after each kind of edit (research §3.6). Callers snapshot and roll back on error.
    internal sealed class IdeoEdit
    {
        static readonly Regex ValidSymbol = new Regex("^[\\p{L}0-9 '\\-]*$");

        internal sealed class PreceptSet { public IssueDef Issue; public PreceptDef Precept; }   // Precept == null means remove

        public string Name, Adjective, MemberName;
        public List<MemeDef> NewMemes;          // null = memes unchanged
        public bool Reroll;
        public bool? Fluid;
        public CultureDef Culture;
        public List<string> DeityNames;
        public readonly List<PreceptSet> Precepts = new List<PreceptSet>();
        public readonly List<string> Warnings = new List<string>();

        static bool ValidName(string s, string what, out string error)
        {
            error = null;
            if (s.Length == 0 || s.Length > 40) { error = what + " must be 1-40 characters."; return false; }
            if (!ValidSymbol.IsMatch(s)) { error = what + " may only contain letters, digits, spaces, apostrophes and dashes."; return false; }
            return true;
        }

        // Same rule as Ideo.DeityCountRange, but for a meme list that is not applied yet.
        static bool DeityCountFits(int count, List<MemeDef> memes)
        {
            int min = 0, max = int.MaxValue;
            foreach (var m in memes)
            {
                if (m.deityCount.min >= 0) min = Math.Max(min, m.deityCount.min);
                if (m.deityCount.max >= 0) max = Math.Min(max, m.deityCount.max);
            }
            return count >= min && count <= max;
        }

        // For the preview: whether Apply will replace the deities with newly generated ones.
        public bool WillRegenerateDeities(Ideo ideo)
        {
            if (!(ideo.foundation is IdeoFoundation_Deity fd)) return false;
            if (Culture != null && Culture != ideo.culture) return true;
            if (NewMemes == null && !Reroll) return false;
            if (!ideo.PreceptsListForReading.Any()) return true;
            var memes = NewMemes ?? ideo.memes;
            if (Reroll) return memes.FirstOrDefault(m => m.category == MemeCategory.Structure) != ideo.StructureMeme;
            return !DeityCountFits(fd.DeitiesListForReading.Count, memes);
        }

        public static IdeoEdit Parse(JsonValue a, Ideo ideo, out string error)
        {
            error = null;
            var e = new IdeoEdit();
            if (a.Has("name")) { e.Name = a.GetString("name", "").Trim(); if (!ValidName(e.Name, "name", out error)) return null; }
            if (a.Has("adjective")) { e.Adjective = a.GetString("adjective", "").Trim(); if (!ValidName(e.Adjective, "adjective", out error)) return null; }
            if (a.Has("member_name")) { e.MemberName = a.GetString("member_name", "").Trim(); if (!ValidName(e.MemberName, "member_name", out error)) return null; }
            e.Reroll = a.GetBool("reroll_precepts");
            e.Fluid = Kit.OptBool(a, "fluid");

            // ---- memes as a complete new set ----
            var add = Kit.StrList(a, "memes_add"); var remove = Kit.StrList(a, "memes_remove"); var structQ = a.GetString("structure_meme");
            if (add.Count > 0 || remove.Count > 0 || !string.IsNullOrWhiteSpace(structQ))
            {
                var memes = ideo.memes.ToList();
                foreach (var q in remove)
                {
                    var m = IdeoOps.FindMeme(q, out error); if (m == null) return null;
                    if (!memes.Remove(m)) e.Warnings.Add(m.defName + " was not part of the ideoligion.");
                }
                var toAdd = new List<MemeDef>();
                foreach (var q in add) { var m = IdeoOps.FindMeme(q, out error); if (m == null) return null; toAdd.Add(m); }
                if (!string.IsNullOrWhiteSpace(structQ))
                {
                    var s = IdeoOps.FindMeme(structQ, out error); if (s == null) return null;
                    if (s.category != MemeCategory.Structure) { error = s.defName + " is not a structure meme."; return null; }
                    toAdd.Add(s);
                }
                foreach (var m in toAdd)
                {
                    if (m.category == MemeCategory.Structure) memes.RemoveAll(x => x.category == MemeCategory.Structure);   // the UI replaces the structure on click
                    if (!memes.Contains(m)) memes.Add(m);
                }
                bool fluid = e.Fluid ?? ideo.Fluid;
                error = IdeoOps.ValidateMemes(ideo, memes, ideo.memes, fluid, false);
                if (error != null) return null;
                if (!memes.SetsEqual(ideo.memes)) e.NewMemes = memes;
            }
            else if (e.Fluid == true && !ideo.Fluid)
            {
                error = IdeoOps.ValidateMemes(ideo, ideo.memes.ToList(), ideo.memes, true, false);
                if (error != null) { error = "Cannot make it fluid: " + error; return null; }
            }

            var cq = a.GetString("culture");
            if (!string.IsNullOrWhiteSpace(cq)) { e.Culture = Kit.FindDef<CultureDef>(cq, "culture", out error); if (e.Culture == null) return null; }

            var deities = Kit.StrList(a, "deity_names");
            if (deities.Count > 0)
            {
                if (!(ideo.foundation is IdeoFoundation_Deity)) { error = "This ideoligion has no deities."; return null; }
                foreach (var d in deities) if (d.Length > 40) { error = "Deity names are limited to 40 characters."; return null; }
                e.DeityNames = deities;
            }

            foreach (var item in Kit.Items(a, "precepts_set"))
            {
                if (!item.IsObject) { error = "precepts_set items must be objects {issue, precept}."; return null; }
                var ps = ParsePrecept(item.GetString("issue"), item.GetString("precept"), out error);
                if (ps == null) return null;
                e.Precepts.RemoveAll(x => x.Issue == ps.Issue);
                e.Precepts.Add(ps);
            }

            bool nothing = e.Name == null && e.Adjective == null && e.MemberName == null && e.NewMemes == null && e.Culture == null && e.DeityNames == null &&
                           e.Precepts.Count == 0 && (e.Fluid == null || e.Fluid == ideo.Fluid) && !e.Reroll;
            if (nothing) { error = "Nothing to change" + (e.Warnings.Count > 0 ? " (" + Kit.Join(e.Warnings, " ") + ")" : "") + ". Use name, adjective, member_name, memes_add, memes_remove, structure_meme, precepts_set, fluid, culture or deity_names."; return null; }
            return e;
        }

        static PreceptSet ParsePrecept(string issueQ, string preceptQ, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(preceptQ)) { error = "precepts_set needs 'precept' (or 'none' to remove it)."; return null; }
            IssueDef issue = null;
            if (!string.IsNullOrWhiteSpace(issueQ))
            {
                issue = Kit.FindDef<IssueDef>(issueQ, "issue", out error, i => DefDatabase<PreceptDef>.AllDefsListForReading.Any(p => p.issue == i && IdeoOps.IsPlainPrecept(p)));
                if (issue == null) { error += " (only simple issue precepts can be set; see list_precepts)"; return null; }
            }
            var n = Kit.Norm(preceptQ);
            if (n == "none" || n == "remove" || n == "nothing")
            {
                if (issue == null) { error = "To remove a precept, give its issue."; return null; }
                return new PreceptSet { Issue = issue };
            }
            var def = Kit.FindDef<PreceptDef>(preceptQ, "precept" + (issue != null ? " for " + issue.label : ""), out error,
                                             p => IdeoOps.IsPlainPrecept(p) && p.visible && (issue == null || p.issue == issue));
            if (def == null) return null;
            return new PreceptSet { Issue = def.issue, Precept = def };
        }

        // Performs the edit on ideo. Returns localized change lines; sets error and returns null when a
        // precept change is not allowed (caller rolls back).
        public List<string> Apply(Ideo ideo, out string error)
        {
            error = null;
            var changes = new List<string>();
            var fac = IdeoOps.RandomizationFaction(ideo);
            var deityFoundation = ideo.foundation as IdeoFoundation_Deity;
            bool deitiesRegenerated = false;

            if (Fluid.HasValue && Fluid.Value != ideo.Fluid)
            {
                ideo.Fluid = Fluid.Value;
                changes.Add(Kit.T(Fluid.Value ? "Rimling.Editors.Ideo.FluidOn" : "Rimling.Editors.Ideo.FluidOff"));
            }

            if (NewMemes != null || Reroll)
            {
                var parms = new IdeoGenerationParms(fac);
                var old = ideo.memes.ToList();
                var newMemes = NewMemes ?? old;
                bool structureChanged = old.FirstOrDefault(m => m.category == MemeCategory.Structure) != newMemes.FirstOrDefault(m => m.category == MemeCategory.Structure);
                bool hadPrecepts = ideo.PreceptsListForReading.Any();
                ideo.memes.Clear();
                ideo.memes.AddRange(newMemes);
                ideo.SortMemesInDisplayOrder();
                if (hadPrecepts && !Reroll)
                {
                    ideo.foundation.EnsurePreceptsCompatibleWithMemes(old, ideo.memes, parms);   // keeps compatible precepts (vanilla reform path)
                    ideo.RecachePrecepts();
                    // Vanilla keeps the deities here. We only re-generate them when their number no longer fits
                    // the new memes (e.g. animist -> theist needs at least one deity), so named deities survive.
                    if (deityFoundation != null && !DeityCountFits(deityFoundation.DeitiesListForReading.Count, ideo.memes))
                    {
                        deityFoundation.GenerateDeities();
                        ideo.RegenerateAllPreceptNames();
                        deitiesRegenerated = true;
                    }
                }
                else if (hadPrecepts)
                {
                    ideo.foundation.RandomizePrecepts(true, parms);                              // vanilla editor path: re-roll all
                    if (structureChanged && deityFoundation != null)                              // Dialog_ChooseMemes: only on structure change
                    {
                        deityFoundation.GenerateDeities();
                        deitiesRegenerated = true;
                    }
                }
                else
                {
                    ideo.foundation.RandomizeCulture(parms); ideo.foundation.RandomizePlace();
                    if (deityFoundation != null) { deityFoundation.GenerateDeities(); deitiesRegenerated = true; }
                    ideo.foundation.GenerateTextSymbols(); ideo.foundation.RandomizePrecepts(false, parms);
                    ideo.foundation.GenerateLeaderTitle(); ideo.foundation.RandomizeIcon();
                    ideo.foundation.InitPrecepts(parms); ideo.RecachePrecepts();
                }
                ideo.RegenerateDescription(force: true);
                ideo.foundation.RandomizeStyles();
                ideo.style.RecalculateAvailableStyleItems();
                if (NewMemes != null) changes.Add(Kit.T("Rimling.Editors.Ideo.Memes", Kit.Join(ideo.memes.Select(m => m.LabelCap.ToString()))));
                changes.Add(Kit.T(Reroll ? "Rimling.Editors.Ideo.PreceptsRerolled" : "Rimling.Editors.Ideo.PreceptsAdjusted"));
            }

            if (Culture != null && Culture != ideo.culture)
            {
                ideo.culture = Culture;
                ideo.foundation.RandomizeStyles();
                ideo.style.RecalculateAvailableStyleItems();
                if (deityFoundation != null) { deityFoundation.GenerateDeities(); deitiesRegenerated = true; }   // vanilla culture menu does this too
                ideo.RegenerateDescription(force: true);
                changes.Add(Kit.T("Rimling.Editors.Ideo.Culture", Culture.LabelCap.ToString()));
            }

            foreach (var ps in Precepts)
            {
                var existing = IdeoOps.IssuePrecept(ideo, ps.Issue);
                if (ps.Precept == null)
                {
                    if (existing == null) { Warnings.Add(ps.Issue.defName + " had no precept; nothing removed."); continue; }
                    if (!existing.def.canRemoveInUI || ps.Issue.HasDefaultPrecept) { error = "The " + ps.Issue.label + " precept cannot be removed, only replaced (see list_precepts issue=" + ps.Issue.defName + ")."; return null; }
                    var req = ideo.GetMemeThatRequiresPrecept(existing.def);
                    if (req != null) { error = "The " + ps.Issue.label + " precept is required by the " + req.label + " meme."; return null; }
                    ideo.RemovePrecept(existing);
                    ideo.anyPreceptEdited = true;
                    changes.Add(Kit.T("Rimling.Editors.Ideo.PreceptRemoved", ps.Issue.LabelCap.ToString()));
                    continue;
                }
                if (existing != null && existing.def == ps.Precept) continue;
                var ok = ideo.CanAddPreceptAllFactions(ps.Precept);
                if (!ok.Accepted) { error = ps.Precept.defName + " cannot be chosen" + (string.IsNullOrEmpty(ok.Reason) ? "" : ": " + Kit.StripTags(ok.Reason)) + "."; return null; }
                if (existing == null && ideo.HasMaxPreceptsForIssue(ps.Issue)) { error = "The " + ps.Issue.label + " issue already has its maximum number of precepts."; return null; }
                ideo.AddPrecept(PreceptMaker.MakePrecept(ps.Precept), init: true);
                if (existing != null) ideo.RemovePrecept(existing, replacing: true);
                ideo.anyPreceptEdited = true;
                changes.Add(Kit.T("Rimling.Editors.Ideo.Precept", ps.Issue.LabelCap.ToString(), ps.Precept.LabelCap.ToString()));
            }

            bool namesChanged = false;
            if (Name != null && Name != ideo.name) { ideo.name = Name; namesChanged = true; changes.Add(Kit.T("Rimling.Editors.Ideo.Name", Name)); }
            if (Adjective != null && Adjective != ideo.adjective) { ideo.adjective = Adjective; namesChanged = true; changes.Add(Kit.T("Rimling.Editors.Ideo.Adjective", Adjective)); }
            if (MemberName != null && MemberName != ideo.memberName) { ideo.memberName = MemberName; namesChanged = true; changes.Add(Kit.T("Rimling.Editors.Ideo.Member", MemberName)); }
            if (namesChanged) { ideo.MakeMemeberNamePluralDirty(); ideo.RegenerateAllPreceptNames(); }

            if (deitiesRegenerated && deityFoundation != null)
            {
                var gods = deityFoundation.DeitiesListForReading;
                changes.Add(gods.Count > 0
                    ? Kit.T("Rimling.Editors.Ideo.DeitiesNew", Kit.Join(gods.Select(d => d.name)))
                    : Kit.T("Rimling.Editors.Ideo.DeitiesNone"));
            }

            if (DeityNames != null && ideo.foundation is IdeoFoundation_Deity fd)
            {
                var list = fd.DeitiesListForReading;
                int n = Math.Min(list.Count, DeityNames.Count);
                for (int i = 0; i < n; i++) list[i].name = DeityNames[i];
                if (DeityNames.Count > list.Count) Warnings.Add("The ideoligion has only " + list.Count + " deities; extra names were ignored.");
                if (n > 0)
                {
                    ideo.RegenerateAllPreceptNames();
                    ideo.RegenerateDescription();
                    changes.Add(Kit.T("Rimling.Editors.Ideo.Deities", Kit.Join(list.Take(n).Select(d => d.name))));
                }
            }
            return changes;
        }
    }
}
