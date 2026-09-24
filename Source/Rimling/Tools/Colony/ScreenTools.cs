using System;
using System.Collections.Generic;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_screen: where is the player right now (menu / new-game setup / map / world), which windows are open,
    // what is selected, is the game paused. Works everywhere (Scope Any) and never touches game state.
    [RimlingToolProvider]
    public static class ScreenTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_screen",
                Category = ReadCategory,
                Description = "Tell me what the player is looking at right now: main menu, new-game setup page, colony map or world map; open windows (type + title), " +
                              "the open main tab, what is selected, whether a map is loaded, pause state and game speed. Cheap; call it first when unsure where the player is.",
                ParametersSchema = Schema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Execute = (ctx, a) => GetScreen()
            });
        }

        static ToolResult GetScreen()
        {
            var o = JsonValue.NewObject();
            var state = Current.ProgramState;
            o.Set("programState", state.ToString());
            ToolScope scope = ToolRegistry.CurrentScope();
            o.Set("scope", scope.ToString());

            string screen = "main_menu";
            Page topPage = null;
            var windows = JsonValue.NewArray();
            try
            {
                var ws = Find.WindowStack;
                if (ws != null)
                {
                    int n = 0;
                    for (int i = ws.Count - 1; i >= 0; i--)
                    {
                        var w = ws[i];
                        if (w == null || w is ImmediateWindow) continue;
                        if (topPage == null && w is Page pg) topPage = pg;
                        if (n++ >= 12) continue;
                        var wo = JsonValue.NewObject().Set("type", w.GetType().Name);
                        string title = null;
                        try { title = (w as Page)?.PageTitle; } catch { }
                        if (string.IsNullOrEmpty(title)) title = w.optionalTitle;
                        if (!string.IsNullOrEmpty(title)) wo.Set("title", Strip(title));
                        if (w.forcePause) wo.Set("pausesGame", true);
                        windows.Add(wo);
                    }
                }
            }
            catch (Exception e) { LogOnce("get_screen windows", e); }
            o["windows"] = windows;

            if (topPage != null)
            {
                var po = JsonValue.NewObject().Set("type", topPage.GetType().Name);
                try { if (!string.IsNullOrEmpty(topPage.PageTitle)) po.Set("title", Strip(topPage.PageTitle)); } catch { }
                int step = 1;
                try { for (var p = topPage.prev; p != null && step < 20; p = p.prev) step++; } catch { }
                po.Set("step", step);
                o["page"] = po;
            }

            bool playing = state == ProgramState.Playing && Current.Game != null;
            if (!playing)
            {
                screen = topPage != null || scope == ToolScope.PreGame ? "new_game_setup" : (state == ProgramState.Entry ? "main_menu" : "loading");
                o.Set("screen", screen);
                o.Set("mapLoaded", false);
                return ToolResult.Success("Screen: " + screen + (topPage != null ? " (page " + topPage.GetType().Name + ")" : "") + ".", o);
            }

            Map map = null;
            try { map = Find.CurrentMap; } catch { }
            bool world = false;
            try { world = GameCompat.WorldSelected; } catch { }
            screen = world || map == null ? "world_map" : "colony_map";
            o.Set("screen", screen);
            o.Set("mapLoaded", map != null);
            if (map != null)
            {
                try
                {
                    var mo = JsonValue.NewObject().Set("id", map.uniqueID).Set("size", map.Size.x + "x" + map.Size.z).Set("isPlayerHome", map.IsPlayerHome);
                    if (map.Parent != null) mo.Set("name", Strip(map.Parent.LabelCap));
                    o["map"] = mo;
                }
                catch { }
                try { o.Set("mapsOpen", Find.Maps.Count); } catch { }
            }

            try
            {
                var tm = Find.TickManager;
                var t = JsonValue.NewObject().Set("paused", tm.Paused).Set("speed", SpeedName(tm.CurTimeSpeed));
                if (GameCompat.ForcePaused(tm)) t.Set("forcePausedByWindow", true);
                o["time"] = t;
            }
            catch { }

            try
            {
                var tab = Find.MainTabsRoot?.OpenTab;
                if (tab != null) o.Set("openTab", tab.defName + " (" + Strip(tab.LabelCap) + ")");
            }
            catch { }

            try
            {
                var sel = JsonValue.NewArray();
                var list = Find.Selector?.SelectedObjectsListForReading;
                if (list != null)
                {
                    for (int i = 0; i < list.Count && i < 8; i++)
                    {
                        var obj = list[i];
                        if (obj is Thing th)
                        {
                            var so = JsonValue.NewObject().Set("id", th.thingIDNumber).Set("label", Label(th)).Set("def", th.def.defName);
                            if (th.Spawned) so["pos"] = Pos(th.Position);
                            sel.Add(so);
                        }
                        else if (obj is Zone z) sel.Add(JsonValue.NewObject().Set("zone", Strip(z.label)).Set("cells", z.CellCount));
                        else if (obj != null) sel.Add(JsonValue.Of(obj.GetType().Name));
                    }
                    if (list.Count > 8) o.Set("selectedMore", list.Count - 8);
                }
                if (sel.Count > 0) o["selected"] = sel;
            }
            catch { }

            try { if (DebugSettings.godMode) o.Set("godMode", true); } catch { }
            try { if (Prefs.DevMode) o.Set("devMode", true); } catch { }

            return ToolResult.Success("Screen: " + screen + (map != null ? ", map loaded" : "") + ".", o);
        }

        public static string SpeedName(TimeSpeed s)
        {
            switch (s)
            {
                case TimeSpeed.Paused: return "paused";
                case TimeSpeed.Normal: return "normal";
                case TimeSpeed.Fast: return "fast";
                case TimeSpeed.Superfast: return "superfast";
                default: return s.ToString().ToLowerInvariant();
            }
        }
    }
}
