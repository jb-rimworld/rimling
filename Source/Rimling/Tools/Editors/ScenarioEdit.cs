using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Tools.Editors
{
    // A parsed and pre-validated edit_scenario request. Parse resolves every def up front (so nothing is
    // changed when an argument is wrong); Apply performs the edit on a given scenario object, which is
    // either the real one or a throw-away copy used for previews.
    internal sealed class ScenarioEdit
    {
        internal sealed class ItemSpec { public ThingDef Thing, Stuff; public bool StuffGiven; public QualityCategory? Quality; public int Count; }
        internal sealed class AnimalSpec { public PawnKindDef Kind; public int Count; }
        internal sealed class PartSpec { public string What; public Func<ScenPart> Make; }

        public string Name, Summary, Description;
        public int? PawnCount, PawnChoice;
        public FactionDef Faction;
        public readonly List<int> Remove = new List<int>();
        public readonly List<ItemSpec> Items = new List<ItemSpec>();
        public readonly List<AnimalSpec> Animals = new List<AnimalSpec>();
        public readonly List<ResearchProjectDef> Research = new List<ResearchProjectDef>();
        public readonly List<PartSpec> Add = new List<PartSpec>();
        public readonly List<string> Warnings = new List<string>();

        public bool Empty => Name == null && Summary == null && Description == null && PawnCount == null && Faction == null &&
                             Remove.Count == 0 && Items.Count == 0 && Animals.Count == 0 && Research.Count == 0 && Add.Count == 0;

        public const string SupportedTypes = "starting_item, starting_animal, starting_research, scatter_near_start, scatter_anywhere, forced_trait, forced_hediff, stat_factor, disable_incident, create_incident, part (any other addable ScenPartDef by defName, randomized like the vanilla Add part button)";

        static ScenPartDef PartDef(string defName, ref string error)
        {
            var d = DefDatabase<ScenPartDef>.GetNamedSilentFail(defName);
            if (d == null && error == null) error = "Scenario part type " + defName + " is missing in this game.";
            return d;
        }

        public static ScenarioEdit Parse(JsonValue a, ScenarioTarget t, out string error)
        {
            error = null;
            var e = new ScenarioEdit();
            var s = t.Scen;
            var parts = ScenarioOps.Parts(s);

            if (a.Has("name")) { e.Name = a.GetString("name", "").Trim(); if (e.Name.Length < 1 || e.Name.Length > Scenario.NameMaxLength) { error = "name must be 1-" + Scenario.NameMaxLength + " characters."; return null; } }
            if (a.Has("summary")) { e.Summary = a.GetString("summary", "").Trim(); if (e.Summary.Length > Scenario.SummaryMaxLength) { error = "summary is limited to " + Scenario.SummaryMaxLength + " characters."; return null; } }
            if (a.Has("description")) { e.Description = a.GetString("description", "").Trim(); if (e.Description.Length > Scenario.DescriptionMaxLength) { error = "description is limited to " + Scenario.DescriptionMaxLength + " characters."; return null; } }

            if (Kit.TryInt(a, "set_starting_pawn_count", out var pc))
            {
                if (PreGame.HasPawns && t.Source == "game_setup") { error = "The colonists were already generated, so the set_starting_pawn_count parameter of edit_scenario no longer works; call the separate set_starting_pawn_count tool instead."; return null; }
                if (!parts.Any(p => p != null && p.GetType() == typeof(ScenPart_ConfigPage_ConfigureStartingPawns))) { error = "This scenario defines its starting people by kind or xenotype, so the colonist count cannot be set here."; return null; }
                if (pc < 1 || pc > 10) { error = "set_starting_pawn_count must be 1-10."; return null; }
                e.PawnCount = pc;
                if (Kit.TryInt(a, "pawn_choice_count", out var ch)) { if (ch < pc || ch > 10) { error = "pawn_choice_count must be between the colonist count and 10."; return null; } e.PawnChoice = ch; }
            }

            var facQ = a.GetString("player_faction");
            if (!string.IsNullOrWhiteSpace(facQ))
            {
                bool early = t.Source != "game_setup" || !PreGame.HasWorld;
                if (!early) { error = "The world was already generated with the current player faction; go back to the scenario to change it."; return null; }
                e.Faction = Kit.FindDef<FactionDef>(facQ, "player faction", out error, f => f.isPlayer);
                if (e.Faction == null) return null;
            }

            foreach (var iv in Kit.Items(a, "remove_parts"))
            {
                int idx = iv.AsInt(-1);
                if (idx < 0 || idx >= parts.Count || parts[idx]?.def == null) { error = "remove_parts: no part with index " + iv.AsString() + " (see get_scenario)."; return null; }
                if (!parts[idx].def.PlayerAddRemovable) { error = "remove_parts: part " + idx + " (" + parts[idx].def.label + ") is fixed and cannot be removed."; return null; }
                if (!e.Remove.Contains(idx)) e.Remove.Add(idx);
            }

            foreach (var it in Kit.Items(a, "starting_items")) if (!e.ParseItem(it, true, out error)) return null;
            foreach (var an in Kit.Items(a, "starting_animals")) if (!e.ParseAnimal(an, out error)) return null;
            foreach (var r in Kit.StrList(a, "starting_research")) if (!e.ParseResearch(r, s, out error)) return null;
            foreach (var p in Kit.Items(a, "add_parts")) if (!e.ParsePart(p, s, out error)) return null;

            if (e.Empty) { error = "Nothing to change. Supported: name, summary, description, set_starting_pawn_count, player_faction, remove_parts, starting_items, starting_animals, starting_research, add_parts (" + SupportedTypes + ")."; return null; }
            return e;
        }

        bool ParseItem(JsonValue it, bool setSemantics, out string error)
        {
            error = null;
            var q = it.IsObject ? (it.GetString("def") ?? it.GetString("thing") ?? it.GetString("item")) : it.AsString();
            var thing = Kit.FindDef<ThingDef>(q, "starting item", out error, Lookup.IsStartingThing);
            if (thing == null) return false;
            int count = it.IsObject && Kit.TryInt(it, "count", out var c) ? c : 1;
            if (count < 0 || count > 100000) { error = "count for " + thing.defName + " must be 0-100000 (0 removes it)."; return false; }
            if (!setSemantics && count == 0) { error = "count must be at least 1."; return false; }
            var spec = new ItemSpec { Thing = thing, Count = count };
            string stuffQ = it.IsObject ? it.GetString("stuff") ?? it.GetString("material") : null;
            if (thing.MadeFromStuff)
            {
                spec.StuffGiven = !string.IsNullOrWhiteSpace(stuffQ);
                spec.Stuff = Lookup.Stuff(thing, stuffQ, out error);
                if (spec.Stuff == null) { error = error ?? (thing.defName + " needs a material."); return false; }
            }
            else if (!string.IsNullOrWhiteSpace(stuffQ)) Warnings.Add(thing.defName + " is not made from a material; 'stuff' ignored.");
            string qual = it.IsObject ? it.GetString("quality") : null;
            if (!string.IsNullOrWhiteSpace(qual))
            {
                if (!thing.HasComp(typeof(CompQuality))) Warnings.Add(thing.defName + " has no quality; 'quality' ignored.");
                else if (Lookup.Quality(qual, out var qc)) spec.Quality = qc;
                else { error = "Unknown quality '" + qual + "' (awful, poor, normal, good, excellent, masterwork, legendary)."; return false; }
            }
            Items.Add(spec);
            return true;
        }

        bool ParseAnimal(JsonValue an, out string error)
        {
            error = null;
            var q = an.IsObject ? (an.GetString("kind") ?? an.GetString("def") ?? an.GetString("animal")) : an.AsString();
            int count = an.IsObject && Kit.TryInt(an, "count", out var c) ? c : 1;
            if (count < 0 || count > 100) { error = "animal count must be 0-100 (0 removes it)."; return false; }
            PawnKindDef kind = null;
            string nq = Kit.Norm(q);
            if (nq != "randompet" && nq != "random" && nq != "pet")
            {
                kind = Kit.FindDef<PawnKindDef>(q, "animal", out error, k => k.race?.race != null && k.race.race.Animal);
                if (kind == null) return false;
            }
            Animals.Add(new AnimalSpec { Kind = kind, Count = count });
            return true;
        }

        bool ParseResearch(string q, Scenario s, out string error)
        {
            var proj = Kit.FindDef<ResearchProjectDef>(q, "research project", out error);
            if (proj == null) return false;
            var fac = EditorAccess.FactionOf(s);
            if (fac?.startingResearchTags != null && proj.tags != null && proj.tags.Any(tg => fac.startingResearchTags.Contains(tg)))
            {
                error = proj.defName + " is already known by the " + fac.label + " faction at the start.";
                return false;
            }
            if (!Research.Contains(proj)) Research.Add(proj);
            return true;
        }

        bool ParsePart(JsonValue p, Scenario s, out string error)
        {
            error = null;
            if (!p.IsObject) { error = "add_parts items must be objects with a 'type'. Supported: " + SupportedTypes + "."; return false; }
            string type = Kit.Norm(p.GetString("type"));
            switch (type)
            {
                case "startingitem": case "startwith": case "item": return ParseItem(p, true, out error);
                case "startinganimal": case "animal": return ParseAnimal(p, out error);
                case "startingresearch": case "research": return ParseResearch(p.GetString("project") ?? p.GetString("def"), s, out error);
                case "scatternearstart": case "scatteranywhere":
                    {
                        var def = PartDef(type == "scatternearstart" ? "ScatterThingsNearPlayerStart" : "ScatterThingsAnywhere", ref error);
                        if (def == null) return false;
                        int before = Items.Count;
                        if (!ParseItem(p, false, out error)) return false;
                        var spec = Items[before]; Items.RemoveAt(before);
                        Add.Add(new PartSpec { What = type, Make = () => MakeThingPart(def, spec) });
                        return true;
                    }
                case "forcedtrait": case "trait":
                    {
                        var def = PartDef("ForcedTrait", ref error);
                        if (def == null || !Lookup.Trait(p, out var pick, out error)) return false;
                        if (!Modifier(p, out var chance, out var ctx, out error)) return false;
                        Add.Add(new PartSpec
                        {
                            What = "forced_trait",
                            Make = () =>
                            {
                                var part = (ScenPart_ForcedTrait)ScenarioMaker.MakeScenPart(def);
                                EditorAccess.ForcedTrait(part) = pick.Def; EditorAccess.ForcedTraitDegree(part) = pick.Degree;
                                SetModifier(part, chance, ctx);
                                return part;
                            }
                        });
                        return true;
                    }
                case "forcedhediff": case "hediff": case "healthcondition":
                    {
                        var def = PartDef("ForcedHediff", ref error);
                        if (def == null) return false;
                        var hd = Kit.FindDef<HediffDef>(p.GetString("hediff") ?? p.GetString("def"), "health condition", out error, h => h.scenarioCanAdd);
                        if (hd == null || !Modifier(p, out var chance, out var ctx, out error)) return false;
                        float maxSev = hd.lethalSeverity > 0f ? hd.lethalSeverity * 0.99f : 1f;
                        float min = maxSev * 0.3f, max = maxSev * 0.6f;
                        var sv = p["severity"];
                        if (sv != null && sv.IsArray && sv.Count >= 2) { min = (float)sv[0].AsDouble(min); max = (float)sv[1].AsDouble(max); }
                        else if (sv != null && sv.IsArray && sv.Count == 1) { min = max = (float)sv[0].AsDouble(min); }
                        else if (sv != null && !sv.IsNull && !sv.IsArray) { min = max = (float)sv.AsDouble(min); }
                        min = Mathf.Clamp(min, 0f, maxSev); max = Mathf.Clamp(max, min, maxSev);
                        Add.Add(new PartSpec
                        {
                            What = "forced_hediff",
                            Make = () =>
                            {
                                var part = (ScenPart_ForcedHediff)ScenarioMaker.MakeScenPart(def);
                                EditorAccess.ForcedHediff(part) = hd; EditorAccess.ForcedHediffSeverity(part) = new FloatRange(min, max);
                                SetModifier(part, chance, ctx);
                                return part;
                            }
                        });
                        return true;
                    }
                case "statfactor": case "stat": case "statmultiplier":
                    {
                        var def = PartDef("StatFactor", ref error);
                        if (def == null) return false;
                        var stat = Kit.FindDef<StatDef>(p.GetString("stat") ?? p.GetString("def"), "stat", out error, st => !st.forInformationOnly && st.CanShowWithLoadedMods());
                        if (stat == null) return false;
                        if (!Kit.TryFloat(p, "factor", out var f) || f < 0f || f > 100f) { error = "stat_factor needs factor 0-100 (1 = unchanged, 2 = double)."; return false; }
                        Add.Add(new PartSpec
                        {
                            What = "stat_factor",
                            Make = () => { var part = (ScenPart_StatFactor)ScenarioMaker.MakeScenPart(def); EditorAccess.FactorStat(part) = stat; EditorAccess.FactorValue(part) = f; return part; }
                        });
                        return true;
                    }
                case "disableincident": case "createincident":
                    {
                        bool create = type == "createincident";
                        if (create && !EditorAccess.CreateIncidentReady) { error = "create_incident is unavailable in this game version."; return false; }
                        var def = PartDef(create ? "CreateIncident" : "DisableIncident", ref error);
                        if (def == null) return false;
                        var inc = Kit.FindDef<IncidentDef>(p.GetString("incident") ?? p.GetString("def"), "incident", out error);
                        if (inc == null) return false;
                        float minD = 30f, maxD = 0f; bool repeat = false;
                        if (create)
                        {
                            if (Kit.TryFloat(p, "min_days", out var mn)) minD = Mathf.Clamp(mn, 0f, 1000f);
                            if (Kit.TryFloat(p, "max_days", out var mx)) maxD = Mathf.Clamp(mx, 0f, 1000f);
                            repeat = p.GetBool("repeat");
                        }
                        Add.Add(new PartSpec
                        {
                            What = create ? "create_incident" : "disable_incident",
                            Make = () =>
                            {
                                var part = ScenarioMaker.MakeScenPart(def);
                                EditorAccess.Incident((ScenPart_IncidentBase)part) = inc;
                                if (create)
                                {
                                    EditorAccess.CiInterval.SetValue(part, minD); EditorAccess.CiMin.SetValue(part, minD);
                                    EditorAccess.CiMax.SetValue(part, maxD > minD ? maxD : 0f); EditorAccess.CiRepeat.SetValue(part, repeat);
                                }
                                return part;
                            }
                        });
                        return true;
                    }
                case "part": case "generic": case "other":
                    {
                        var def = Kit.FindDef<ScenPartDef>(p.GetString("def") ?? p.GetString("part"), "scenario part type", out error, d => d.PlayerAddRemovable);
                        if (def == null) return false;
                        Warnings.Add("'" + def.label + "' was added with random settings like the vanilla Add part button; check get_scenario.");
                        Add.Add(new PartSpec { What = def.defName, Make = () => { var part = ScenarioMaker.MakeScenPart(def); part.Randomize(); return part; } });
                        return true;
                    }
            }
            error = "Unknown part type '" + p.GetString("type") + "'. Supported: " + SupportedTypes + ".";
            return false;
        }

        static bool Modifier(JsonValue p, out float chance, out PawnGenerationContext ctx, out string error)
        {
            error = null; chance = 1f;
            if (Kit.TryFloat(p, "chance", out var ch)) { if (ch > 1f) ch /= 100f; if (ch <= 0f || ch > 1f) { error = "chance must be between 0 and 1 (or 1-100%)."; ctx = default; return false; } chance = ch; }
            string who = p.GetString("applies_to") ?? p.GetString("context");
            if (!Lookup.Context(who, out ctx)) { error = "applies_to must be starting_colonists, all or non_player."; return false; }
            return true;
        }

        static void SetModifier(ScenPart_PawnModifier part, float chance, PawnGenerationContext ctx)
        {
            EditorAccess.ModChance(part) = chance; EditorAccess.ModContext(part) = ctx;
            if (EditorAccess.ModHideOffMap != null) EditorAccess.ModHideOffMap(part) = false;
        }

        static ScenPart MakeThingPart(ScenPartDef def, ItemSpec spec)
        {
            var part = (ScenPart_ThingCount)ScenarioMaker.MakeScenPart(def);
            EditorAccess.TcThing(part) = spec.Thing;
            EditorAccess.TcStuff(part) = spec.Thing.MadeFromStuff ? spec.Stuff : null;
            EditorAccess.TcCount(part) = Math.Max(1, spec.Count);
            EditorAccess.TcQuality(part) = spec.Quality;
            return part;
        }

        // Applies the edit to s and returns localized change lines. Throws only on unexpected game errors.
        public List<string> Apply(Scenario s)
        {
            var parts = ScenarioOps.Parts(s);
            var changes = new List<string>();
            string err = null;

            var removeParts = Remove.Where(i => i >= 0 && i < parts.Count).Select(i => parts[i]).ToList();
            foreach (var p in removeParts) { changes.Add(Kit.T("Rimling.Editors.Scen.Removed", ScenarioOps.PartLine(p))); parts.Remove(p); }

            var thingDef = Items.Count > 0 ? PartDef("StartingThing_Defined", ref err) : null;
            foreach (var it in Items)
            {
                var existing = parts.OfType<ScenPart_StartingThing_Defined>().FirstOrDefault(p =>
                    EditorAccess.TcThing(p) == it.Thing && (!it.StuffGiven || EditorAccess.TcStuff(p) == it.Stuff) && (!it.Quality.HasValue || EditorAccess.TcQuality(p) == it.Quality));
                if (existing != null)
                {
                    if (it.Count == 0) { changes.Add(Kit.T("Rimling.Editors.Scen.Removed", ScenarioOps.PartLine(existing))); parts.Remove(existing); }
                    else if (EditorAccess.TcCount(existing) != it.Count) { EditorAccess.TcCount(existing) = it.Count; changes.Add(Kit.T("Rimling.Editors.Scen.Changed", ScenarioOps.PartLine(existing))); }
                }
                else if (it.Count > 0 && thingDef != null)
                {
                    var part = MakeThingPart(thingDef, it);
                    parts.Add(part); changes.Add(Kit.T("Rimling.Editors.Scen.Added", ScenarioOps.PartLine(part)));
                }
                else if (it.Count == 0) Warnings.Add(it.Thing.defName + " was not a starting item; nothing to remove.");
            }

            var animalDef = Animals.Count > 0 ? PartDef("StartingAnimal", ref err) : null;
            foreach (var an in Animals)
            {
                var existing = parts.OfType<ScenPart_StartingAnimal>().FirstOrDefault(p => EditorAccess.AnimalKind(p) == an.Kind);
                if (existing != null)
                {
                    if (an.Count == 0) { changes.Add(Kit.T("Rimling.Editors.Scen.Removed", ScenarioOps.PartLine(existing))); parts.Remove(existing); }
                    else if (EditorAccess.AnimalCount(existing) != an.Count) { EditorAccess.AnimalCount(existing) = an.Count; changes.Add(Kit.T("Rimling.Editors.Scen.Changed", ScenarioOps.PartLine(existing))); }
                }
                else if (an.Count > 0 && animalDef != null)
                {
                    var part = (ScenPart_StartingAnimal)ScenarioMaker.MakeScenPart(animalDef);
                    EditorAccess.AnimalKind(part) = an.Kind; EditorAccess.AnimalCount(part) = an.Count;
                    parts.Add(part); changes.Add(Kit.T("Rimling.Editors.Scen.Added", ScenarioOps.PartLine(part)));
                }
            }

            var researchDef = Research.Count > 0 ? PartDef("StartingResearch", ref err) : null;
            foreach (var r in Research)
            {
                if (researchDef == null || parts.OfType<ScenPart_StartingResearch>().Any(p => EditorAccess.ResearchProject(p) == r)) continue;
                var part = (ScenPart_StartingResearch)ScenarioMaker.MakeScenPart(researchDef);
                EditorAccess.ResearchProject(part) = r;
                parts.Add(part); changes.Add(Kit.T("Rimling.Editors.Scen.Added", ScenarioOps.PartLine(part)));
            }

            foreach (var spec in Add)
            {
                var part = spec.Make();
                parts.Add(part); changes.Add(Kit.T("Rimling.Editors.Scen.Added", ScenarioOps.PartLine(part)));
            }

            if (Name != null && Name != s.name) { s.name = Name; changes.Add(Kit.T("Rimling.Editors.Scen.Name", Name)); }
            if (Summary != null && Summary != s.summary) { s.summary = Summary; changes.Add(Kit.T("Rimling.Editors.Scen.Summary")); }
            if (Description != null && Description != s.description) { s.description = Description; changes.Add(Kit.T("Rimling.Editors.Scen.Description")); }

            if (PawnCount.HasValue)
            {
                var cp = parts.FirstOrDefault(p => p != null && p.GetType() == typeof(ScenPart_ConfigPage_ConfigureStartingPawns)) as ScenPart_ConfigPage_ConfigureStartingPawns;
                if (cp != null)
                {
                    cp.pawnCount = PawnCount.Value;
                    cp.pawnChoiceCount = Math.Max(PawnChoice ?? cp.pawnChoiceCount, cp.pawnCount);
                    changes.Add(Kit.T("Rimling.Editors.Scen.PawnCount", cp.pawnCount, cp.pawnChoiceCount));
                }
            }

            if (Faction != null)
            {
                var pf = EditorAccess.ScenPlayerFaction(s);
                if (pf != null && EditorAccess.PlayerFactionDef(pf) != Faction) { EditorAccess.PlayerFactionDef(pf) = Faction; changes.Add(Kit.T("Rimling.Editors.Scen.Faction", Faction.LabelCap.ToString())); }
            }

            if (err != null) Warnings.Add(err);
            ScenarioOps.NullBuffers(s);
            return changes;
        }
    }
}
