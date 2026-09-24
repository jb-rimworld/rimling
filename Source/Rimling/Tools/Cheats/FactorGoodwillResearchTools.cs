using System;
using System.Linq;
using System.Reflection;
using RimWorld;
using Verse;
using Rimling.Core;
using Rimling.Core.Compat;

namespace Rimling.Tools.Cheats
{
    // Cheat-tier tools with no per-pawn target: set_factor, affect_goodwill, finish_research.
    [RimlingToolProvider]
    public static class FactorGoodwillResearchToolsProvider
    {
        public static void Register()
        {
            RegisterSetFactor();
            RegisterAffectGoodwill();
            RegisterFinishResearch();
        }

        static void RegisterSetFactor()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "set_factor",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Change a Difficulty factor (research speed, crop/mine/butcher/fishing yield, threat scale, mood offset, disease interval, …). " +
                              "Use list_defs factor for exact field names and their current values. Bool factors: value 1 or 0. " +
                              "The game only saves changed factors under the 'Custom' difficulty, so a preset difficulty is switched to Custom (keeping all its current values). Reversible.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"value\":{\"type\":\"number\"}},\"required\":[\"name\",\"value\"]}",
                Preview = (ctx, a) =>
                {
                    string name = a.GetString("name", "");
                    var fi = CheatCommon.FactorField(name);
                    object v = fi != null && fi.FieldType == typeof(bool) ? (object)(a.GetDouble("value", 1) != 0.0) : a.GetDouble("value", 1);
                    return "Rimling.Cheats.Preview.SetFactor".Translate().Formatted(CheatCommon.FactorLabel(fi?.Name ?? name), CheatCommon.FactorValueText(v));
                },
                Execute = (ctx, a) =>
                {
                    var st = Find.Storyteller;
                    var diff = st?.difficulty;
                    if (diff == null) return ToolResult.Fail("unavailable", "No difficulty settings available right now.");
                    string name = a.GetString("name", null);
                    var fi = CheatCommon.FactorField(name);
                    if (fi == null) return ToolResult.Fail("not_found", "No such factor: " + name + " (use list_defs factor).");
                    double v = a.GetDouble("value", 1.0);
                    object old = fi.GetValue(diff);
                    var oldDef = st.difficultyDef;
                    try
                    {
                        if (fi.FieldType == typeof(float)) fi.SetValue(diff, (float)v);
                        else if (fi.FieldType == typeof(int)) fi.SetValue(diff, (int)Math.Round(v));
                        else if (fi.FieldType == typeof(bool)) fi.SetValue(diff, v != 0.0);
                        else return ToolResult.Fail("invalid_args", "Factor '" + name + "' is not a settable number/bool.");
                    }
                    catch (Exception e) { return ToolResult.Fail("failed", "Could not set " + name + ": " + e.Message); }

                    // Storyteller.ExposeData only saves the values of a custom DifficultyDef; a preset is rebuilt from its
                    // def on load. Switch to Custom (the Difficulty object keeps every current value) so the change lasts.
                    bool switchedToCustom = false;
                    if (oldDef != null && !oldDef.isCustom)
                    {
                        var custom = DefDatabase<DifficultyDef>.AllDefsListForReading.FirstOrDefault(d => d.isCustom);
                        if (custom != null) { st.difficultyDef = custom; switchedToCustom = true; }
                    }
                    RecacheDifficultyDependents();

                    object newVal = fi.GetValue(diff);
                    string label = CheatCommon.FactorLabel(fi.Name);
                    CheatCommon.Note("Rimling.Cheats.Msg.FactorChanged".Translate().Formatted(label, CheatCommon.FactorValueText(newVal)));
                    return ToolResult.Success("Set " + fi.Name + " = " + newVal + (switchedToCustom ? " (difficulty switched from " + oldDef.defName + " to Custom so it is saved)" : "") + ".")
                        .WithChange("Rimling.Cheats.Change.Factor".Translate().Formatted(label, CheatCommon.FactorValueText(newVal)).ToString())
                        .WithUndo(() =>
                        {
                            var s2 = Find.Storyteller;
                            if (s2?.difficulty != diff) return;
                            try { fi.SetValue(diff, old); } catch { }
                            // Back to the preset only when every value matches it again (otherwise the preset would drop them on load).
                            if (switchedToCustom && oldDef != null && MatchesPreset(diff, oldDef)) s2.difficultyDef = oldDef;
                            RecacheDifficultyDependents();
                        }, "Rimling.Cheats.Undo.SetFactor".Translate().Formatted(label, CheatCommon.FactorValueText(old)));
                }
            });
        }

        // What the in-game storyteller page does after a difficulty change (Page_SelectStorytellerInGame.PreClose).
        static void RecacheDifficultyDependents()
        {
            try
            {
                foreach (var td in DefDatabase<ThingDef>.AllDefsListForReading)
                    td.costListForDifficulty?.RecacheApplies();
                RecipeDefGenerator.ResetRecipeIngredientsForDifficulty();
            }
            catch (Exception e) { RLog.Exception("set_factor recache", e); }
        }

        static bool MatchesPreset(Difficulty current, DifficultyDef preset)
        {
            try
            {
                var reference = new Difficulty(preset);
                foreach (var f in typeof(Difficulty).GetFields(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (f.FieldType != typeof(float) && f.FieldType != typeof(int) && f.FieldType != typeof(bool)) continue;
                    if (!Equals(f.GetValue(current), f.GetValue(reference))) return false;
                }
                return true;
            }
            catch { return false; }
        }

        static void RegisterAffectGoodwill()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "affect_goodwill",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Change a faction's opinion of the player colony. faction = FactionDef defName or faction name (see list_defs faction). delta can be negative. " +
                              "Permanent enemies (mechanoids, insects…) and your own faction can't be changed.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"faction\":{\"type\":\"string\"},\"delta\":{\"type\":\"integer\"}},\"required\":[\"faction\",\"delta\"]}",
                Preview = (ctx, a) =>
                {
                    string fname = a.GetString("faction", "") ?? "?";
                    var fac = CheatCommon.FindFaction(fname);
                    return "Rimling.Cheats.Preview.AffectGoodwill".Translate().Formatted(fac != null ? fac.Name : fname, a.GetInt("delta", 0));
                },
                Execute = (ctx, a) =>
                {
                    var fac = CheatCommon.FindFaction(a.GetString("faction", null));
                    if (fac == null) return ToolResult.Fail("not_found", "No such faction: " + a.GetString("faction", "") + " (use list_defs faction).");
                    if (fac.IsPlayer) return ToolResult.Fail("invalid_args", "That is the player's own faction; it has no opinion of itself.");
                    if (fac.def != null && fac.def.permanentEnemy) return ToolResult.Fail("unavailable", fac.Name + " are permanent enemies; their opinion can't change.");
                    int delta = a.GetInt("delta", 0);
                    if (delta == 0) return ToolResult.Fail("invalid_args", "delta must not be 0.");
                    int before = fac.PlayerGoodwill;
                    bool ok = fac.TryAffectGoodwillWith(Faction.OfPlayer, delta, true, true, null, null);
                    if (!ok) return ToolResult.Fail("unavailable", "The game refused to change " + fac.Name + "'s goodwill right now (it may be fixed for this faction).");
                    int after = fac.PlayerGoodwill;
                    CheatCommon.Note("Rimling.Cheats.Msg.GoodwillChanged".Translate().Formatted(fac.Name, after - before, after));
                    return ToolResult.Success($"Goodwill with {fac.Name} changed by {after - before} (now {after}).")
                        .WithChange("Rimling.Cheats.Change.Goodwill".Translate().Formatted(fac.Name, (after - before >= 0 ? "+" : "") + (after - before), after).ToString());
                }
            });
        }

        static void RegisterFinishResearch()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "finish_research",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Instantly finish a research project (defName or in-game name, see list_defs research). Omit 'project' to finish the project the colony is " +
                              "currently researching; if nothing is selected, that is an error. An unknown name is an error with suggestions, never a different project.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"project\":{\"type\":\"string\"}},\"required\":[]}",
                Preview = (ctx, a) =>
                {
                    string n = a.GetString("project", null);
                    string label;
                    if (string.IsNullOrWhiteSpace(n))
                    {
                        ResearchProjectDef cur = null;
                        try { cur = Find.ResearchManager?.GetProject(); } catch { }
                        label = cur != null ? CheatCommon.LabelOf(cur) : "…";
                    }
                    else label = CheatCommon.LabelFor<ResearchProjectDef>(n);
                    return "Rimling.Cheats.Preview.FinishResearch".Translate().Formatted(label);
                },
                Execute = (ctx, a) =>
                {
                    string n = a.GetString("project", null);
                    ResearchProjectDef proj;
                    if (string.IsNullOrWhiteSpace(n))
                    {
                        proj = Find.ResearchManager.GetProject();
                        if (proj == null) return ToolResult.Fail("invalid_args", "No research project is selected right now. Name one with 'project' (see list_defs research).");
                    }
                    else
                    {
                        proj = CheatCommon.DefOrLabel<ResearchProjectDef>(n);
                        if (proj == null)
                            return ToolResult.Fail("not_found", CheatCommon.NotFound("research project", n, CheatCommon.Suggest<ResearchProjectDef>(n, r => !r.IsFinished), "research"));
                    }
                    if (proj.IsFinished) return ToolResult.Success(proj.label + " is already finished.");
                    Find.ResearchManager.FinishProject(proj, doCompletionDialog: false, researcher: null, doCompletionLetter: false);
                    CheatCommon.Note("Rimling.Cheats.Msg.ResearchFinished".Translate().Formatted(proj.label));
                    return ToolResult.Success("Research finished: " + proj.label + ".")
                        .WithChange("Rimling.Cheats.Change.Research".Translate().Formatted(CheatCommon.LabelCapOf(proj)).ToString());
                }
            });
        }
    }
}
