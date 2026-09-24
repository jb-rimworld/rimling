using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // The scenario object the player is working on, and where it lives (research §2.3).
    internal sealed class ScenarioTarget
    {
        public Scenario Scen;
        public SetupStage Stage;
        public string Source;                 // scenario_list | scenario_editor | game_setup
        public Page_ScenarioEditor Editor;
        public Page_SelectScenario SelectPage;
        public Scenario OriginalGameScenario; // set when a built-in scenario was swapped for a copy
        public bool BuiltIn => EditorAccess.CategoryOf(Scen) == ScenarioCategory.FromDef;
    }

    // Reading, describing, validating and snapshotting scenarios. All methods run on the main thread.
    internal static class ScenarioOps
    {
        public static ScenarioTarget Locate(out string error)
        {
            error = null;
            if (!EditorAccess.ScenarioReady) { error = "Scenario editing is unavailable in this game version (internal fields changed)."; return null; }
            var stage = PreGame.Stage(out var top);
            var t = new ScenarioTarget { Stage = stage };
            switch (stage)
            {
                case SetupStage.SelectScenario:
                    t.SelectPage = top as Page_SelectScenario;
                    t.Scen = t.SelectPage != null ? EditorAccess.SelectCurScen(t.SelectPage) : null;
                    t.Source = "scenario_list";
                    break;
                case SetupStage.ScenarioEditor:
                    t.Editor = top as Page_ScenarioEditor;
                    t.Scen = t.Editor?.EditingScenario;
                    t.Source = "scenario_editor";
                    break;
                default:
                    if (PreGame.InConfiguration(stage) && PreGame.HasGame) { t.Scen = Current.Game.Scenario; t.Source = "game_setup"; }
                    break;
            }
            if (t.Scen == null)
            {
                error = stage == SetupStage.MainMenu ? "No new game is being set up. Use open_screen with screen=new_colony first."
                      : "No scenario is available on this screen (" + PreGame.StageId(stage) + ").";
                return null;
            }
            return t;
        }

        // Makes the target safe to change: on the scenario list, opens the vanilla scenario editor (with a
        // copy of built-in or foreign scenarios, exactly like its "Scenario editor" button); during setup,
        // swaps a built-in scenario for a copy so the shared ScenarioDef is never modified. Returns a note.
        public static string MakeEditable(ScenarioTarget t)
        {
            if (t.Source == "scenario_list")
            {
                bool canEdit = false;
                try { canEdit = EditorAccess.CategoryOf(t.Scen) == ScenarioCategory.CustomLocal || t.Scen.CanToUploadToWorkshop(); } catch { }
                var s = canEdit ? t.Scen : t.Scen.CopyForEditing();
                var ed = new Page_ScenarioEditor(s) { prev = t.SelectPage };
                Find.WindowStack.Add(ed);
                t.SelectPage.Close();
                t.Editor = ed; t.Scen = s; t.Source = "scenario_editor";
                return "Opened the scenario editor" + (canEdit ? "." : " with an editable copy (the built-in scenario stays unchanged).");
            }
            if (t.Source == "game_setup" && t.BuiltIn)
            {
                t.OriginalGameScenario = t.Scen;
                var copy = t.Scen.CopyForEditing();
                Current.Game.Scenario = copy;
                t.Scen = copy;
                return "This new game now uses an editable copy of the built-in scenario (the original stays unchanged).";
            }
            return null;
        }

        public static List<ScenPart> Parts(Scenario s) => EditorAccess.ScenParts(s);

        // ---------- describing ----------
        public static JsonValue Describe(ScenarioTarget t, bool withXml)
        {
            var s = t.Scen;
            var o = JsonValue.NewObject();
            o.Set("name", s.name ?? "").Set("summary", Kit.OneLine(s.summary, 300)).Set("description", Kit.OneLine(s.description, 1000));
            var cat = EditorAccess.CategoryOf(s);
            o.Set("kind", cat == ScenarioCategory.FromDef ? "built_in" : cat == ScenarioCategory.SteamWorkshop ? "workshop" : "custom");
            o.Set("where", t.Source);
            var fac = EditorAccess.FactionOf(s);
            o.Set("player_faction", fac != null ? fac.defName + " (" + fac.label + ")" : "?");
            var parts = Parts(s);
            ResetSummarized(s);
            var arr = JsonValue.NewArray();
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p?.def == null) continue;
                var po = JsonValue.NewObject().Set("i", i).Set("type", p.def.defName).Set("text", PartText(s, p));
                if (!p.def.PlayerAddRemovable) po.Set("fixed", true);
                if (withXml) { var x = PartXml(p); if (!string.IsNullOrEmpty(x)) po.Set("xml", Kit.Trunc(x, 600)); }
                arr.Add(po);
            }
            ResetSummarized(s);
            o["parts"] = arr;
            return o;
        }

        static void ResetSummarized(Scenario s) { try { foreach (var p in s.AllParts) if (p != null) p.summarized = false; } catch { } }

        static string PartXml(ScenPart p)
        {
            try { return Scribe.mode == LoadSaveMode.Inactive ? Scribe.saver.DebugOutputFor(p) : null; } catch { return null; }
        }

        // English, model-facing one-liner for a part.
        public static string PartText(Scenario s, ScenPart p)
        {
            try
            {
                switch (p)
                {
                    case ScenPart_ThingCount tc:
                        {
                            var th = EditorAccess.TcThing(tc); var st = EditorAccess.TcStuff(tc); int n = EditorAccess.TcCount(tc); var q = EditorAccess.TcQuality(tc);
                            string where = p is ScenPart_StartingThing_Defined ? "start with" : p.def.label;
                            return where + ": " + n + "x " + (th?.defName ?? "?") + (st != null ? " (" + st.defName + ")" : "") + (q.HasValue ? " quality " + q.Value : "");
                        }
                    case ScenPart_StartingAnimal a:
                        {
                            var k = EditorAccess.AnimalKind(a);
                            return "start with animals: " + EditorAccess.AnimalCount(a) + "x " + (k != null ? k.defName : "random pet");
                        }
                    case ScenPart_StartingResearch r:
                        return "start with research: " + (EditorAccess.ResearchProject(r)?.defName ?? "?");
                    case ScenPart_ForcedTrait ft:
                        {
                            var td = EditorAccess.ForcedTrait(ft); int deg = EditorAccess.ForcedTraitDegree(ft);
                            return "forced trait: " + (td != null ? td.DataAtDegree(deg).label + " [" + td.defName + " " + deg + "]" : "?") + ", " + PercentText(EditorAccess.ModChance(ft)) + " of " + ContextText(EditorAccess.ModContext(ft));
                        }
                    case ScenPart_ForcedHediff fh:
                        {
                            var hd = EditorAccess.ForcedHediff(fh); var sev = EditorAccess.ForcedHediffSeverity(fh);
                            return "forced health condition: " + (hd?.defName ?? "?") + " severity " + sev.min.ToString("0.##") + "-" + sev.max.ToString("0.##") + ", " + PercentText(EditorAccess.ModChance(fh)) + " of " + ContextText(EditorAccess.ModContext(fh));
                        }
                    case ScenPart_StatFactor sf:
                        return "stat multiplier: " + (EditorAccess.FactorStat(sf)?.defName ?? "?") + " x" + EditorAccess.FactorValue(sf).ToString("0.##");
                    case ScenPart_IncidentBase ib:
                        {
                            string txt = p.def.label + ": " + (ib.Incident?.defName ?? "?");
                            if (EditorAccess.CreateIncidentReady && EditorAccess.CreateIncidentType.IsInstanceOfType(p))
                            {
                                float min = (float)EditorAccess.CiMin.GetValue(p), max = (float)EditorAccess.CiMax.GetValue(p);
                                bool rep = (bool)EditorAccess.CiRepeat.GetValue(p);
                                txt += " after " + min.ToString("0.#") + (max > min ? "-" + max.ToString("0.#") : "") + " days" + (rep ? ", repeating" : "");
                            }
                            return txt;
                        }
                    case ScenPart_ConfigPage_ConfigureStartingPawns cp:
                        return "starting colonists: choose " + cp.pawnCount + " out of " + cp.pawnChoiceCount;
                }
                string sum = null;
                try { sum = p.Summary(s); } catch { }
                if (!string.IsNullOrEmpty(sum)) return Kit.OneLine(sum, 200);
                return p.Label;
            }
            catch (Exception e) { return p?.def?.label + " (" + e.Message + ")"; }
        }

        // Localized, player-facing line for change lists and previews.
        public static string PartLine(ScenPart p)
        {
            try
            {
                switch (p)
                {
                    case ScenPart_ThingCount tc:
                        {
                            var th = EditorAccess.TcThing(tc);
                            string lbl = th != null ? GenLabel.ThingLabel(th, EditorAccess.TcStuff(tc), EditorAccess.TcCount(tc)) : "?";
                            return p is ScenPart_StartingThing_Defined ? Kit.T("Rimling.Editors.Scen.Item", lbl) : Kit.T("Rimling.Editors.Scen.Scatter", lbl, p.def.label);
                        }
                    case ScenPart_StartingAnimal a:
                        {
                            var k = EditorAccess.AnimalKind(a);
                            return Kit.T("Rimling.Editors.Scen.Animal", k != null ? k.label : Kit.T("Rimling.Editors.Scen.RandomPet"), EditorAccess.AnimalCount(a));
                        }
                    case ScenPart_StartingResearch r: return Kit.T("Rimling.Editors.Scen.Research", EditorAccess.ResearchProject(r)?.label ?? "?");
                    case ScenPart_ForcedTrait ft:
                        {
                            var td = EditorAccess.ForcedTrait(ft);
                            return Kit.T("Rimling.Editors.Scen.Trait", td != null ? td.DataAtDegree(EditorAccess.ForcedTraitDegree(ft)).label : "?", PercentText(EditorAccess.ModChance(ft)));
                        }
                    case ScenPart_ForcedHediff fh: return Kit.T("Rimling.Editors.Scen.Hediff", EditorAccess.ForcedHediff(fh)?.label ?? "?", PercentText(EditorAccess.ModChance(fh)));
                    case ScenPart_StatFactor sf: return Kit.T("Rimling.Editors.Scen.Stat", EditorAccess.FactorStat(sf)?.label ?? "?", PercentText(EditorAccess.FactorValue(sf)));
                    case ScenPart_DisableIncident di: return Kit.T("Rimling.Editors.Scen.IncidentOff", di.Incident?.label ?? "?");
                    case ScenPart_IncidentBase ib: return Kit.T("Rimling.Editors.Scen.IncidentOn", ib.Incident?.label ?? "?");
                }
                return p.def.LabelCap;
            }
            catch { return p?.def?.label ?? "?"; }
        }

        static string PercentText(float f) => Math.Round(f * 100f) + "%";
        static string ContextText(PawnGenerationContext c) => c == PawnGenerationContext.PlayerStarter ? "starting colonists" : c == PawnGenerationContext.NonPlayer ? "non-player pawns" : "all pawns";

        // ---------- validation (replicates Page_ScenarioEditor.CheckAllPartsCompatible + Scenario.ConfigErrors) ----------
        public static List<string> Validate(Scenario s)
        {
            var errs = new List<string>();
            try { errs.AddRange(s.ConfigErrors()); } catch (Exception e) { errs.Add("config check failed: " + e.Message); }
            var all = s.AllParts.Where(p => p != null).ToList();
            foreach (var a in all)
            {
                if (a.def == null) { errs.Add("part without def"); continue; }
                if (all.Count(p => p.def == a.def) > a.def.maxUses) errs.Add("too many '" + a.def.label + "' parts (max " + a.def.maxUses + ")");
                foreach (var b in all) if (a != b && b.def != null && !a.CanCoexistWith(b)) errs.Add("'" + a.def.label + "' and '" + b.def.label + "' cannot be combined (" + PartText(s, a) + " / " + PartText(s, b) + ")");
                try { if (a.HasNullDefs()) errs.Add("'" + a.def.label + "' has an empty setting"); } catch { }
            }
            return errs.Distinct().ToList();
        }

        // Numeric text buffers are only rebuilt when null (research §2.6).
        public static void NullBuffers(Scenario s)
        {
            foreach (var p in Parts(s))
            {
                try
                {
                    switch (p)
                    {
                        case ScenPart_ThingCount tc: if (EditorAccess.TcBuf != null) EditorAccess.TcBuf(tc) = null; break;
                        case ScenPart_StartingAnimal a: if (EditorAccess.AnimalBuf != null) EditorAccess.AnimalBuf(a) = null; break;
                        case ScenPart_StatFactor sf: if (EditorAccess.FactorBuf != null) EditorAccess.FactorBuf(sf) = null; break;
                        case ScenPart_PawnModifier pm: if (EditorAccess.ModChanceBuf != null) EditorAccess.ModChanceBuf(pm) = null; break;
                        case ScenPart_ConfigPage_ConfigureStartingPawns cp:
                            if (EditorAccess.PawnCountBuf != null) EditorAccess.PawnCountBuf(cp) = null;
                            if (EditorAccess.PawnChoiceBuf != null) EditorAccess.PawnChoiceBuf(cp) = null;
                            break;
                    }
                    if (EditorAccess.CreateIncidentType != null && EditorAccess.CreateIncidentType.IsInstanceOfType(p))
                        foreach (var f in EditorAccess.CiBuffers) f?.SetValue(p, null);
                }
                catch { }
            }
        }

        // After an edit in the open scenario editor: show the parts and mark the scenario as changed
        // (the page then asks to save on Next, like a manual edit).
        public static void RefreshEditor(ScenarioTarget t)
        {
            try { if (t.Editor != null && EditorAccess.EditorEditMode != null) EditorAccess.EditorEditMode(t.Editor) = true; } catch { }
            PreGame.RequestUnfocus();
        }
    }

    // Everything edit_scenario can change, captured so undo/rollback restores it exactly.
    internal sealed class ScenarioSnapshot
    {
        Scenario scen;
        string name, summary, description;
        List<ScenPart> parts;
        FactionDef faction;
        readonly List<KeyValuePair<ScenPart, int>> counts = new List<KeyValuePair<ScenPart, int>>();
        readonly List<KeyValuePair<ScenPart_ConfigPage_ConfigureStartingPawns, IntVec2>> pawnCounts = new List<KeyValuePair<ScenPart_ConfigPage_ConfigureStartingPawns, IntVec2>>();
        public Scenario OriginalGameScenario;

        public static ScenarioSnapshot Take(Scenario s)
        {
            var snap = new ScenarioSnapshot { scen = s, name = s.name, summary = s.summary, description = s.description, parts = ScenarioOps.Parts(s).ToList(), faction = EditorAccess.FactionOf(s) };
            foreach (var p in snap.parts)
            {
                if (p is ScenPart_ThingCount tc) snap.counts.Add(new KeyValuePair<ScenPart, int>(p, EditorAccess.TcCount(tc)));
                else if (p is ScenPart_StartingAnimal a) snap.counts.Add(new KeyValuePair<ScenPart, int>(p, EditorAccess.AnimalCount(a)));
                else if (p is ScenPart_ConfigPage_ConfigureStartingPawns cp) snap.pawnCounts.Add(new KeyValuePair<ScenPart_ConfigPage_ConfigureStartingPawns, IntVec2>(cp, new IntVec2(cp.pawnCount, cp.pawnChoiceCount)));
            }
            return snap;
        }

        public void Restore()
        {
            scen.name = name; scen.summary = summary; scen.description = description;
            var list = ScenarioOps.Parts(scen);
            list.Clear(); list.AddRange(parts);
            foreach (var kv in counts)
            {
                if (kv.Key is ScenPart_ThingCount tc) EditorAccess.TcCount(tc) = kv.Value;
                else if (kv.Key is ScenPart_StartingAnimal a) EditorAccess.AnimalCount(a) = kv.Value;
            }
            foreach (var kv in pawnCounts) { kv.Key.pawnCount = kv.Value.x; kv.Key.pawnChoiceCount = kv.Value.z; }
            var pf = EditorAccess.ScenPlayerFaction(scen);
            if (pf != null && faction != null) EditorAccess.PlayerFactionDef(pf) = faction;
            ScenarioOps.NullBuffers(scen);
            if (OriginalGameScenario != null && Current.Game != null && Current.Game.Scenario == scen) Current.Game.Scenario = OriginalGameScenario;
        }
    }
}
