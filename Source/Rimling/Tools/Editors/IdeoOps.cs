using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // Reading and validating ideoligions (research §3). Main thread only.
    internal static class IdeoOps
    {
        public static bool Available(out string error)
        {
            error = null;
            if (!ModsConfig.IdeologyActive) { error = "The Ideology DLC is not active, so there are no ideoligions to edit."; return false; }
            return true;
        }

        // The ideoligion the player is currently shaping (or playing with, in game).
        public static Ideo Locate(out string where, out Page_ConfigureIdeo page)
        {
            where = null; page = null;
            try
            {
                var stage = PreGame.Stage(out var top);
                if (stage == SetupStage.IdeoEditor)
                {
                    page = top as Page_ConfigureIdeo;
                    where = "ideoligion_editor";
                    return page?.ideo;
                }
                if (stage == SetupStage.Playing)
                {
                    where = "in_game";
                    return Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;
                }
                if (!PreGame.HasWorld || !PreGame.InConfiguration(stage)) return null;
                var id = Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;
                where = stage == SetupStage.IdeoPreset ? "ideoligion_page_candidate" : "player_ideoligion";
                return id;
            }
            catch { return null; }
        }

#if RW15_OR_NEWER
        public static bool IsClassic(Ideo ideo) => ideo != null && (ideo.classicMode || ideo.memes.NullOrEmpty());
#else
        public static bool IsClassic(Ideo ideo) => ideo != null && ((Find.IdeoManager?.classicMode ?? false) || ideo.memes.NullOrEmpty());   // game-wide in 1.4
#endif

        public static FactionDef RandomizationFaction(Ideo ideo)
        {
            try { return IdeoUIUtility.FactionForRandomization(ideo); }
            catch { return Faction.OfPlayerSilentFail?.def ?? EditorAccess.FactionOf(Find.Scenario); }
        }

        public static bool IsPlainPrecept(PreceptDef d) => d != null && d.preceptClass == typeof(Precept) && d.issue != null;

        public static Precept IssuePrecept(Ideo ideo, IssueDef issue) =>
            ideo.PreceptsListForReading.FirstOrDefault(p => p.def.issue == issue && p.GetType() == typeof(Precept));

        // ---------- describing ----------
        public static JsonValue Summary(Ideo ideo, bool full)
        {
            var o = JsonValue.NewObject();
            o.Set("name", ideo.name ?? "").Set("adjective", ideo.adjective ?? "").Set("member_name", ideo.memberName ?? "");
            o.Set("culture", ideo.culture != null ? ideo.culture.defName + " (" + ideo.culture.label + ")" : "none");
            o.Set("fluid", ideo.Fluid);
            if (IsClassic(ideo)) o.Set("classic", true);
            var structure = ideo.StructureMeme;
            if (structure != null) o.Set("structure", structure.defName + " (" + structure.label + ")");
            o["memes"] = Kit.StrArr(ideo.memes.Where(m => m.category == MemeCategory.Normal).Select(m => m.defName + " (" + m.label + ", impact " + m.impact + ")"));
            if (ideo.foundation is IdeoFoundation_Deity fd && !fd.DeitiesListForReading.NullOrEmpty())
                o["deities"] = Kit.StrArr(fd.DeitiesListForReading.Select(d => d.name + " (" + d.type + ", " + d.gender.ToString().ToLowerInvariant() + ")"));

            var issues = JsonValue.NewObject();
            var roles = new List<string>(); var rituals = new List<string>(); var other = new List<string>();
            foreach (var p in ideo.PreceptsListForReading)
            {
                if (p?.def == null || (!p.def.visible && !full)) continue;
                if (p.GetType() == typeof(Precept))
                {
                    string key = full ? p.def.issue.defName : p.def.issue.label;
                    string val = full ? p.def.defName + " (" + p.def.label + ", " + p.def.impact.ToString().ToLowerInvariant() + ")" : p.def.label;
                    var ex = issues[key];
                    issues.Set(key, ex != null && ex.IsString ? ex.Str + "; " + val : val);
                }
                else if (p is Precept_Role) roles.Add(p.LabelCap + (full ? " [" + p.def.defName + "]" : ""));
                else if (p is Precept_Ritual) rituals.Add(p.LabelCap + (full ? " [" + p.def.defName + "]" : ""));
                else other.Add(p.LabelCap + " (" + p.def.label + ")");
            }
            o["precepts"] = issues;
            if (roles.Count > 0) o["roles"] = Kit.StrArr(roles);
            if (rituals.Count > 0) o["rituals"] = Kit.StrArr(rituals);
            if (other.Count > 0) o["other_precepts"] = Kit.StrArr(other);
            if (!ideo.thingStyleCategories.NullOrEmpty()) o["styles"] = Kit.StrArr(ideo.thingStyleCategories.Where(x => x?.category != null).Select(x => x.category.label));
            if (full)
            {
                o.Set("leader_title", ideo.leaderTitleMale ?? "");
                o.Set("description", Kit.OneLine(ideo.description, 600));
            }
            var problems = Problems(ideo);
            if (problems.Count > 0) o["problems"] = Kit.StrArr(problems);
            return o;
        }

        // What the vanilla ideoligion page would block or warn about.
        public static List<string> Problems(Ideo ideo)
        {
            var res = new List<string>();
            try
            {
                if (ideo.name.NullOrEmpty()) res.Add("The ideoligion has no name.");
                var pair = ideo.FirstIncompatiblePreceptPair();
                if (pair.First != null) res.Add("Incompatible precepts: " + pair.First.TipLabel + " / " + pair.Second.TipLabel + ".");
                var rit = ideo.FirstRitualMissingTarget();
                if (rit != null) res.Add("Ritual " + rit.Item1.LabelCap + " is missing a target: " + Kit.Join(rit.Item2) + ".");
                var b = ideo.FirstConsumableBuildingMissingRitual();
                if (b != null) res.Add("Building " + b.LabelCap + " needs a ritual that uses it.");
                var w = ideo.FirstPreceptWithWarning();
                if (w != null) { w.GetPlayerWarning(out var shortText, out _); res.Add("Warning: " + shortText); }
            }
            catch (Exception e) { res.Add("check failed: " + e.Message); }
            return res;
        }

        public static string IncompatibleKey(Ideo ideo)
        {
            try { var pair = ideo.FirstIncompatiblePreceptPair(); return pair.First == null ? null : pair.First.def.defName + "/" + pair.Second.def.defName; }
            catch { return null; }
        }

        // ---------- meme rules (Dialog_ChooseMemes, research §3.5) ----------
        // Factions other than the player that also follow this ideoligion constrain which memes it may have.
        static IEnumerable<Faction> SharingFactions(Ideo ideo)
        {
            if (ideo == null || Find.World == null) yield break;
            foreach (var f in Find.FactionManager.AllFactions)
                if (!f.def.hidden && !f.def.isPlayer && f.ideos != null && (f.ideos.IsPrimary(ideo) || f.ideos.IsMinor(ideo))) yield return f;
        }

        public static string MemeBlockedReason(Ideo ideo, MemeDef meme)
        {
#if RW15_OR_NEWER
            if (meme.hiddenInChooseMemes) return "not selectable";
#endif
            if (Find.World == null)
            {
                var fac = EditorAccess.FactionOf(Find.Scenario);
                if (fac != null && !IdeoUtility.IsMemeAllowedFor(meme, fac)) return "not allowed for " + fac.label;
                return null;
            }
            foreach (var f in SharingFactions(ideo)) if (!IdeoUtility.IsMemeAllowedFor(meme, f.def)) return "not allowed for " + f.Name;
            return null;
        }

        static string RemoveBlockedReason(Ideo ideo, MemeDef meme)
        {
            if (Find.World == null)
            {
                var fac = EditorAccess.FactionOf(Find.Scenario);
                if (fac?.requiredMemes != null && fac.requiredMemes.Contains(meme)) return "required by the player faction";
                return null;
            }
            foreach (var f in SharingFactions(ideo)) if (f.def.requiredMemes != null && f.def.requiredMemes.Contains(meme)) return "required by " + f.Name;
            return null;
        }

        // Checks a complete meme set. oldMemes = current memes (null for a new ideoligion); allowNoStructure for generation.
        public static string ValidateMemes(Ideo ideo, List<MemeDef> memes, List<MemeDef> oldMemes, bool fluid, bool allowNoStructure)
        {
            int structures = memes.Count(m => m.category == MemeCategory.Structure);
            if (structures > 1) return "Only one structure meme is allowed (got " + Kit.Join(memes.Where(m => m.category == MemeCategory.Structure).Select(m => m.defName)) + ").";
            if (structures == 0 && !allowNoStructure) return "A structure meme is required (see list_memes category=structure).";
            var normal = memes.Where(m => m.category == MemeCategory.Normal).ToList();
            var range = fluid ? IdeoFoundation.MemeCountRangeFluidAbsolute : IdeoFoundation.MemeCountRangeAbsolute;
            if (normal.Count < range.min || normal.Count > range.max)
                return (fluid ? "A new fluid ideoligion has exactly " + range.max + " normal meme" : "An ideoligion needs " + range.min + "-" + range.max + " normal memes") + " (got " + normal.Count + ").";
            if (fluid) { var big = normal.FirstOrDefault(m => !IdeoUtility.IsMemeAllowedForInitialFluidIdeo(m)); if (big != null) return big.defName + " has impact " + big.impact + "; a new fluid ideoligion can only start with impact 1-2 memes."; }
            for (int i = 0; i < memes.Count; i++)
                for (int j = i + 1; j < memes.Count; j++)
                    if (memes[i].exclusionTags.Any(t => memes[j].exclusionTags.Contains(t))) return memes[i].defName + " and " + memes[j].defName + " are incompatible.";
            foreach (var m in memes)
            {
                if (oldMemes != null && oldMemes.Contains(m)) continue;
                var why = MemeBlockedReason(ideo, m);
                if (why != null) return m.defName + " cannot be chosen: " + why + ".";
            }
            if (oldMemes != null)
                foreach (var m in oldMemes.Where(x => !memes.Contains(x)))
                {
                    var why = RemoveBlockedReason(ideo, m);
                    if (why != null) return m.defName + " cannot be removed: " + why + ".";
                }
            return null;
        }

        public static MemeDef FindMeme(string q, out string error) =>
#if RW15_OR_NEWER
            Kit.FindDef<MemeDef>(q, "meme", out error, m => !m.hiddenInChooseMemes);
#else
            Kit.FindDef<MemeDef>(q, "meme", out error, m => true);
#endif

        // ---------- snapshot for undo / rollback (vanilla Dialog_ReformIdeo pattern: CopyTo there and back) ----------
        internal sealed class Snapshot
        {
            Ideo target, bak;
            List<string> usedSymbols;

            public static Snapshot Take(Ideo ideo)
            {
                var s = new Snapshot { target = ideo, usedSymbols = ideo.usedSymbols.ToList() };
                s.bak = IdeoGenerator.MakeIdeo(ideo.foundation.def);
                ideo.CopyTo(s.bak);
                return s;
            }

            public void Restore()
            {
                bak.CopyTo(target);
                target.usedSymbols.Clear();
                target.usedSymbols.AddRange(usedSymbols);   // Ideo.CopyTo loses usedSymbols (vanilla bug)
                target.RecachePrecepts();
                target.SetIcon(target.iconDef, target.colorDef);
                target.MakeMemeberNamePluralDirty();
                try { target.style.RecalculateAvailableStyleItems(); } catch { }
            }

            public Ideo Target => target;
        }
    }
}
