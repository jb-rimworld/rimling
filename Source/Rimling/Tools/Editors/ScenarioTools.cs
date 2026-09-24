using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // get_scenario / edit_scenario: read and batch-edit the scenario of the new game being set up.
    [RimlingToolProvider]
    public static class ScenarioTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "get_scenario",
                Description = "Read the scenario of the new game being set up (name, texts, player faction, and every scenario part with its index). " +
                              "Works on the scenario list, in the scenario editor and on the later setup pages. Part indices are used by edit_scenario remove_parts.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'include_xml':{'type':'boolean','description':'Also return the raw settings of each part (larger output).'}}}"),
                Tier = ToolTier.Observe,
                Scope = ToolScope.PreGame,
                Mutates = false,
                Execute = GetScenario
            });

            Kit.Reg(new ToolDef
            {
                Name = "edit_scenario",
                Description = "Change the scenario of the new game in one validated step (vanilla scenario editor rules: part limits, incompatible parts). " +
                              "On the scenario list this opens the scenario editor with an editable copy (built-in scenarios are never modified). " +
                              "starting_items / starting_animals SET amounts (merged with existing entries; count 0 removes). add_parts adds new parts; supported types: " +
                              ScenarioEdit.SupportedTypes + ". player_faction only before the world is generated. The set_starting_pawn_count parameter of this tool only works before colonists exist; " +
                              "once they exist, call the separate set_starting_pawn_count tool instead. Forced traits/conditions affect colonists generated afterwards.",
                ParametersSchema = Kit.J("{'type':'object','properties':{" +
                    "'name':{'type':'string'},'summary':{'type':'string'},'description':{'type':'string'}," +
                    "'set_starting_pawn_count':{'type':'integer','minimum':1,'maximum':10},'pawn_choice_count':{'type':'integer','minimum':1,'maximum':10,'description':'How many candidates the player picks from (default unchanged).'}," +
                    "'player_faction':{'type':'string','description':'Player FactionDef defName or label, e.g. PlayerColony, PlayerTribe.'}," +
                    "'remove_parts':{'type':'array','items':{'type':'integer'},'description':'Part indices from get_scenario.'}," +
                    "'starting_items':{'type':'array','items':{'type':'object','properties':{'def':{'type':'string'},'count':{'type':'integer'},'stuff':{'type':'string'},'quality':{'type':'string'}},'required':['def','count']}}," +
                    "'starting_animals':{'type':'array','items':{'type':'object','properties':{'kind':{'type':'string','description':'Animal PawnKindDef or random_pet.'},'count':{'type':'integer'}},'required':['kind','count']}}," +
                    "'starting_research':{'type':'array','items':{'type':'string'}}," +
                    "'add_parts':{'type':'array','items':{'type':'object','properties':{" +
                        "'type':{'type':'string','description':'" + ScenarioEdit.SupportedTypes + "'}," +
                        "'def':{'type':'string','description':'Thing, hediff, stat, incident or ScenPartDef depending on type.'}," +
                        "'count':{'type':'integer'},'stuff':{'type':'string'},'quality':{'type':'string'}," +
                        "'trait':{'type':'string','description':'forced_trait: trait label or defName, e.g. Tough, Optimist, NaturalMood:2.'},'degree':{'type':'integer'}," +
                        "'hediff':{'type':'string'},'severity':{'type':'array','items':{'type':'number'},'description':'forced_hediff: [min,max] or [value]'},'stat':{'type':'string'},'factor':{'type':'number'}," +
                        "'incident':{'type':'string'},'min_days':{'type':'number'},'max_days':{'type':'number'},'repeat':{'type':'boolean'}," +
                        "'chance':{'type':'number','description':'0-1, default 1'},'applies_to':{'type':'string','enum':['starting_colonists','all','non_player']}}," +
                        "'required':['type']}}}}"),
                Tier = ToolTier.Help,
                Scope = ToolScope.PreGame,
                Mutates = true,
                Execute = EditScenario,
                Preview = PreviewEdit
            });
        }

        static ToolResult GetScenario(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(false, out var err)) return ToolResult.Fail("unavailable", err);
            var t = ScenarioOps.Locate(out err);
            if (t == null) return ToolResult.Fail("unavailable", err);
            var data = ScenarioOps.Describe(t, a.GetBool("include_xml"));
            var notes = new List<string>();
            if (t.Source == "scenario_list") notes.Add("This is the selected scenario on the list; edit_scenario will open the scenario editor with it.");
            if (t.BuiltIn) notes.Add("Built-in scenario: edits go to an editable copy.");
            if (t.Source == "game_setup")
            {
                notes.Add(PreGame.HasWorld ? "The world exists: player_faction can no longer change." : "player_faction can still change.");
                if (PreGame.HasPawns) notes.Add("Colonists exist: to change their number or roll them anew, call the separate set_starting_pawn_count / reroll_starting_pawn tools.");
            }
            data["notes"] = Kit.StrArr(notes);
            data.Set("supported_part_types", ScenarioEdit.SupportedTypes);
            int n = data["parts"]?.Count ?? 0;
            return ToolResult.Success("Scenario '" + t.Scen.name + "' with " + n + " parts (" + t.Source + ").", data);
        }

        static string PreviewEdit(ToolContext ctx, JsonValue a)
        {
            var t = ScenarioOps.Locate(out var err);
            if (t == null) return Kit.Blocked(err);
            var plan = ScenarioEdit.Parse(a, t, out err);
            if (plan == null) return Kit.Blocked(err);
            var lines = new List<string>();
            if (t.Source == "scenario_list") lines.Add(Kit.T("Rimling.Editors.Scen.OpensEditor"));
            else if (t.Source == "game_setup" && t.BuiltIn) lines.Add(Kit.T("Rimling.Editors.Scen.UsesCopy"));
            try
            {
                var trial = t.Scen.CopyForEditing();
                var before = ScenarioOps.Validate(trial);
                lines.AddRange(plan.Apply(trial));
                var errs = ScenarioOps.Validate(trial).Except(before).ToList();
                if (errs.Count > 0) lines.Add(Kit.Problem(Kit.Join(errs, "; ")));
            }
            catch (Exception e) { RLog.Debug("edit_scenario preview: " + e.Message); lines.Add(Kit.T("Rimling.Editors.Scen.PreviewGeneric")); }
            return Kit.T("Rimling.Editors.Scen.PreviewHeader") + "\n- " + string.Join("\n- ", lines);
        }

        internal static ToolResult EditScenario(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            var t = ScenarioOps.Locate(out err);
            if (t == null) return ToolResult.Fail("unavailable", err);
            var plan = ScenarioEdit.Parse(a, t, out err);
            if (plan == null) return ToolResult.Fail("invalid_args", err);

            PreGame.CloseTransient(false, false);
            string note = ScenarioOps.MakeEditable(t);
            var scen = t.Scen;
            var snap = ScenarioSnapshot.Take(scen);
            snap.OriginalGameScenario = t.OriginalGameScenario;
            var before = ScenarioOps.Validate(scen);
            List<string> changes;
            try { changes = plan.Apply(scen); }
            catch (Exception e)
            {
                RLog.Exception("edit_scenario", e);
                snap.Restore();
                return ToolResult.Fail("failed", "The scenario could not be changed (" + e.Message + "); nothing was changed.");
            }
            var newErrs = ScenarioOps.Validate(scen).Except(before).ToList();
            if (newErrs.Count > 0)
            {
                snap.Restore();
                return ToolResult.Fail("invalid_args", "Rejected, nothing was changed: " + Kit.Join(newErrs, "; ") + "." + (note != null ? " (" + note + ")" : ""));
            }
            ScenarioOps.RefreshEditor(t);

            var info = new List<string>();
            if (note != null) info.Add(note);
            if (t.Source == "game_setup" && PreGame.HasPawns && plan.Add.Any(p => p.What == "forced_trait" || p.What == "forced_hediff"))
                info.Add("The current colonists were generated before this change; reroll_starting_pawn applies forced traits/conditions to them.");
            if (t.Source == "scenario_editor") info.Add("The scenario editor shows the changes; the player can save the scenario or press Next.");
            info.AddRange(plan.Warnings);

            var res = ToolResult.Success("Scenario updated (" + changes.Count + " changes). " + Kit.Join(info, " "), ScenarioOps.Describe(t, false));
            res.Changes.AddRange(changes);
            if (changes.Count == 0) res.Text = "No changes were needed; the scenario already matched. " + Kit.Join(info, " ");
            var target = t;
            res.WithUndo(() =>
            {
                PreGame.EnsureStillInSetup(false);
                snap.Restore();
                ScenarioOps.RefreshEditor(target);
            }, Kit.T("Rimling.Editors.Scen.Undo"));
            return res;
        }
    }
}
