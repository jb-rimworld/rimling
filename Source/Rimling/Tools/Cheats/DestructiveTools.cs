using System;
using System.Collections.Generic;
using System.Linq;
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
                              "(a raw number is clamped to a sane band around fair; a small number under 10 is treated as a multiplier of fair). faction/strategy/arrival are defNames (see list_defs faction). Optional seed isolates incident RNG for development comparisons; normal gameplay RNG is restored afterwards.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"faction\":{\"type\":\"string\"},\"points\":{\"type\":\"number\"},\"strategy\":{\"type\":\"string\"},\"arrival\":{\"type\":\"string\"},\"seed\":{\"type\":\"integer\"}},\"required\":[]}",
                Preview = (ctx, a) =>
                {
                    float fair = ctx.Map != null ? StorytellerUtility.DefaultThreatPointsNow(ctx.Map) : 0f;
                    string fname = a.GetString("faction", null);
                    var fac = CheatCommon.FindFaction(fname);
                    string who = fac != null ? fac.Name : (string.IsNullOrEmpty(fname) ? "Rimling.Cheats.Word.RandomEnemy".Translate().ToString() : fname);
                    return "Rimling.Cheats.Preview.FireRaid".Translate().Formatted(who, (int)ChosenPoints(a, fair));
                },
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    var before = new System.Collections.Generic.HashSet<int>(map.mapPawns.AllPawnsSpawned.Select(p => p.thingIDNumber));
                    string rngBefore = AutopilotTelemetry.RandomState();
                    if (a.Has("seed")) Rand.PushState(a.GetInt("seed"));
                    try
                    {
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
                    var spawned = JsonValue.NewArray();
                    foreach (var pawn in map.mapPawns.AllPawnsSpawned.Where(p => !before.Contains(p.thingIDNumber)))
                        spawned.Add(JsonValue.NewObject().Set("id", pawn.thingIDNumber).Set("kind", pawn.kindDef.defName)
                            .Set("weapon", pawn.equipment?.Primary?.def.defName ?? "").Set("x", pawn.Position.x).Set("z", pawn.Position.z));
                    var data = JsonValue.NewObject().Set("points", parms.points).Set("fairPoints", fair).Set("spawned", spawned)
                        .Set("rngBefore", rngBefore).Set("rngAfterIncident", AutopilotTelemetry.RandomState()).Set("seed", a.Has("seed") ? a["seed"] : new JsonValue());
                    SessionLog.Write("raid_spawn", o => o.Set("data", data));
                    var r = ToolResult.Success($"Raid fired: {fac?.Name ?? "?"} @ {(int)parms.points} pts (fair={(int)fair}, ×{(fair > 0f ? parms.points / fair : 1f):0.00}).",
                        data);
                    r.Changes.Add("Rimling.Cheats.Change.Raid".Translate().Formatted(fac?.Name ?? "?", (int)parms.points).ToString());
                    return r;
                    }
                    finally { if (a.Has("seed")) Rand.PopState(); }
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

        static string InflictLabel(string name)
        {
            var hd = CheatCommon.DefOrLabel<HediffDef>(name);
            if (hd != null) return CheatCommon.LabelOf(hd);
            var ms = CheatCommon.DefOrLabel<MentalStateDef>(name);
            if (ms != null) return CheatCommon.LabelOf(ms);
            return string.IsNullOrEmpty(name) ? "?" : name;
        }

        // 'random' | 'all' | 'worst' become words; a name stays a name.
        internal static string TargetText(string target)
        {
            string t = (target ?? "random").Trim();
            string tl = t.ToLowerInvariant();
            if (tl.Length == 0 || tl == "random" || tl == "all" || tl == "worst") return CheatCommon.Word("Rimling.Cheats.Target.", tl.Length == 0 ? "random" : tl);
            return t;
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
                Preview = (ctx, a) => "Rimling.Cheats.Preview.Inflict".Translate().Formatted(InflictLabel(a.GetString("hediffOrState", null) ?? a.GetString("defName", "")), TargetText(a.GetString("target", "random"))),
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string name = a.GetString("hediffOrState", null) ?? a.GetString("defName", null);
                    if (string.IsNullOrEmpty(name)) return ToolResult.Fail("invalid_args", "hediffOrState is required.");
                    var hd = CheatCommon.DefOrLabel<HediffDef>(name);
                    var ms = hd == null ? CheatCommon.DefOrLabel<MentalStateDef>(name) : null;
                    if (hd == null && ms == null)
                    {
                        string sug = CheatCommon.Suggest<HediffDef>(name, CheatCommon.CanInflictAsCondition);
                        string sug2 = CheatCommon.Suggest<MentalStateDef>(name);
                        if (!string.IsNullOrEmpty(sug2)) sug = string.IsNullOrEmpty(sug) ? sug2 : sug + ", " + sug2;
                        return ToolResult.Fail("not_found", CheatCommon.NotFound("HediffDef or MentalStateDef", name, sug, "disease/mental_state"));
                    }

                    var targets = PawnResolver.SelectTargets(map, a.GetString("target", "random"), out var err);
                    if (targets.Count == 0) return ToolResult.Fail(err != null ? "not_found" : "unavailable", err ?? "No valid target pawns.");

                    float severity = a.Has("severity") ? (float)a.GetDouble("severity") : -1f;
                    int n = 0;
                    var errs = new List<string>();
                    var names = new List<string>();
                    foreach (var p in targets)
                    {
                        try
                        {
                            if (hd != null)
                            {
                                // Part-bound conditions go on a fitting body part (never a part-less MissingBodyPart/injury).
                                var added = CheatCommon.TryAddHediff(p, hd, severity, out var herr);
                                if (added != null) { n++; names.Add(p.LabelShort); }
                                else if (!string.IsNullOrEmpty(herr)) errs.Add(herr);
                            }
                            else if (ms != null)
                            {
#if RW15_OR_NEWER
                                if (p.mindState.mentalStateHandler.TryStartMentalState(ms, forced: true, forceWake: true)) { n++; names.Add(p.LabelShort); }
#else
                                if (p.mindState.mentalStateHandler.TryStartMentalState(ms, forceWake: true)) { n++; names.Add(p.LabelShort); }
#endif
                            }
                        }
                        catch (Exception e) { RLog.Exception("inflict", e); }
                    }
                    if (n == 0) return ToolResult.Fail(errs.Count > 0 ? "invalid_args" : "failed", "Could not inflict '" + name + "' on anyone." + (errs.Count > 0 ? " " + string.Join(" ", errs.Distinct()) : ""));
                    string label = hd != null ? CheatCommon.LabelOf(hd) : CheatCommon.LabelOf(ms);
                    return ToolResult.Success($"Inflicted '{name}' on {n} pawn(s).")
                        .WithChange("Rimling.Cheats.Change.Inflicted".Translate().Formatted(label, string.Join(", ", names)).ToString());
                }
            });
        }
    }
}
