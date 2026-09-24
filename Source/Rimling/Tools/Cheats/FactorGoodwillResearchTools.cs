using System;
using System.Linq;
using RimWorld;
using Verse;
using Rimling.Core;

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
                              "Use list_defs factor for exact field names and their current values. Bool factors: value 1 or 0. Reversible.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"value\":{\"type\":\"number\"}},\"required\":[\"name\",\"value\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.SetFactor".Translate().Formatted(a.GetString("name", "") ?? "?", a.GetDouble("value", 1)),
                Execute = (ctx, a) =>
                {
                    var diff = Find.Storyteller?.difficulty;
                    if (diff == null) return ToolResult.Fail("unavailable", "No difficulty settings available right now.");
                    string name = a.GetString("name", null);
                    var fi = CheatCommon.FactorField(name);
                    if (fi == null) return ToolResult.Fail("not_found", "No such factor: " + name + " (use list_defs factor).");
                    double v = a.GetDouble("value", 1.0);
                    object old = fi.GetValue(diff);
                    try
                    {
                        if (fi.FieldType == typeof(float)) fi.SetValue(diff, (float)v);
                        else if (fi.FieldType == typeof(int)) fi.SetValue(diff, (int)Math.Round(v));
                        else if (fi.FieldType == typeof(bool)) fi.SetValue(diff, v != 0.0);
                        else return ToolResult.Fail("invalid_args", "Factor '" + name + "' is not a settable number/bool.");
                    }
                    catch (Exception e) { return ToolResult.Fail("failed", "Could not set " + name + ": " + e.Message); }

                    object newVal = fi.GetValue(diff);
                    CheatCommon.Note("Rimling.Cheats.Msg.FactorChanged".Translate().Formatted(name, newVal.ToString()));
                    return ToolResult.Success("Set " + name + " = " + newVal)
                        .WithChange(name + "=" + newVal)
                        .WithUndo(() => { if (Find.Storyteller?.difficulty == diff) { try { fi.SetValue(diff, old); } catch { } } }, "Rimling.Cheats.Undo.SetFactor".Translate().Formatted(name, old.ToString()));
                }
            });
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
                Description = "Change a faction's opinion of the player colony. faction = FactionDef defName or faction name (see list_defs faction). delta can be negative.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"faction\":{\"type\":\"string\"},\"delta\":{\"type\":\"integer\"}},\"required\":[\"faction\",\"delta\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.AffectGoodwill".Translate().Formatted(a.GetString("faction", "") ?? "?", a.GetInt("delta", 0)),
                Execute = (ctx, a) =>
                {
                    var fac = CheatCommon.FindFaction(a.GetString("faction", null));
                    if (fac == null) return ToolResult.Fail("not_found", "No such faction: " + a.GetString("faction", "") + " (use list_defs faction).");
                    int delta = a.GetInt("delta", 0);
                    fac.TryAffectGoodwillWith(Faction.OfPlayer, delta, true, true, null, null);
                    CheatCommon.Note("Rimling.Cheats.Msg.GoodwillChanged".Translate().Formatted(fac.Name, delta, fac.PlayerGoodwill));
                    return ToolResult.Success($"Goodwill with {fac.Name} changed by {delta} (now {fac.PlayerGoodwill}).")
                        .WithChange("goodwill " + fac.Name + " " + (delta >= 0 ? "+" : "") + delta);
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
                Description = "Instantly finish a research project. Omit 'project' to finish whichever project is currently selected/first unfinished (see list_defs research).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"project\":{\"type\":\"string\"}},\"required\":[]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.FinishResearch".Translate().Formatted(a.GetString("project", "") ?? "…"),
                Execute = (ctx, a) =>
                {
                    var proj = CheatCommon.Def<ResearchProjectDef>(a.GetString("project", null))
                        ?? DefDatabase<ResearchProjectDef>.AllDefsListForReading.FirstOrDefault(r => !r.IsFinished);
                    if (proj == null) return ToolResult.Fail("unavailable", "No research left to finish.");
                    if (proj.IsFinished) return ToolResult.Success(proj.label + " is already finished.");
                    Find.ResearchManager.FinishProject(proj, doCompletionDialog: false, researcher: null, doCompletionLetter: false);
                    CheatCommon.Note("Rimling.Cheats.Msg.ResearchFinished".Translate().Formatted(proj.label));
                    return ToolResult.Success("Research finished: " + proj.label + ".").WithChange("research:" + proj.defName);
                }
            });
        }
    }
}
