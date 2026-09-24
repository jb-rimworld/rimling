using System;
using RimWorld;
using UnityEngine;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Destructive-tier tools: fire_raid, inflict. Both require Settings.allowDestructive (enforced by
    // ToolRegistry itself via the tool's Tier — see ToolRegistry.TierAllowed).
    [RimlingToolProvider]
    public static class DestructiveToolsProvider
    {
        public static void Register()
        {
            RegisterFireRaid();
            RegisterInflict();
        }

        static void RegisterFireRaid()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "fire_raid",
                Category = "cheat",
                Tier = ToolTier.Destructive,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Fire a hostile raid against the colony. All args optional; points defaults to the game's own wealth-scaled 'fair' value for the current colony " +
                              "(a raw number is clamped to a sane band around fair; a small number under 10 is treated as a multiplier of fair). faction/strategy/arrival are defNames (see list_defs faction).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"faction\":{\"type\":\"string\"},\"points\":{\"type\":\"number\"},\"strategy\":{\"type\":\"string\"},\"arrival\":{\"type\":\"string\"}},\"required\":[]}",
                Preview = (ctx, a) =>
                {
                    float fair = ctx.Map != null ? StorytellerUtility.DefaultThreatPointsNow(ctx.Map) : 0f;
                    return "Rimling.Cheats.Preview.FireRaid".Translate().Formatted(a.GetString("faction", "") ?? "…", (int)ChosenPoints(a, fair));
                },
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    var def = IncidentDefOf.RaidEnemy;
                    IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, map);

                    float fair = StorytellerUtility.DefaultThreatPointsNow(map);
                    float chosen = ChosenPoints(a, fair);
                    parms.points = chosen;

                    Faction fac = CheatCommon.FindFaction(a.GetString("faction", null)) ?? Find.FactionManager.RandomEnemyFaction();
                    if (fac != null) parms.faction = fac;
                    var strat = CheatCommon.Def<RaidStrategyDef>(a.GetString("strategy", null));
                    if (strat != null) parms.raidStrategy = strat;
                    var arr = CheatCommon.Def<PawnsArrivalModeDef>(a.GetString("arrival", null));
                    if (arr != null) parms.raidArrivalMode = arr;
                    parms.forced = true;

                    bool ok = def.Worker.TryExecute(parms);
                    if (!ok) return ToolResult.Fail("failed", "Raid could not execute (the game's own raid worker refused — try a different faction/strategy).");
                    var r = ToolResult.Success($"Raid fired: {fac?.Name ?? "?"} @ {(int)parms.points} pts (fair={(int)fair}, ×{(fair > 0f ? parms.points / fair : 1f):0.00}).",
                        JsonValue.NewObject().Set("points", parms.points).Set("fairPoints", fair));
                    r.Changes.Add("raid " + (fac?.Name ?? "?") + " @" + (int)parms.points);
                    return r;
                }
            });
        }

        static float ChosenPoints(JsonValue a, float fair)
        {
            if (!a.Has("points")) return fair > 0f ? fair : 200f;
            float requested = (float)a.GetDouble("points");
            float chosen = requested < 10f && fair > 0f ? requested * fair : requested;
            if (fair > 0f) chosen = Mathf.Clamp(chosen, fair * 0.5f, fair * 2f);
            return Mathf.Max(35f, chosen);
        }

        static void RegisterInflict()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "inflict",
                Category = "cheat",
                Tier = ToolTier.Destructive,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Inflict a disease (HediffDef) or force a mental break (MentalStateDef) on one or more colonists (see list_defs disease/mental_state). " +
                              "target: 'random'|'all'|'worst' (lowest health), or an exact/partial colonist name — an unmatched name is an error listing real names, never a silent random pick.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\"},\"hediffOrState\":{\"type\":\"string\"},\"severity\":{\"type\":\"number\"}},\"required\":[\"hediffOrState\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.Inflict".Translate().Formatted(a.GetString("hediffOrState", "") ?? "?", a.GetString("target", "random") ?? "random"),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string name = a.GetString("hediffOrState", null) ?? a.GetString("defName", null);
                    if (string.IsNullOrEmpty(name)) return ToolResult.Fail("invalid_args", "hediffOrState is required.");
                    var hd = CheatCommon.Def<HediffDef>(name);
                    var ms = hd == null ? CheatCommon.Def<MentalStateDef>(name) : null;
                    if (hd == null && ms == null) return ToolResult.Fail("not_found", "No such HediffDef or MentalStateDef: " + name + " (use list_defs disease/mental_state).");

                    var targets = PawnResolver.SelectTargets(map, a.GetString("target", "random"), out var err);
                    if (targets.Count == 0) return ToolResult.Fail(err != null ? "not_found" : "unavailable", err ?? "No valid target pawns.");

                    float severity = a.Has("severity") ? (float)a.GetDouble("severity") : -1f;
                    int n = 0;
                    foreach (var p in targets)
                    {
                        try
                        {
                            if (hd != null)
                            {
                                var h = HediffMaker.MakeHediff(hd, p);
                                if (severity > 0) h.Severity = severity;
                                p.health.AddHediff(h);
                                n++;
                            }
                            else if (ms != null)
                            {
                                if (p.mindState.mentalStateHandler.TryStartMentalState(ms, forced: true, forceWake: true)) n++;
                            }
                        }
                        catch (Exception e) { RLog.Exception("inflict", e); }
                    }
                    if (n == 0) return ToolResult.Fail("failed", "Could not inflict '" + name + "' on anyone.");
                    return ToolResult.Success($"Inflicted '{name}' on {n} pawn(s).").WithChange("inflict:" + name + " x" + n);
                }
            });
        }
    }
}
