using System;
using System.Linq;
using System.Reflection;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // set_storyteller: storyteller, difficulty and commitment mode, on the storyteller page (its private
    // fields, like clicking the radio buttons) or later during setup (on Current.Game.storyteller, the
    // same pattern Page_SelectStorytellerInGame uses). Custom difficulty sliders stay with the player.
    [RimlingToolProvider]
    public static class StorytellerTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "set_storyteller",
                Description = "Choose the storyteller, difficulty and save mode for the new game (from the storyteller page until the game starts). " +
                              "storyteller: StorytellerDef (Cassandra, Phoebe, Randy...). difficulty: DifficultyDef (Peaceful, Easy, Medium, Rough, Hard, Extreme or Custom; Custom starts from Rough values and the player adjusts the sliders). " +
                              "permadeath=true is commitment mode (one save), false is reload anytime.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'storyteller':{'type':'string'},'difficulty':{'type':'string'},'permadeath':{'type':'boolean'}}}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = SetStoryteller, Preview = Preview
            });
        }

        sealed class Plan { public StorytellerDef Teller; public DifficultyDef Diff; public bool? Permadeath; public Page_SelectStoryteller Page; }

        static Plan Parse(JsonValue a, out string error)
        {
            error = null;
            var stage = PreGame.Stage(out var top);
            var p = new Plan { Page = top as Page_SelectStoryteller };
            if (p.Page == null && !(PreGame.InConfiguration(stage) && Current.Game?.storyteller?.def != null))
            {
                error = "The storyteller is chosen on the page after the scenario. Current screen: " + PreGame.StageId(stage) + ". " + PreGame.StageHint(stage);
                return null;
            }
            if (p.Page != null && (EditorAccess.PageStoryteller == null || EditorAccess.PageDifficulty == null || EditorAccess.PageDifficultyValues == null))
            { error = "Changing the storyteller page is unavailable in this game version."; return null; }
            var tq = a.GetString("storyteller");
            if (!string.IsNullOrWhiteSpace(tq)) { p.Teller = Kit.FindDef<StorytellerDef>(tq, "storyteller", out error, s => s.listVisible && !s.tutorialMode); if (p.Teller == null) return null; }
            var dq = a.GetString("difficulty");
            if (!string.IsNullOrWhiteSpace(dq)) { p.Diff = Kit.FindDef<DifficultyDef>(dq, "difficulty", out error); if (p.Diff == null) return null; }
            p.Permadeath = Kit.OptBool(a, "permadeath");
            if (p.Teller == null && p.Diff == null && p.Permadeath == null) { error = "Give storyteller, difficulty and/or permadeath."; return null; }
            return p;
        }

        static string Preview(ToolContext ctx, JsonValue a)
        {
            var p = Parse(a, out var err);
            if (p == null) return Kit.Blocked(err);
            return Kit.Join(Lines(p), "\n");
        }

        static System.Collections.Generic.List<string> Lines(Plan p)
        {
            var l = new System.Collections.Generic.List<string>();
            if (p.Teller != null) l.Add("- " + Kit.T("Rimling.Editors.Story.Teller", p.Teller.LabelCap.ToString()));
            if (p.Diff != null) l.Add("- " + Kit.T("Rimling.Editors.Story.Difficulty", p.Diff.LabelCap.ToString()));
            if (p.Permadeath.HasValue) l.Add("- " + Kit.T(p.Permadeath.Value ? "Rimling.Editors.Story.Commitment" : "Rimling.Editors.Story.Reload"));
            return l;
        }

        // Difficulty holds many fields (incl. Anomaly settings); snapshot all of them for undo.
        static object[] SaveFields(Difficulty d)
        {
            var fs = typeof(Difficulty).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return fs.Select(f => f.GetValue(d)).ToArray();
        }

        static void LoadFields(Difficulty d, object[] vals)
        {
            var fs = typeof(Difficulty).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fs.Length && i < vals.Length; i++) fs[i].SetValue(d, vals[i]);
        }

        static ToolResult SetStoryteller(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            var p = Parse(a, out err);
            if (p == null) return ToolResult.Fail("invalid_args", err);
            var init = Find.GameInitData;
            bool oldChosen = init?.permadeathChosen ?? false, oldPerma = init?.permadeath ?? false;
            string note = null;

            if (p.Page != null)
            {
                var page = p.Page;
                var oldTeller = EditorAccess.PageStoryteller(page);
                var oldDiff = EditorAccess.PageDifficulty(page);
                var values = EditorAccess.PageDifficultyValues(page) ?? (EditorAccess.PageDifficultyValues(page) = new Difficulty());
                var oldVals = SaveFields(values);
                if (p.Teller != null) EditorAccess.PageStoryteller(page) = p.Teller;
                if (p.Diff != null) note = ApplyDifficulty(values, p.Diff, oldDiff, d => EditorAccess.PageDifficulty(page) = d);
                ApplyPermadeath(p);
                var res = Result(p, note);
                res.WithUndo(() =>
                {
                    PreGame.EnsureStillInSetup();
                    if (!Find.WindowStack.IsOpen(page)) throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoGone"));
                    EditorAccess.PageStoryteller(page) = oldTeller; EditorAccess.PageDifficulty(page) = oldDiff;
                    LoadFields(EditorAccess.PageDifficultyValues(page), oldVals);
                    RestorePermadeath(oldChosen, oldPerma);
                }, Kit.T("Rimling.Editors.Story.Undo"));
                return res;
            }
            else
            {
                var st = Current.Game.storyteller;
                var oldTeller = st.def; var oldDiff = st.difficultyDef; var oldVals = SaveFields(st.difficulty);
                if (p.Teller != null && p.Teller != st.def) { st.def = p.Teller; st.Notify_DefChanged(); }
                if (p.Diff != null) note = ApplyDifficulty(st.difficulty, p.Diff, oldDiff, d => st.difficultyDef = d);
                ApplyPermadeath(p);
                var res = Result(p, note);
                res.WithUndo(() =>
                {
                    PreGame.EnsureStillInSetup();
                    var s = Current.Game.storyteller;
                    if (s != st) throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoGone"));
                    if (s.def != oldTeller) { s.def = oldTeller; s.Notify_DefChanged(); }
                    s.difficultyDef = oldDiff;
                    LoadFields(s.difficulty, oldVals);
                    RestorePermadeath(oldChosen, oldPerma);
                }, Kit.T("Rimling.Editors.Story.Undo"));
                return res;
            }
        }

        // Same as clicking a difficulty radio button in StorytellerUI.
        static string ApplyDifficulty(Difficulty values, DifficultyDef diff, DifficultyDef oldDiff, Action<DifficultyDef> setDef)
        {
            string note = null;
            if (!diff.isCustom) values.CopyFrom(diff);
            else if (diff != oldDiff) { values.CopyFrom(DifficultyDefOf.Rough); note = "Custom difficulty starts from the Rough values; the player can adjust the sliders on the storyteller page (or in the game options later)."; }
            setDef(diff);
            return note;
        }

        static void ApplyPermadeath(Plan p)
        {
            if (!p.Permadeath.HasValue || Find.GameInitData == null) return;
            Find.GameInitData.permadeathChosen = true;
            Find.GameInitData.permadeath = p.Permadeath.Value;
        }

        static void RestorePermadeath(bool chosen, bool perma)
        {
            if (Find.GameInitData == null) return;
            Find.GameInitData.permadeathChosen = chosen;
            Find.GameInitData.permadeath = perma;
        }

        static ToolResult Result(Plan p, string note)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (p.Teller != null) parts.Add("storyteller " + p.Teller.defName);
            if (p.Diff != null) parts.Add("difficulty " + p.Diff.defName);
            if (p.Permadeath.HasValue) parts.Add(p.Permadeath.Value ? "commitment mode" : "reload anytime");
            var res = ToolResult.Success("Set " + Kit.Join(parts) + "." + (note != null ? " " + note : "") + (p.Page != null ? " The storyteller page shows the choice." : " Applied to the game being set up."));
            foreach (var l in Lines(p)) res.Changes.Add(l.Substring(2));
            return res;
        }
    }
}
