using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Tools.Editors
{
    // A parsed edit_starting_pawn request. Gender, xenotype and age across a life stage need a regenerated
    // colonist (vanilla has no in-place path for them, research §5.3); everything else is edited in place
    // with the follow-up calls the game needs. In-place checks run before any change when no regeneration
    // is needed, so a rejected request changes nothing.
    internal sealed class StartingPawnEdit
    {
        public int Index;
        public string First, Nick, Last;
        public float? Age;
        public Gender? Gender;
        public XenotypeChoice Xeno;
        public BackstoryDef Childhood, Adulthood;
        public readonly List<TraitPick> TraitsAdd = new List<TraitPick>();
        public readonly List<TraitPick> TraitsRemove = new List<TraitPick>();
        public readonly Dictionary<SkillDef, int> Skills = new Dictionary<SkillDef, int>();
        public readonly Dictionary<SkillDef, Passion> Passions = new Dictionary<SkillDef, Passion>();
        public readonly List<string> Warnings = new List<string>();
        public DevelopmentalStage TargetStage;
        public bool StageChange;
        const int MaxTraits = 6;

        public bool NeedsRegen => Gender.HasValue || Xeno != null || StageChange;

        public static StartingPawnEdit Parse(JsonValue a, out string error)
        {
            error = null;
            if (!StartingPawnOps.CheckPawnStage(out error)) return null;
            var e = new StartingPawnEdit();
            if (!StartingPawnOps.TryIndex(a, "index", out e.Index, out error)) return null;
            var pawn = PreGame.Pawns[e.Index];
            e.TargetStage = pawn.DevelopmentalStage;

            var nm = a["name"];
            if (nm != null && !nm.IsNull)
            {
                if (nm.IsString) { var parts = nm.Str.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); if (parts.Length >= 1) e.First = parts[0]; if (parts.Length >= 2) e.Last = parts[parts.Length - 1]; }
                else { e.First = nm.GetString("first")?.Trim(); e.Nick = nm.GetString("nick")?.Trim(); e.Last = nm.GetString("last")?.Trim(); }
                if (!CheckNamePart(e.First, 12, "first", out error) || !CheckNamePart(e.Nick, 16, "nick", out error) || !CheckNamePart(e.Last, 12, "last", out error)) return null;
            }

            var gq = a.GetString("gender");
            if (!string.IsNullOrWhiteSpace(gq))
            {
                var g = Kit.Norm(gq);
                Gender want = g == "male" || g == "m" || g == "man" ? Verse.Gender.Male : g == "female" || g == "f" || g == "woman" ? Verse.Gender.Female : Verse.Gender.None;
                if (want == Verse.Gender.None) { error = "gender must be male or female."; return null; }
                if (want != pawn.gender) e.Gender = want;
            }

            var xq = a.GetString("xenotype");
            if (!string.IsNullOrWhiteSpace(xq)) { e.Xeno = XenotypeTools.Resolve(xq, out error); if (e.Xeno == null) return null; }

            if (Kit.TryFloat(a, "age", out var age))
            {
                if (age < 0f || age > 120f) { error = "age must be 0-120 years."; return null; }
                e.Age = age;
                e.TargetStage = StartingPawnOps.StageAtAge(pawn, age);
                e.StageChange = e.TargetStage != pawn.DevelopmentalStage;
                if (e.StageChange)
                {
                    if (!ModsConfig.BiotechActive && !e.TargetStage.Adult()) { error = "Child and baby colonists need the Biotech DLC."; return null; }
                    if (!e.TargetStage.Adult() && !global::ScenarioUtility.AllowsChildSelection(Find.Scenario)) { error = "This scenario does not allow child or baby colonists."; return null; }
#if RW16
                    var allowed = Find.GameInitData.allowedDevelopmentalStages;
                    if (e.Index < PreGame.StartingCount && (allowed & e.TargetStage) == 0) e.Warnings.Add("The scenario only allows " + allowed + " starting colonists; move this one to the optional group or pick another age.");
#endif
                }
            }

            var cq = a.GetString("backstory_child");
            if (!string.IsNullOrWhiteSpace(cq)) { e.Childhood = Lookup.Backstory(cq, BackstorySlot.Childhood, out error); if (e.Childhood == null) return null; }
            var aq = a.GetString("backstory_adult");
            if (!string.IsNullOrWhiteSpace(aq)) { e.Adulthood = Lookup.Backstory(aq, BackstorySlot.Adulthood, out error); if (e.Adulthood == null) return null; }
            bool adult = e.TargetStage.Adult();
            if (e.Adulthood != null && !adult) { error = "Children and babies have no adulthood backstory."; return null; }
            if (e.Childhood != null && adult && e.Childhood.IsPlayerColonyChildBackstory) { error = e.Childhood.defName + " is meant for child colonists; pick a regular childhood."; return null; }
            if (e.Childhood != null && !adult && !e.Childhood.IsPlayerColonyChildBackstory) { error = e.Childhood.defName + " is not a child-colonist backstory; children need one of the 'Child' backstories."; return null; }

            foreach (var t in Kit.Items(a, "traits_add")) { if (!Lookup.Trait(t, out var pick, out error)) return null; if (!e.TraitsAdd.Any(x => x.Def == pick.Def)) e.TraitsAdd.Add(pick); }
            foreach (var t in Kit.Items(a, "traits_remove"))
            {
                // Removal matches the trait def whatever its degree ("NaturalMood" removes optimist or pessimist).
                var tq = t.IsObject ? t.GetString("trait") : t.AsString();
                var nq = Kit.Norm(tq);
                var def = nq.Length == 0 || t.IsObject && t.Has("degree") ? null
                        : DefDatabase<TraitDef>.AllDefsListForReading.FirstOrDefault(d => Kit.Norm(d.defName) == nq || Kit.Norm(d.label) == nq);
                if (def != null) { e.TraitsRemove.Add(new TraitPick { Def = def, AnyDegree = true }); continue; }
                if (!Lookup.Trait(t, out var pick, out error)) return null;
                e.TraitsRemove.Add(pick);
            }
            for (int i = 0; i < e.TraitsAdd.Count; i++)
                for (int j = i + 1; j < e.TraitsAdd.Count; j++)
                    if (e.TraitsAdd[i].Def.ConflictsWith(e.TraitsAdd[j].Def)) { error = e.TraitsAdd[i].Label + " and " + e.TraitsAdd[j].Label + " conflict."; return null; }

            var sk = a["skills"];
            if (sk != null && sk.IsObject)
                foreach (var key in sk.Keys)
                {
                    var sd = Lookup.Skill(key, out error); if (sd == null) return null;
                    int lvl = sk[key].AsInt(-1);
                    if (lvl < 0 || lvl > 20) { error = "Skill levels must be 0-20 (" + key + ")."; return null; }
                    e.Skills[sd] = lvl;
                }
            var ps = a["passions"];
            if (ps != null && ps.IsObject)
                foreach (var key in ps.Keys)
                {
                    var sd = Lookup.Skill(key, out error); if (sd == null) return null;
                    if (!Lookup.Passion(ps[key], out var pa, out error)) return null;
                    e.Passions[sd] = pa;
                }

            if (e.Empty) { error = "Nothing to change. Use name, age, gender, xenotype, traits_add, traits_remove, skills, passions, backstory_child or backstory_adult."; return null; }
            return e;
        }

        bool Empty => First == null && Nick == null && Last == null && Age == null && Gender == null && Xeno == null && Childhood == null && Adulthood == null &&
                      TraitsAdd.Count == 0 && TraitsRemove.Count == 0 && Skills.Count == 0 && Passions.Count == 0;

        static bool CheckNamePart(string s, int max, string what, out string error)
        {
            error = null;
            if (s == null) return true;
            if (s.Length > max) { error = "The " + what + " name is limited to " + max + " characters."; return false; }
            if (!CharacterCardUtility.ValidNameRegex.IsMatch(s)) { error = "The " + what + " name may only contain letters, digits, spaces, apostrophes, dashes and dots."; return false; }
            return true;
        }

        // ---------- in-place checks (shared by validation and apply) ----------
        BackstoryDef FinalChild(Pawn p) => Childhood ?? p.story?.Childhood;
        BackstoryDef FinalAdult(Pawn p) => Adulthood ?? p.story?.Adulthood;

        string TraitAddProblem(Pawn p, TraitPick t, List<TraitDef> removing)
        {
            var traits = p.story?.traits;
            if (traits == null) return "has no traits";
            var same = traits.GetTrait(t.Def);
            if (same != null && same.Degree == t.Degree && !removing.Contains(t.Def)) return "already has " + t.Label;
            if (same != null && same.sourceGene != null) return same.Label + " comes from a gene";
            foreach (var other in traits.allTraits)
                if (!removing.Contains(other.def) && other.def != t.Def && t.Def.ConflictsWith(other.def)) return t.Label + " conflicts with " + other.Label;
            var cb = FinalChild(p); var ab = FinalAdult(p);
            if ((cb != null && cb.DisallowsTrait(t.Def, t.Degree)) || (ab != null && ab.DisallowsTrait(t.Def, t.Degree))) return "the backstory does not allow " + t.Label;
            int count = traits.allTraits.Count(x => !removing.Contains(x.def) && !TraitsAdd.Any(a => a.Def == x.def)) + TraitsAdd.Count;
            if (count > MaxTraits) return "at most " + MaxTraits + " traits";
            return null;
        }

        public List<string> CheckInPlace(Pawn p)
        {
            var probs = new List<string>();
            var removing = TraitsRemove.Select(x => x.Def).ToList();
            foreach (var r in TraitsRemove)
            {
                var tr = r.AnyDegree ? p.story?.traits?.GetTrait(r.Def) : p.story?.traits?.GetTrait(r.Def, r.Degree);
                if (tr != null && tr.sourceGene != null) probs.Add(tr.Label + " comes from a gene; change the xenotype instead.");
            }
            foreach (var t in TraitsAdd) { var why = TraitAddProblem(p, t, removing); if (why != null) probs.Add("Cannot add " + t.Label + ": " + why + "."); }
            if (First != null || Last != null || Nick != null)
            {
                var nt = p.Name as NameTriple;
                if (string.IsNullOrEmpty(First ?? nt?.First) || string.IsNullOrEmpty(Last ?? nt?.Last)) probs.Add("A colonist needs both a first and a last name.");
            }
            return probs;
        }

        // Applies in-place edits to p; invalid parts are skipped with a warning (they were pre-checked when p was not regenerated).
        public List<string> ApplyInPlace(Pawn p)
        {
            var changes = new List<string>();
            string who = PawnDescriber.Name(p);
            var oldChild = p.story.Childhood; var oldAdult = p.story.Adulthood;
            bool childChanged = false, adultChanged = false;
            if (Childhood != null && p.story.Childhood != Childhood) { p.story.Childhood = Childhood; childChanged = true; changes.Add(Kit.T("Rimling.Editors.Pawn.Childhood", who, Childhood.TitleCapFor(p.gender))); }
            if (Adulthood != null && p.DevelopmentalStage.Adult() && p.story.Adulthood != Adulthood) { p.story.Adulthood = Adulthood; adultChanged = true; changes.Add(Kit.T("Rimling.Editors.Pawn.Adulthood", who, Adulthood.TitleCapFor(p.gender))); }
            if (childChanged || adultChanged)
            {
                p.Notify_DisabledWorkTypesChanged();
                p.skills?.DirtyAptitudes();
                // Like a colonist generated with these backstories: their skill gains, disallowed traits and body type.
                ApplyBackstorySkills(p, oldChild, oldAdult, who, changes);
                RemoveTraitsDisallowedBy(p, childChanged ? p.story.Childhood : null, adultChanged ? p.story.Adulthood : null, who, changes);
                if (adultChanged) ApplyBackstoryBodyType(p, who, changes);
            }

            var removing = TraitsRemove.Select(x => x.Def).ToList();
            foreach (var r in TraitsRemove)
            {
                var tr = r.AnyDegree ? p.story.traits.GetTrait(r.Def) : p.story.traits.GetTrait(r.Def, r.Degree);
                if (tr == null) { Warnings.Add(who + " did not have " + r.Label + "."); continue; }
                if (tr.sourceGene != null) { Warnings.Add(tr.Label + " comes from a gene and was kept."); continue; }
                string lbl = tr.LabelCap;
                p.story.traits.RemoveTrait(tr, true);
                changes.Add(Kit.T("Rimling.Editors.Pawn.TraitRemoved", who, lbl));
            }
            foreach (var t in TraitsAdd)
            {
                var why = TraitAddProblem(p, t, removing);
                if (why != null) { Warnings.Add("Skipped " + t.Label + ": " + why + "."); continue; }
                var old = p.story.traits.GetTrait(t.Def);   // another degree of the same trait (pessimist -> optimist) is replaced
                if (old != null) { string ol = old.LabelCap; p.story.traits.RemoveTrait(old, true); changes.Add(Kit.T("Rimling.Editors.Pawn.TraitRemoved", who, ol)); }
                p.story.traits.GainTrait(new Trait(t.Def, t.Degree));
                changes.Add(Kit.T("Rimling.Editors.Pawn.TraitAdded", who, p.story.traits.GetTrait(t.Def)?.LabelCap ?? t.Label));
            }
            if (childChanged) AddForcedTraits(p, p.story.Childhood, who, changes);
            if (adultChanged) AddForcedTraits(p, p.story.Adulthood, who, changes);
            if (TraitsAdd.Count > 0 || TraitsRemove.Count > 0) Warnings.Add("Skill levels were not recalculated for trait changes; set skills explicitly if wanted.");

            foreach (var kv in Skills)
            {
                var rec = p.skills?.GetSkill(kv.Key);
                if (rec == null || rec.TotallyDisabled) { Warnings.Add(who + " is incapable of " + kv.Key.skillLabel + "; level not set."); continue; }
                if (rec.Level == kv.Value) continue;
                rec.Level = kv.Value; rec.xpSinceLastLevel = 0f;
                changes.Add(Kit.T("Rimling.Editors.Pawn.Skill", who, kv.Key.LabelCap.ToString(), kv.Value));
            }
            foreach (var kv in Passions)
            {
                var rec = p.skills?.GetSkill(kv.Key);
                if (rec == null || rec.TotallyDisabled) { Warnings.Add(who + " is incapable of " + kv.Key.skillLabel + "; passion not set."); continue; }
                if (rec.passion == kv.Value) continue;
                if (kv.Value != Passion.None && p.story.traits.allTraits.Any(t => t.def.ConflictsWithPassion(kv.Key))) Warnings.Add("A trait of " + who + " normally prevents a passion for " + kv.Key.skillLabel + ".");
                rec.passion = kv.Value;
                changes.Add(Kit.T("Rimling.Editors.Pawn.Passion", who, kv.Key.LabelCap.ToString(), Kit.T("Rimling.Editors.Passion." + kv.Value)));
            }

            if (First != null || Nick != null || Last != null)
            {
                var nt = p.Name as NameTriple;
                string f = First ?? nt?.First, l = Last ?? nt?.Last;
                string n = Nick ?? (First != null && (nt == null || nt.Nick == nt.First) ? f : nt?.Nick) ?? f;
                if (!string.IsNullOrEmpty(f) && !string.IsNullOrEmpty(l))
                {
                    p.Name = new NameTriple(f, string.IsNullOrEmpty(n) ? f : n, l);
                    changes.Add(Kit.T("Rimling.Editors.Pawn.Name", PawnDescriber.Name(p)));
                }
                else Warnings.Add("Name not changed: a first and a last name are needed.");
            }

            if (Age.HasValue && !StageChange)
            {
                long bio = (long)(Age.Value * 3600000f);
                if (Math.Abs(p.ageTracker.AgeBiologicalTicks - bio) >= 60000)
                {
                    p.ageTracker.AgeBiologicalTicks = bio;
                    if (p.ageTracker.AgeChronologicalTicks < bio) p.ageTracker.AgeChronologicalTicks = bio;
                    changes.Add(Kit.T("Rimling.Editors.Pawn.Age", PawnDescriber.Name(p), Mathf.FloorToInt(Age.Value)));
                }
            }
            PreGame.RefreshPawn(p);
            return changes;
        }

        static int Gain(BackstoryDef b, SkillDef sk)
        {
            int n = 0;
#if RW15_OR_NEWER
            if (b?.skillGains != null) foreach (var g in b.skillGains) if (g != null && g.skill == sk) n += g.amount;
#else
            if (b?.skillGains != null && b.skillGains.TryGetValue(sk, out int gain)) n += gain;   // a dictionary in 1.4
#endif
            return n;
        }

        // Moves skill levels by the difference between the old and the new backstories' skill gains (vanilla adds
        // them when a colonist is generated). Skills set explicitly in this request are left to that setting.
        void ApplyBackstorySkills(Pawn p, BackstoryDef oldChild, BackstoryDef oldAdult, string who, List<string> changes)
        {
            if (p.skills?.skills == null) return;
            var moved = new List<string>();
            foreach (var rec in p.skills.skills)
            {
                if (rec?.def == null || Skills.ContainsKey(rec.def)) continue;
                int delta = Gain(p.story.Childhood, rec.def) + Gain(p.story.Adulthood, rec.def) - Gain(oldChild, rec.def) - Gain(oldAdult, rec.def);
                if (delta == 0) continue;
                int before = rec.levelInt;
                rec.Level = before + delta;   // clamps to 0-20
                if (rec.levelInt == before) continue;
                rec.xpSinceLastLevel = 0f;
                if (!rec.TotallyDisabled) moved.Add(rec.def.LabelCap.ToString() + " " + rec.Level);
            }
            if (moved.Count > 0) changes.Add(Kit.T("Rimling.Editors.Pawn.SkillsFromBackstory", who, Kit.Join(moved)));
        }

        // Traits the new backstory does not allow (vanilla never generates them together) are removed; traits from
        // genes stay (with a note for the model).
        void RemoveTraitsDisallowedBy(Pawn p, BackstoryDef newChild, BackstoryDef newAdult, string who, List<string> changes)
        {
            var traits = p.story?.traits;
            if (traits == null || (newChild == null && newAdult == null)) return;
            foreach (var t in traits.allTraits.ToList())
            {
                bool disallowed = (newChild != null && newChild.DisallowsTrait(t.def, t.Degree)) || (newAdult != null && newAdult.DisallowsTrait(t.def, t.Degree));
                if (!disallowed || TraitsRemove.Any(r => r.Def == t.def)) continue;   // requested removals are handled below
                if (t.sourceGene != null) { Warnings.Add(t.Label + " comes from a gene and was kept, although the new backstory normally rules it out."); continue; }
                string lbl = t.LabelCap;
                traits.RemoveTrait(t, true);
                changes.Add(Kit.T("Rimling.Editors.Pawn.TraitRemoved", who, lbl));
                Warnings.Add(lbl + " was removed because the new backstory does not allow it.");
            }
        }

        // The traits a backstory always gives (vanilla adds them at generation), unless the request removes them
        // or they would conflict or exceed the trait limit.
        void AddForcedTraits(Pawn p, BackstoryDef b, string who, List<string> changes)
        {
            var traits = p.story?.traits;
            if (traits == null || b?.forcedTraits == null) return;
            foreach (var ft in b.forcedTraits)
            {
                if (ft?.def == null || traits.HasTrait(ft.def)) continue;
                string lbl = ft.def.degreeDatas?.FirstOrDefault(d => d.degree == ft.degree)?.label ?? ft.def.label ?? ft.def.defName;
                if (TraitsRemove.Any(r => r.Def == ft.def)) { Warnings.Add("The new backstory normally gives " + lbl + ", but it was left out as requested."); continue; }
                var clash = traits.allTraits.FirstOrDefault(o => o.def != ft.def && ft.def.ConflictsWith(o.def));
                if (clash != null) { Warnings.Add("The new backstory normally gives " + lbl + ", but it conflicts with " + clash.Label + "."); continue; }
                if (traits.allTraits.Count >= MaxTraits) { Warnings.Add("The new backstory normally gives " + lbl + ", but the colonist already has " + MaxTraits + " traits."); continue; }
                traits.GainTrait(new Trait(ft.def, ft.degree));
                changes.Add(Kit.T("Rimling.Editors.Pawn.TraitAdded", who, traits.GetTrait(ft.def)?.LabelCap ?? lbl));
            }
        }

        // Adults take their body type from the adulthood backstory unless a gene sets it (PawnGenerator.GetBodyTypeFor).
        void ApplyBackstoryBodyType(Pawn p, string who, List<string> changes)
        {
            if (p.story == null || !p.DevelopmentalStage.Adult()) return;
            if (ModsConfig.BiotechActive && p.genes != null && p.genes.GenesListForReading.Any(g => g.def.bodyType.HasValue)) return;
            var bt = p.story.Adulthood?.BodyTypeFor(p.gender);
            if (bt == null || bt == p.story.bodyType) return;
            p.story.bodyType = bt;
            changes.Add(Kit.T("Rimling.Editors.Pawn.BodyFromBackstory", who));
            Warnings.Add("Body type set to " + bt.defName + " to match the new adulthood.");
        }

        // Request changes for regeneration (gender, xenotype, age across a life stage).
        public PawnGenerationRequest ChangeRequest(PawnGenerationRequest req)
        {
            if (Gender.HasValue) req.FixedGender = Gender.Value;
            if (Xeno != null) req = Xeno.ApplyTo(req);
            if (StageChange && Age.HasValue)
            {
                req.AllowedDevelopmentalStages = TargetStage;
                req.AllowDowned = TargetStage.Baby();
                req.ExcludeBiologicalAgeRange = null;
                req.BiologicalAgeRange = null;
                req.FixedBiologicalAge = Age.Value;
                if (req.FixedChronologicalAge.HasValue && req.FixedChronologicalAge.Value < Age.Value) req.FixedChronologicalAge = null;
            }
            return req;
        }
    }

    // Everything edit_starting_pawn changes in place, for undo.
    internal sealed class PawnSnapshot
    {
        Pawn pawn;
        Name name;
        long bio, birth;
        BackstoryDef child, adult;
        BodyTypeDef body;
        readonly List<KeyValuePair<TraitDef, int>> traits = new List<KeyValuePair<TraitDef, int>>();
        readonly List<KeyValuePair<SkillRecord, Vector3>> skills = new List<KeyValuePair<SkillRecord, Vector3>>();

        public Pawn Pawn => pawn;

        public static PawnSnapshot Take(Pawn p)
        {
            var s = new PawnSnapshot { pawn = p, name = p.Name, bio = p.ageTracker.AgeBiologicalTicks, birth = p.ageTracker.BirthAbsTicks, child = p.story?.Childhood, adult = p.story?.Adulthood, body = p.story?.bodyType };
            if (p.story?.traits != null) foreach (var t in p.story.traits.allTraits) if (t.sourceGene == null) s.traits.Add(new KeyValuePair<TraitDef, int>(t.def, t.Degree));
            if (p.skills?.skills != null) foreach (var r in p.skills.skills) s.skills.Add(new KeyValuePair<SkillRecord, Vector3>(r, new Vector3(r.levelInt, (int)r.passion, r.xpSinceLastLevel)));
            return s;
        }

        public void Restore()
        {
            var p = pawn;
            p.Name = name;
            p.ageTracker.AgeBiologicalTicks = bio;
            p.ageTracker.BirthAbsTicks = birth;
            if (p.story != null)
            {
                if (p.story.Childhood != child) p.story.Childhood = child;
                if (p.story.Adulthood != adult) p.story.Adulthood = adult;
                if (body != null) p.story.bodyType = body;
                var ts = p.story.traits;
                foreach (var t in ts.allTraits.ToList())
                    if (t.sourceGene == null && !traits.Any(kv => kv.Key == t.def && kv.Value == t.Degree)) ts.RemoveTrait(t, true);
                foreach (var kv in traits)
                    if (!ts.HasTrait(kv.Key, kv.Value)) ts.GainTrait(new Trait(kv.Key, kv.Value));
            }
            p.Notify_DisabledWorkTypesChanged();
            foreach (var kv in skills)
            {
                kv.Key.Level = (int)kv.Value.x;
                kv.Key.passion = (Passion)(int)kv.Value.y;
                kv.Key.xpSinceLastLevel = kv.Value.z;
            }
            p.skills?.DirtyAptitudes();
            PreGame.RefreshPawn(p);
        }
    }
}
