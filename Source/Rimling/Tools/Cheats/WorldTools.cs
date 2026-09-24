using System;
using System.Collections.Generic;
using UnityEngine;
using RimWorld;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Cheat-tier tools that change the world around the colony: fire_incident, start_condition, set_weather.
    // fire_incident/start_condition step up to Destructive unless the specific thing requested is known to be
    // harmless (CheatSafety: harmful is the default), and refuse game-ending effects (Planetkiller) outright.
    // Real incidents create their own letters via their IncidentWorker (we never add a second one on top).
    [RimlingToolProvider]
    public static class WorldToolsProvider
    {
        public static void Register()
        {
            ToolRegistry.EffectiveTierOf = CheatSafety.EffectiveTier;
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
                Description = "Fire any IncidentDef by defName (see list_defs incident). Only clearly harmless incidents (traders, visitors, quests, allies, wanderers joining, " +
                              "resource pods, aurora, psychic soothe…) run with the Cheat permission; everything harmful (raids and other threats, diseases, infestations, " +
                              "toxic fallout, psychic drones, blights, short circuits, flashstorms, volcanic winter…) needs the Destructive permission. " +
                              "Game-ending events are always refused. The incident's own logic decides whether to send a letter.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"},\"points\":{\"type\":\"number\"},\"faction\":{\"type\":\"string\"}},\"required\":[\"defName\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.FireIncident".Translate().Formatted(CheatCommon.LabelFor<IncidentDef>(a.GetString("defName", ""))),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    string name = a.GetString("defName", null);
                    var def = CheatCommon.DefOrLabel<IncidentDef>(name);
                    if (def == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("IncidentDef", name, CheatCommon.Suggest<IncidentDef>(name), "incident"));

                    if (CheatSafety.IsGameOverIncident(def)) return ToolResult.Fail("forbidden", CheatSafety.GameOverRefusal(def.defName));
                    if (!CheatSafety.IsHarmlessIncident(def) && !ToolRegistry.TierAllowed(ToolTier.Destructive, out var why))
                        return ToolResult.Fail("forbidden", def.defName + " is harmful to the colony. " + why);

                    IIncidentTarget target = (IIncidentTarget)map ?? Find.World;
                    IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, target);
                    // The game's own ceiling for threat points; far beyond it an incident can spawn thousands of pawns.
                    if (a.Has("points")) parms.points = Mathf.Clamp((float)a.GetDouble("points"), 1f, StorytellerUtility.GlobalPointsMax);
                    var fac = CheatCommon.FindFaction(a.GetString("faction", null));
                    if (fac != null) parms.faction = fac;
                    parms.forced = true;
                    bool ok = def.Worker.TryExecute(parms);
                    return ok ? ToolResult.Success("Incident fired: " + def.defName + ".").WithChange("Rimling.Cheats.Change.Incident".Translate().Formatted(CheatCommon.LabelCapOf(def)).ToString())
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
                Description = "Start a world/map GameConditionDef for a while (see list_defs game_condition). Only clearly harmless conditions (aurora, psychic soothe, " +
                              "bioluminescent spores, windy weather, climate cycle…) run with the Cheat permission; everything else (toxic fallout, volcanic winter, flashstorms, " +
                              "psychic drones, heat waves, cold snaps, eclipses, solar flares, blood rain…) needs the Destructive permission. Game-ending conditions " +
                              "(planetkiller) are always refused.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"},\"durationHours\":{\"type\":\"number\"}},\"required\":[\"defName\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.StartCondition".Translate().Formatted(CheatCommon.LabelFor<GameConditionDef>(a.GetString("defName", "")), DurationHours(a)),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string name = a.GetString("defName", null);
                    var def = CheatCommon.DefOrLabel<GameConditionDef>(name);
                    if (def == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("GameConditionDef", name, CheatCommon.Suggest<GameConditionDef>(name), "game_condition"));

                    if (CheatSafety.IsGameOverCondition(def)) return ToolResult.Fail("forbidden", CheatSafety.GameOverRefusal(def.defName));
                    if (!CheatSafety.IsHarmlessCondition(def) && !ToolRegistry.TierAllowed(ToolTier.Destructive, out var why))
                        return ToolResult.Fail("forbidden", def.defName + " is harmful to the colony. " + why);

                    int ticks = DurationHours(a) * 2500;
                    GameCondition cond;
                    try { cond = GameConditionMaker.MakeCondition(def, ticks); map.gameConditionManager.RegisterCondition(cond); }
                    catch (Exception e) { return ToolResult.Fail("failed", "Could not start condition: " + e.Message); }
                    return ToolResult.Success("Condition started: " + def.defName + " for " + (ticks / 2500) + "h.")
                        .WithChange("Rimling.Cheats.Change.Condition".Translate().Formatted(CheatCommon.LabelCapOf(def), ticks / 2500).ToString());
                }
            });
        }

        // 1 h .. 30 days, default 24 h.
        static int DurationHours(JsonValue a)
        {
            int h = a.Has("durationHours") ? Mathf.RoundToInt((float)a.GetDouble("durationHours")) : 24;
            return Mathf.Clamp(h, 1, 24 * 30);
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
                Preview = (ctx, a) => "Rimling.Cheats.Preview.SetWeather".Translate().Formatted(CheatCommon.LabelFor<WeatherDef>(a.GetString("defName", ""))),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string name = a.GetString("defName", null);
                    var def = CheatCommon.DefOrLabel<WeatherDef>(name);
                    if (def == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("WeatherDef", name, CheatCommon.Suggest<WeatherDef>(name), "weather"));
                    // Lightning/fire weather (e.g. DryThunderstorm) can burn the colony: needs the Destructive permission.
                    if (!CheatSafety.IsHarmlessWeather(def) && !ToolRegistry.TierAllowed(ToolTier.Destructive, out var dwhy))
                        return ToolResult.Fail("not_allowed", def.label + " can start fires or hurt colonists. " + dwhy);

                    var old = map.weatherManager.curWeather;
                    if (old == def) return ToolResult.Success("Weather is already " + def.label + ".");
                    map.weatherManager.TransitionTo(def);
                    CheatCommon.Note("Rimling.Cheats.Msg.WeatherChanged".Translate().Formatted(def.label));

                    var mapRef = map;
                    return ToolResult.Success("Weather -> " + def.label + ".")
                        .WithChange("Rimling.Cheats.Change.Weather".Translate().Formatted(CheatCommon.LabelCapOf(def)).ToString())
#if RW15_OR_NEWER
                        .WithUndo(() => { if (mapRef != null && !mapRef.Disposed) mapRef.weatherManager.TransitionTo(old); },
#else
                        .WithUndo(() => { if (mapRef != null && Find.Maps.Contains(mapRef)) mapRef.weatherManager.TransitionTo(old); },
#endif
                                  "Rimling.Cheats.Undo.SetWeather".Translate().Formatted(CheatCommon.LabelOf(old)));
                }
            });
        }
    }
}
