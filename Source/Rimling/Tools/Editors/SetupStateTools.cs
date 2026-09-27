using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Rimling.Tools.Editors
{
    // get_setup_state (one-call overview of the new game being set up) and open_screen (main-menu navigation).
    [RimlingToolProvider]
    public static class SetupStateTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "get_setup_state",
                Description = "Overview of the new-game setup: which page is open and what can be changed there, the scenario (name and parts), storyteller and difficulty, world settings, " +
                              "landing site, ideoligion summary and the colonists (index, name, age, xenotype, traits, skills with passions, backstories, starting or optional). " +
                              "Call this first when the player is in the main menu or setting up a new game.",
                ParametersSchema = Kit.J("{'type':'object','properties':{}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.MainMenu | ToolScope.PreGame, Mutates = false,
                Execute = GetState
            });
            Kit.Reg(new ToolDef
            {
                Name = "open_screen",
                Description = "Open a main-menu screen like the menu buttons do: new_colony (scenario selection, the start of a new game), load_game (saved games), options, mods (mod manager, main menu only), main_menu (discard unsaved progress, requires confirm_exit=true; never allowed for autopilot).",
                ParametersSchema = Kit.J("{'type':'object','properties':{'screen':{'type':'string','enum':['new_colony','load_game','options','mods','main_menu']},'confirm_exit':{'type':'boolean'}},'required':['screen']}"),
                Tier = ToolTier.Help, Scope = ToolScope.Any, Mutates = true,
                Preview = (ctx, a) => Kit.Norm(a.GetString("screen")) == "mainmenu" ? "Rimling.Auto3.MainMenuPreview".Translate().Resolve() : Kit.T("Rimling.Editors.Nav.Next", a.GetString("screen", "")),
                Execute = OpenScreen
            });
        }

        // ---------- get_setup_state ----------
        static ToolResult GetState(ToolContext ctx, JsonValue a)
        {
            var stage = PreGame.Stage(out var top);
            var o = JsonValue.NewObject().Set("screen", PreGame.StageId(stage)).Set("hint", PreGame.StageHint(stage));
            if (ProgressionSetup.Category(top) || ProgressionSetup.Roster(top)) o["progression"] = ProgressionSetup.Describe(top);
            try { if (top != null && !string.IsNullOrEmpty(top.PageTitle)) o.Set("page_title", top.PageTitle); } catch { }
            var dlc = new List<string>();
            if (ModsConfig.RoyaltyActive) dlc.Add("Royalty");
            if (ModsConfig.IdeologyActive) dlc.Add("Ideology");
            if (ModsConfig.BiotechActive) dlc.Add("Biotech");
#if RW15_OR_NEWER
            if (ModsConfig.AnomalyActive) dlc.Add("Anomaly");
#endif
#if RW16
            if (ModsConfig.OdysseyActive) dlc.Add("Odyssey");
#endif
            o["dlc"] = Kit.StrArr(dlc);

            if (!PreGame.CheckReady(false, out var busy))
            {
                o.Set("busy", busy);
                return ToolResult.Success(busy, o);
            }
            if (stage == SetupStage.MainMenu)
                return ToolResult.Success("Main menu; no new game is being set up. open_screen new_colony starts the setup.", o);

            var t = ScenarioOps.Locate(out _);
            if (t != null)
            {
                var s = JsonValue.NewObject().Set("name", t.Scen.name ?? "").Set("where", t.Source);
                var fac = EditorAccess.FactionOf(t.Scen);
                if (fac != null) s.Set("player_faction", fac.label);
                var parts = ScenarioOps.Parts(t.Scen);
                s["parts"] = Kit.StrArr(parts.Where(p => p?.def != null).Select(p => ScenarioOps.PartText(t.Scen, p)));
                o["scenario"] = s;
            }

            var teller = Storyteller(stage, top);
            if (teller != null) o["storyteller"] = teller;
            var world = World(top);
            if (world != null) o["world"] = world;
            var site = Site();
            if (site != null) o["landing_site"] = site;

            if (ModsConfig.IdeologyActive && PreGame.HasWorld && PreGame.InConfiguration(stage))
            {
                var ideo = IdeoOps.Locate(out var where, out _);
                if (ideo != null && !IdeoOps.IsClassic(ideo))
                {
                    var sum = IdeoOps.Summary(ideo, false);
                    sum.Set("where", where);
                    o["ideoligion"] = sum;
                }
                else if (ideo != null) o.Set("ideoligion", stage == SetupStage.IdeoPreset ? "not chosen yet (the player is on the ideoligion page)" : "classic (no memes)");
            }

            int pawnCount = 0;
            if (PreGame.HasPawns)
            {
                var pawns = PreGame.Pawns;
                pawnCount = pawns.Count;
                int sc = PreGame.StartingCount;
                o.Set("starting_count", sc);
                var arr = JsonValue.NewArray();
                for (int i = 0; i < pawns.Count; i++) arr.Add(PawnDescriber.Compact(pawns[i], i, sc));
                o["colonists"] = arr;
                var blockers = StartingPawnOps.StartBlockers();
                if (blockers.Count > 0) o["start_blockers"] = Kit.StrArr(blockers);
            }
            return ToolResult.Success("New-game setup, screen " + PreGame.StageId(stage) + (t != null ? ", scenario '" + t.Scen.name + "'" : "") + (pawnCount > 0 ? ", " + pawnCount + " colonists" : "") + ".", o);
        }

        static JsonValue Storyteller(SetupStage stage, Page top)
        {
            try
            {
                StorytellerDef def = null; DifficultyDef diff = null;
                if (top is Page_SelectStoryteller page && EditorAccess.PageStoryteller != null)
                {
                    def = EditorAccess.PageStoryteller(page);
                    diff = EditorAccess.PageDifficulty?.Invoke(page);
                }
                else if (PreGame.InConfiguration(stage) && Current.Game?.storyteller?.def != null)
                {
                    def = Current.Game.storyteller.def; diff = Current.Game.storyteller.difficultyDef;
                }
                else return null;
                var o = JsonValue.NewObject().Set("storyteller", def != null ? def.defName : "not chosen").Set("difficulty", diff != null ? diff.defName : "not chosen");
                var init = Find.GameInitData;
                if (init != null) o.Set("save_mode", !init.permadeathChosen ? "not chosen" : init.permadeath ? "commitment" : "reload_anytime");
                return o;
            }
            catch { return null; }
        }

        static JsonValue World(Page top)
        {
            try
            {
                if (top is Page_CreateWorldParams wp && EditorAccess.WorldSeed != null)
                {
                    var o = JsonValue.NewObject().Set("status", "being configured (the player presses Next to generate)");
                    o.Set("seed", EditorAccess.WorldSeed(wp) ?? "");
                    if (EditorAccess.WorldCoverage != null) o.Set("coverage_percent", (int)Math.Round(EditorAccess.WorldCoverage(wp) * 100f));
                    if (EditorAccess.WorldRainfall != null) o.Set("rainfall", EditorAccess.WorldRainfall(wp).ToString());
                    if (EditorAccess.WorldTemperature != null) o.Set("temperature", EditorAccess.WorldTemperature(wp).ToString());
                    if (EditorAccess.WorldPopulation != null) o.Set("population", EditorAccess.WorldPopulation(wp).ToString());
#if RW16
                    if (EditorAccess.WorldLandmarks != null) o.Set("landmarks", EditorAccess.WorldLandmarks(wp).ToString());
#endif
                    o.Set("pollution_percent", (int)Math.Round(wp.pollution * 100f));
                    var facs = EditorAccess.WorldFactions?.Invoke(wp);
                    if (facs != null) o.Set("faction_count", facs.Count);
                    return o;
                }
                if (PreGame.HasWorld && PreGame.InConfiguration(PreGame.Stage()))
                {
                    var info = Current.Game.World.info;
                    var o = JsonValue.NewObject().Set("status", "generated").Set("seed", info.seedString ?? "").Set("coverage_percent", (int)Math.Round(info.planetCoverage * 100f));
                    o.Set("rainfall", info.overallRainfall.ToString()).Set("temperature", info.overallTemperature.ToString()).Set("population", info.overallPopulation.ToString());
#if RW16
                    o.Set("landmarks", info.landmarkDensity.ToString()).Set("pollution_percent", (int)Math.Round(info.pollution * 100f));
#else
                    o.Set("pollution_percent", (int)Math.Round(info.pollution * 100f));
#endif
                    return o;
                }
            }
            catch { }
            return null;
        }

        static JsonValue Site()
        {
            try
            {
                var init = Find.GameInitData;
                if (init == null || !PreGame.HasWorld || !PreGame.InConfiguration(PreGame.Stage())) return null;
                var o = JsonValue.NewObject();
                PlanetTile tile = init.startingTile;
                if (tile.Valid)
                {
                    o.Set("tile", tile.tileId);
                    var biome = GameCompat.PrimaryBiome(Find.WorldGrid[tile]);
                    if (biome != null) o.Set("biome", biome.label);
                }
                else o.Set("tile", "not chosen");
                o.Set("map_size", init.mapSize);
                o.Set("season", init.startingSeason.ToString());
                return o;
            }
            catch { return null; }
        }

        // ---------- open_screen ----------
        static ToolResult OpenScreen(ToolContext ctx, JsonValue a)
        {
            var screen = Kit.Norm(a.GetString("screen"));
            if (screen == "mainmenu")
            {
                if (ctx.Caller == ToolCaller.Autopilot || ctx.Turn?.Caller == ToolCaller.Autopilot)
                    return ToolResult.Fail("not_allowed", "Autopilot must not escape a game by returning to the menu.");
                if (!a.GetBool("confirm_exit")) return ToolResult.Fail("invalid_args", "Set confirm_exit=true only after the player requested returning to the main menu and accepts losing unsaved progress.");
                if (ToolRegistry.GameBusy()) return ToolResult.Fail("unavailable", "Wait until loading/saving finishes.");
                RimlingMainThread.Enqueue(() =>
                {
                    RimlingMod.Settings.mode = CompanionMode.OnDemand;
                    var brain = Rimling.Brain.BrainModule.Service;
                    brain?.Modes.StopTemporary(Rimling.Brain.TempStop.Player, null); brain?.Cancel();
                    GenScene.GoToMainMenu();
                });
                var result = ToolResult.Success("Return to main menu queued; unsaved progress will be discarded.")
                    .WithChange("Rimling.Auto3.MainMenuChanged".Translate().Resolve());
                result.Status = "accepted"; return result;
            }
            if (Current.ProgramState != ProgramState.Entry) return ToolResult.Fail("unavailable", "open_screen works in the main menu; a game is running.");
            if (LongEventHandler.AnyEventNowOrWaiting) return ToolResult.Fail("unavailable", "The game is busy; try again in a moment.");
            var stage = PreGame.Stage();
            Window win = null; string what = null, key = null;
            switch (screen)
            {
                case "newcolony": case "newgame": case "new":
                    if (stage != SetupStage.MainMenu) return ToolResult.Fail("unavailable", "A new game is already being set up (screen " + PreGame.StageId(stage) + ").");
                    what = "the scenario selection (new colony)"; key = "Rimling.Editors.Open.NewColony";
                    if (!ctx.DryRun) win = new Page_SelectScenario();
                    break;
                case "loadgame": case "load":
                    if (!GenFilePaths.AllSavedGameFiles.Any()) return ToolResult.Fail("unavailable", "There are no saved games yet.");
                    what = "the load game list"; key = "Rimling.Editors.Open.LoadGame";
                    if (!ctx.DryRun) win = new Dialog_SaveFileList_Load();
                    break;
                case "options": case "settings":
                    what = "the game options"; key = "Rimling.Editors.Open.Options";
                    if (!ctx.DryRun) win = new Dialog_Options();
                    break;
                case "mods": case "modsconfig":
                    if (stage != SetupStage.MainMenu) return ToolResult.Fail("unavailable", "The mod manager can only be opened from the main menu, not during new-game setup.");
                    what = "the mod manager"; key = "Rimling.Editors.Open.Mods";
                    if (!ctx.DryRun) win = new Page_ModsConfig();
                    break;
                default:
                    return ToolResult.Fail("invalid_args", "screen must be new_colony, load_game, options or mods.");
            }
            if (ctx.DryRun) return ToolResult.Success(Kit.T(key));
            try { Find.WindowStack.Add(win); }
            catch (Exception e) { RLog.Exception("open_screen", e); return ToolResult.Fail("failed", "Could not open " + what + ": " + e.Message); }
            return ToolResult.Success("Opened " + what + ".");
        }
    }
}
