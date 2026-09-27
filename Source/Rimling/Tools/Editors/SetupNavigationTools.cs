using System;
using System.Collections.Generic;
using System.Reflection;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Rimling.Tools.Editors
{
    // Lets Rimling walk the new-game setup like the player's Next/Back buttons do, and pick a landing site.
    // Uses the pages' own CanDoNext/DoNext/DoBack so all vanilla checks and side effects apply.
    [RimlingToolProvider]
    public static class SetupNavigationTools
    {
        static readonly MethodInfo CanDoNextM = typeof(Page).GetMethod("CanDoNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        static readonly MethodInfo DoNextM = typeof(Page).GetMethod("DoNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        static readonly HarmonyLib.AccessTools.FieldRef<Page_ScenarioEditor, bool> NeedsSave = SafeRef();
        static HarmonyLib.AccessTools.FieldRef<Page_ScenarioEditor, bool> SafeRef()
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<Page_ScenarioEditor, bool>("needsSave"); } catch { return null; }
        }
        static readonly MethodInfo DoBackM = typeof(Page).GetMethod("DoBack", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "setup_next_page",
                Description = "Press 'Next' on the current new-game setup page (scenario → storyteller → world → landing site → ideoligion → colonists → start). " +
                              "On the world page this is the 'Generate' button (generates the world); on the colonist page it is 'Start' and STARTS the game. " +
                              "The page's own checks run first; if something is missing the reason is returned. " +
                              "Progression Storytellers: category or storyteller selects the option listed by get_setup_state. World generation takes a while: call get_setup_state afterwards.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'category':{'type':'string'},'storyteller':{'type':'string'}}}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true, Category = "editor",
                Execute = (ctx, a) => { PreGame.Stage(out var page); var result = ProgressionSetup.Navigate(page, a); return result ?? Navigate(true); },
                Preview = (ctx, a) => PreviewNav(true)
            });
            Kit.Reg(new ToolDef
            {
                Name = "setup_previous_page",
                Description = "Press 'Back' on the current new-game setup page.",
                ParametersSchema = Kit.J("{'type':'object','properties':{}}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true, Category = "editor",
                Execute = (ctx, a) => Navigate(false),
                Preview = (ctx, a) => PreviewNav(false)
            });
            Kit.Reg(new ToolDef
            {
                Name = "wait_until_ready",
                Description = "Wait (up to max_seconds, default 45, max 90) until the game finished generating/loading (e.g. world generation after the world page, map generation after starting). " +
                              "Returns the current setup/screen state. Use after setup_next_page when the game is busy.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'max_seconds':{'type':'integer'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false, Category = "editor",
                ExecuteWorker = WaitUntilReady
            });
            Kit.Reg(new ToolDef
            {
                Name = "choose_start_site",
                Description = "On the landing-site page: select where the colony starts. biome (BiomeDef defName or label, e.g. TemperateForest, AridShrubland, BorealForest, Tundra, Desert) is optional; " +
                              "without it a random good site is chosen. The camera jumps there; the player can still change it. Then call setup_next_page.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'biome':{'type':'string'}}}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true, Category = "editor",
                Execute = ChooseSite,
                Preview = (ctx, a) =>
                {
                    var b = a.GetString("biome");
                    return string.IsNullOrWhiteSpace(b) ? Kit.T("Rimling.Editors.Nav.SiteRandom") : Kit.T("Rimling.Editors.Nav.SiteBiome", b);
                }
            });
        }

        static ToolResult WaitUntilReady(ToolContext ctx, JsonValue a)
        {
            int max = Math.Max(1, Math.Min(90, a.GetInt("max_seconds", 45)));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool busy = true;
            while (sw.Elapsed.TotalSeconds < max)
            {
                try { busy = RimlingMainThread.Run(() => LongEventHandler.AnyEventNowOrWaiting, 5000); } catch { busy = true; }
                if (!busy) break;
                System.Threading.Thread.Sleep(500);
            }
            if (busy) return ToolResult.Success("Still busy after " + max + " s. Wait again or tell the player it takes a moment.");
            System.Threading.Thread.Sleep(300);   // let the next page open
            string state = "";
            try
            {
                state = RimlingMainThread.Run(() =>
                {
                    var st = PreGame.Stage(out var top);
                    return top != null ? "Ready. Setup page: " + PreGame.StageId(st) + ". " + PreGame.StageHint(st) : "Ready. Screen: " + ToolRegistry.CurrentScope();
                }, 5000);
            }
            catch { state = "Ready."; }
            return ToolResult.Success(state + " (waited " + ((int)sw.Elapsed.TotalSeconds) + " s)");
        }

        static PlanetTile lastChosenSite = PlanetTile.Invalid;
        static World lastChosenWorld;   // the site only counts for the world it was chosen on

        static Page TopPage(out string error)
        {
            error = null;
            if (LongEventHandler.AnyEventNowOrWaiting) { error = "The game is busy (generating/loading). Try again in a moment."; return null; }
            PreGame.Stage(out var top);
            if (top == null) error = "No new-game setup page is open.";
            return top;
        }

        static string PreviewNav(bool next)
        {
            var p = TopPage(out var err);
            if (p == null) return Kit.Blocked(err);
            string title = PageLabel(p);
            return Kit.T(next ? "Rimling.Editors.Nav.Next" : "Rimling.Editors.Nav.Back", title);
        }

        static string PageLabel(Page p)
        {
            try { var t = p.PageTitle; if (!string.IsNullOrEmpty(t)) return t; } catch { }
            return p.GetType().Name;
        }

        static ToolResult Navigate(bool next)
        {
            var p = TopPage(out var err);
            if (p == null) return ToolResult.Fail("unavailable", err);
            string from = PageLabel(p);
            try
            {
                if (next)
                {
                    if (CanDoNextM == null || DoNextM == null) return ToolResult.Fail("unavailable", "Page navigation is not available in this game version.");
                    // An edited scenario would ask "save it first?" in a dialog; the tool continues without saving a
                    // scenario file (the edited copy is still used for this game), like answering "No".
                    // The world selector sometimes drops a programmatic selection (e.g. after a click elsewhere);
                    // re-apply the site Rimling chose so Next does not fail with "Please select a site".
                    if (p is Page_SelectStartingSite && lastChosenSite.Valid && Find.World != null && ReferenceEquals(Find.World, lastChosenWorld) && Find.WorldInterface != null && !((PlanetTile)Find.WorldInterface.SelectedTile).Valid)
                    { try { Find.WorldInterface.SelectedTile = lastChosenSite; } catch { } }
                    if (p is Page_ScenarioEditor && NeedsSave != null) { try { NeedsSave(p as Page_ScenarioEditor) = false; } catch { } }
                    // CanDoNext shows the page's own message when something is missing; collect it for the model.
                    bool ok = (bool)CanDoNextM.Invoke(p, null);
                    bool generating = false; try { generating = LongEventHandler.AnyEventNowOrWaiting; } catch { }
                    // Some pages (world settings) start a long event inside CanDoNext and continue on their own.
                    if (!ok && generating) return ToolResult.Success("'" + from + "' started generating (this takes a while). Call wait_until_ready next.").WithChange(Kit.T("Rimling.Editors.Nav.Next", from));
                    if (!ok) return ToolResult.Fail("failed", "The page '" + from + "' is not ready for Next" + LastMessageSuffix() + ".");
                    DoNextM.Invoke(p, null);
                }
                else
                {
                    if (DoBackM == null) return ToolResult.Fail("unavailable", "Page navigation is not available in this game version.");
                    DoBackM.Invoke(p, null);
                }
            }
            catch (TargetInvocationException e) { return ToolResult.Fail("failed", "Navigation failed: " + (e.InnerException ?? e).Message); }
            bool longEvent = false; try { longEvent = LongEventHandler.AnyEventNowOrWaiting; } catch { }
            var r = ToolResult.Success((next ? "Pressed Next on '" : "Pressed Back on '") + from + "'. " +
                (longEvent ? "The game is now generating (this takes a while): call wait_until_ready next." : "Call get_setup_state to see the new page."));
            r.Changes.Add(Kit.T(next ? "Rimling.Editors.Nav.Next" : "Rimling.Editors.Nav.Back", from));
            return r;
        }

        static readonly HarmonyLib.AccessTools.FieldRef<List<Message>> LiveMessages = SafeMsgRef();
        static HarmonyLib.AccessTools.FieldRef<List<Message>> SafeMsgRef()
        {
            try { return HarmonyLib.AccessTools.StaticFieldRefAccess<List<Message>>(HarmonyLib.AccessTools.Field(typeof(Messages), "liveMessages")); } catch { return null; }
        }

        // The page reports why it refused via a screen message; hand that text to the model.
        static string LastMessageSuffix()
        {
            try
            {
                var list = LiveMessages?.Invoke();
                if (list != null && list.Count > 0) return ": \"" + list[list.Count - 1].text + "\"";
            }
            catch { }
            return " (see the message on screen)";
        }

        static ToolResult ChooseSite(ToolContext ctx, JsonValue a)
        {
            PreGame.Stage(out var top);
            if (!(top is Page_SelectStartingSite)) return ToolResult.Fail("wrong_scope", "The landing site is chosen on the landing-site page (after world generation).");
            if (Find.World == null || Find.WorldInterface == null) return ToolResult.Fail("unavailable", "The world is not ready yet.");
            string bq = a.GetString("biome");
            BiomeDef biome = null;
            if (!string.IsNullOrWhiteSpace(bq))
            {
                biome = Kit.FindDef<BiomeDef>(bq, "biome", out var berr);
                if (biome == null) return ToolResult.Fail("not_found", berr);
            }
            PlanetTile found = PlanetTile.Invalid;
            for (int i = 0; i < (biome == null ? 1 : 400); i++)
            {
                PlanetTile t;
                try { t = TileFinder.RandomStartingTile(); } catch { t = PlanetTile.Invalid; }
                if (!t.Valid) continue;
                if (biome != null && GameCompat.PrimaryBiome(Find.WorldGrid[t]) != biome) continue;
                if (!TileFinder.IsValidTileForNewSettlement(t, null)) continue;
                found = t; break;
            }
            if (!found.Valid) return ToolResult.Fail("not_found", biome == null ? "No valid landing site found." : "No valid landing site with biome '" + biome.label + "' found on this world. Try another biome or no biome.");
            var old = Find.WorldInterface.SelectedTile;
            Find.WorldInterface.SelectedTile = found;
            lastChosenSite = found;
            lastChosenWorld = Find.World;
            try { Find.WorldCameraDriver?.JumpTo(found); } catch { }
            var tile = Find.WorldGrid[found];
            string desc = (GameCompat.PrimaryBiome(tile)?.LabelCap.ToString() ?? "?");
            var r = ToolResult.Success("Selected a landing site: " + desc + ". Call setup_next_page to continue.");
            r.Changes.Add(Kit.T("Rimling.Editors.Nav.SiteChosen", desc));
            r.Undo = () => { try { if (Find.WorldInterface != null) Find.WorldInterface.SelectedTile = old; } catch { } };
            return r;
        }
    }
}
