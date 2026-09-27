using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    internal enum SetupStage
    {
        ProgressionCategory, ProgressionRoster, MainMenu, SelectScenario, ScenarioEditor, Storyteller, WorldParams, WorldGenerating, StartingSite,
        IdeoPreset, IdeoEditor, StartingPawns, OtherConfigPage, MapInitializing, Playing
    }

    // Where the player is in the new-game flow and which data exists (research/editor-apis.md §1).
    // "Which data exists" matters more than "which page is shown": edits go to the live objects.
    internal static class PreGame
    {
        public static SetupStage Stage(out Page top)
        {
            top = null;
            try
            {
                if (Current.ProgramState == ProgramState.Playing) return SetupStage.Playing;
                if (Current.ProgramState == ProgramState.MapInitializing) return SetupStage.MapInitializing;
                var ws = Find.WindowStack;
                if (ws == null) return SetupStage.MainMenu;
                var wins = ws.Windows;
                for (int i = wins.Count - 1; i >= 0; i--) if (wins[i] is Page p) { top = p; break; }
                if (ProgressionSetup.Category(top)) return SetupStage.ProgressionCategory;
                if (ProgressionSetup.Roster(top)) return SetupStage.ProgressionRoster;
                switch (top)
                {
                    case null: return SetupStage.MainMenu;
                    case Page_ScenarioEditor _: return SetupStage.ScenarioEditor;
                    case Page_SelectScenario _: return SetupStage.SelectScenario;
                    case Page_SelectStoryteller _: return SetupStage.Storyteller;
                    case Page_CreateWorldParams _: return LongEventHandler.AnyEventNowOrWaiting ? SetupStage.WorldGenerating : SetupStage.WorldParams;
                    case Page_SelectStartingSite _: return SetupStage.StartingSite;
                    case Page_ChooseIdeoPreset _: return SetupStage.IdeoPreset;
                    case Page_ConfigureIdeo _: return SetupStage.IdeoEditor;
                    case Page_ConfigureStartingPawns _: return SetupStage.StartingPawns;
                    default: return HasGame ? SetupStage.OtherConfigPage : SetupStage.MainMenu;
                }
            }
            catch (Exception e) { RLog.Debug("Editors stage: " + e.Message); return SetupStage.MainMenu; }
        }

        public static SetupStage Stage() => Stage(out _);

        public static bool HasGame => Current.Game != null && Current.Game.InitData != null;
        public static bool HasWorld => Current.Game?.World != null;
        public static List<Pawn> Pawns => Current.Game?.InitData?.startingAndOptionalPawns;
        // Colonists of the setup in progress (a stale Game left behind by Back does not count).
        public static bool HasPawns => (Pawns?.Count ?? 0) > 0 && InConfiguration(Stage());
        public static int StartingCount => Current.Game?.InitData?.startingPawnCount ?? 0;

        // Stages after the scenario pages, where Current.Game belongs to the setup in progress.
        public static bool InConfiguration(SetupStage s) =>
            s == SetupStage.ProgressionCategory || s == SetupStage.ProgressionRoster || s == SetupStage.Storyteller || s == SetupStage.WorldParams || s == SetupStage.StartingSite || s == SetupStage.IdeoPreset ||
            s == SetupStage.IdeoEditor || s == SetupStage.StartingPawns || s == SetupStage.OtherConfigPage;

        public static string StageId(SetupStage s)
        {
            switch (s)
            {
                case SetupStage.ProgressionCategory: return "progression_storyteller_category";
                case SetupStage.ProgressionRoster: return "progression_storyteller_roster";
                case SetupStage.MainMenu: return "main_menu";
                case SetupStage.SelectScenario: return "choose_scenario";
                case SetupStage.ScenarioEditor: return "scenario_editor";
                case SetupStage.Storyteller: return "choose_storyteller";
                case SetupStage.WorldParams: return "world_settings";
                case SetupStage.WorldGenerating: return "world_generating";
                case SetupStage.StartingSite: return "choose_landing_site";
                case SetupStage.IdeoPreset: return "choose_ideoligion";
                case SetupStage.IdeoEditor: return "ideoligion_editor";
                case SetupStage.StartingPawns: return "choose_colonists";
                case SetupStage.OtherConfigPage: return "modded_setup_page";
                case SetupStage.MapInitializing: return "map_generating";
                default: return "in_game";
            }
        }

        public static string StageHint(SetupStage s)
        {
            switch (s)
            {
                case SetupStage.ProgressionCategory: return "Choose a listed category using setup_next_page category=...; this mod inserts an extra page before the vanilla storyteller page.";
                case SetupStage.ProgressionRoster: return "Choose a listed storyteller using setup_next_page storyteller=defName.";
                case SetupStage.MainMenu: return "No new game is being set up. open_screen with screen=new_colony starts one.";
                case SetupStage.SelectScenario: return "The scenario list is open. edit_scenario opens the scenario editor with an editable copy. Storyteller, ideoligion and colonists come on later pages.";
                case SetupStage.ScenarioEditor: return "The scenario editor is open; edit_scenario changes it directly.";
                case SetupStage.Storyteller: return "Storyteller page: set_storyteller works. Scenario items, animals and research can still be changed.";
                case SetupStage.WorldParams: return "World settings page. setup_next_page generates the world (same as the Generate button), then wait_until_ready.";
                case SetupStage.WorldGenerating: return "The world is being generated: call wait_until_ready.";
                case SetupStage.StartingSite: return "Landing site page: choose_start_site picks one (optionally by biome), then setup_next_page.";
                case SetupStage.IdeoPreset: return "Ideoligion page: generate_ideo_from_memes creates a custom ideoligion and opens the editor.";
                case SetupStage.IdeoEditor: return "Ideoligion editor: edit_ideo and generate_ideo_from_memes work.";
                case SetupStage.StartingPawns: return "Colonist page: edit_starting_pawn, reroll_starting_pawn, swap_starting_pawns" + (ModsConfig.BiotechActive ? ", apply_xenotype" : "") + " and set_starting_pawn_count work" + (ModsConfig.IdeologyActive ? "; edit_ideo still changes the ideoligion" : "") + ".";
                case SetupStage.OtherConfigPage: return "A modded setup page is open; starting colonists can still be edited.";
                case SetupStage.MapInitializing: return "The map is being generated; the game is starting.";
                default: return "A game is running; the new-game editors are closed.";
            }
        }

        // Common preconditions. mutating: also refuses in tutorial mode and while a question window is open.
        public static bool CheckReady(bool mutating, out string error)
        {
            error = null;
            try
            {
                if (Current.ProgramState == ProgramState.Playing) { error = "The game has already started; new-game setup can no longer be changed."; return false; }
                if (Current.ProgramState != ProgramState.Entry) { error = "The game is loading or generating the map; try again when it has finished."; return false; }
                if (LongEventHandler.AnyEventNowOrWaiting) { error = "The game is busy (generating the world or loading). Try again in a moment."; return false; }
                if (!mutating) return true;
                if (TutorSystem.TutorialMode) { error = "Tutorial mode is active; Rimling does not change the setup during the tutorial."; return false; }
                if (Find.WindowStack?.WindowOfType<Dialog_MessageBox>() != null) { error = "A question window is open in the game. Ask the player to answer it first, then try again."; return false; }
                return true;
            }
            catch (Exception e) { error = "Could not check the game state: " + e.Message; return false; }
        }

        static readonly Type[] IdeoDialogs =
        {
            typeof(Dialog_ChooseMemes), typeof(Dialog_ChooseIdeoSymbols), typeof(Dialog_EditIdeoDescription),
            typeof(Dialog_EditPrecept), typeof(Dialog_EditIdeoStyleItems), typeof(Dialog_EditDeity)
        };
        static readonly Type[] PawnDialogs = { typeof(Dialog_CreateXenotype), typeof(Dialog_SelectXenotypeIcon) };

        // Closes the float menu and dialogs that hold copies of what we are about to edit (they would
        // overwrite our change on accept, research §6). Returns the window titles that were closed.
        public static List<string> CloseTransient(bool ideoDialogs, bool pawnDialogs)
        {
            var closed = new List<string>();
            try
            {
                var ws = Find.WindowStack;
                if (ws == null) return closed;
                var fm = ws.FloatMenu;
                if (fm != null) { ws.TryRemove(fm, false); }
                foreach (var w in ws.Windows.ToList())
                {
                    var t = w.GetType();
                    bool hit = (ideoDialogs && IdeoDialogs.Any(x => x.IsAssignableFrom(t))) || (pawnDialogs && PawnDialogs.Any(x => x.IsAssignableFrom(t)));
                    if (!hit) continue;
                    ws.TryRemove(w, false);
                    closed.Add(t.Name);
                }
            }
            catch (Exception e) { RLog.Debug("Editors close transient: " + e.Message); }
            return closed;
        }

        // A text field that has keyboard focus can re-show its old value (research §6); unfocus next OnGUI.
        public static void RequestUnfocus() => EditorUnfocusPatch.Pending = true;

        public static void RefreshPawn(Pawn p)
        {
            if (p == null) return;
            try { p.Drawer?.renderer?.SetAllGraphicsDirty(); } catch { }
            try { PortraitsCache.SetDirty(p); } catch { }
            try { GlobalTextureAtlasManager.TryMarkPawnFrameSetDirty(p); } catch { }
        }

        // Shows the edited pawn on the colonist page so the player sees the change.
        public static void ShowPawnOnPage(Pawn p)
        {
            try { Find.WindowStack?.WindowOfType<Page_ConfigureStartingPawns>()?.SelectPawn(p); } catch { }
        }

        // For undo closures: they may run much later, after the player moved on.
        public static void EnsureStillInSetup(bool needGame = true)
        {
            if (Current.ProgramState != ProgramState.Entry || LongEventHandler.AnyEventNowOrWaiting || (needGame && !HasGame))
                throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoTooLate"));
        }
    }
}
