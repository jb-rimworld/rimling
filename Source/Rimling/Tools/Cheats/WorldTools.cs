using System;
using System.Collections.Generic;
using UnityEngine;
using RimWorld;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Cheat-tier tools that change the world around the colony: fire_incident, start_condition, set_weather.
    // fire_incident/start_condition step up to Destructive when the specific thing requested is clearly
    // harmful; everything else stays Cheat. Real incidents create their own letters via their IncidentWorker
    // (we never add a second one on top).
    [RimlingToolProvider]
    public static class WorldToolsProvider
    {
        // Conservative, illustrative list of vanilla GameConditionDefs that are unambiguously harmful.
        // Anything not on this list (including most DLC/mod conditions) defaults to Cheat, per the brief.
        static readonly HashSet<string> HarmfulConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ToxicFallout", "VolcanicWinter", "Flashstorm", "PsychicDrone", "SolarFlare",
            "HeatWave", "ColdSnap", "PollutedRain", "NoxiousHaze"
        };

        public static void Register()
        {
            RegisterFireIncident();
            RegisterStartCondition();
            RegisterSetWeather();
        }

        static void RegisterFireIncident()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "fire_incident",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Fire any IncidentDef by defName (see list_defs incident). Incidents in the ThreatBig/ThreatSmall categories need the Destructive permission; " +
                              "everything else (quests, trade, weather-ish flavor incidents, positive events…) only needs Cheat. The incident's own logic decides whether to send a letter.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"},\"points\":{\"type\":\"number\"},\"faction\":{\"type\":\"string\"}},\"required\":[\"defName\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.FireIncident".Translate().Formatted(a.GetString("defName", "") ?? "?"),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    string name = a.GetString("defName", null);
                    var def = CheatCommon.Def<IncidentDef>(name);
                    if (def == null) return ToolResult.Fail("not_found", "No such IncidentDef: " + name + " (use list_defs incident).");

                    if (def.category == IncidentCategoryDefOf.ThreatBig || def.category == IncidentCategoryDefOf.ThreatSmall)
                        if (!ToolRegistry.TierAllowed(ToolTier.Destructive, out var why)) return ToolResult.Fail("forbidden", why);

                    IIncidentTarget target = (IIncidentTarget)map ?? Find.World;
                    IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, target);
                    if (a.Has("points")) parms.points = (float)a.GetDouble("points");
                    var fac = CheatCommon.FindFaction(a.GetString("faction", null));
                    if (fac != null) parms.faction = fac;
                    parms.forced = true;
                    bool ok = def.Worker.TryExecute(parms);
                    return ok ? ToolResult.Success("Incident fired: " + def.defName + ".").WithChange("incident:" + def.defName)
                              : ToolResult.Fail("failed", "Incident refused to fire: " + def.defName + " (conditions on the current map/world may not allow it right now).");
                }
            });
        }

        static void RegisterStartCondition()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "start_condition",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Start a world/map GameConditionDef for a while (see list_defs game_condition). Clearly harmful conditions (toxic fallout, volcanic winter, " +
                              "flashstorms, psychic drones, heat waves, cold snaps…) need the Destructive permission; milder/cosmetic ones only need Cheat.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"},\"durationHours\":{\"type\":\"number\"}},\"required\":[\"defName\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.StartCondition".Translate().Formatted(a.GetString("defName", "") ?? "?", a.GetDouble("durationHours", 24)),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string name = a.GetString("defName", null);
                    var def = CheatCommon.Def<GameConditionDef>(name);
                    if (def == null) return ToolResult.Fail("not_found", "No such GameConditionDef: " + name + " (use list_defs game_condition).");

                    if (HarmfulConditions.Contains(def.defName))
                        if (!ToolRegistry.TierAllowed(ToolTier.Destructive, out var why)) return ToolResult.Fail("forbidden", why);

                    int ticks = a.Has("durationHours") ? Mathf.RoundToInt((float)a.GetDouble("durationHours") * 2500f) : 60000;
                    ticks = Mathf.Clamp(ticks, 2500, 2500 * 24 * 30); // 1h .. 30 days
                    GameCondition cond;
                    try { cond = GameConditionMaker.MakeCondition(def, ticks); map.gameConditionManager.RegisterCondition(cond); }
                    catch (Exception e) { return ToolResult.Fail("failed", "Could not start condition: " + e.Message); }
                    return ToolResult.Success("Condition started: " + def.defName + " for " + (ticks / 2500) + "h.").WithChange("condition:" + def.defName);
                }
            });
        }

        static void RegisterSetWeather()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "set_weather",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Change the current map's weather (see list_defs weather). Reversible.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"}},\"required\":[\"defName\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.SetWeather".Translate().Formatted(a.GetString("defName", "") ?? "?"),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    var def = CheatCommon.Def<WeatherDef>(a.GetString("defName", null));
                    if (def == null) return ToolResult.Fail("not_found", "No such WeatherDef: " + a.GetString("defName", "") + " (use list_defs weather).");

                    var old = map.weatherManager.curWeather;
                    if (old == def) return ToolResult.Success("Weather is already " + def.label + ".");
                    map.weatherManager.TransitionTo(def);
                    CheatCommon.Note("Rimling.Cheats.Msg.WeatherChanged".Translate().Formatted(def.label));

                    var mapRef = map;
                    return ToolResult.Success("Weather -> " + def.label + ".")
                        .WithChange("weather:" + def.defName)
                        .WithUndo(() => { if (mapRef != null && !mapRef.Disposed) mapRef.weatherManager.TransitionTo(old); },
                                  "Rimling.Cheats.Undo.SetWeather".Translate().Formatted(old.label));
                }
            });
        }
    }
}
