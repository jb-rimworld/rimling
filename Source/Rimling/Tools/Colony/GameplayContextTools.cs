using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    [RimlingToolProvider]
    public static class GameplayContextTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef { Name = "get_gameplay_context", Category = "gameplay", Scope = ToolScope.InGame,
                Description = "Live gameplay context: all colonist ideologies and precepts, roles/holders/eligibility, ritual obligations/cooldowns, pawn abilities/genes/psychic state, and honest per-operation DLC/mod coverage. Optional pawn narrows the result. Use these constraints with the player's wishes before choosing food, work, buildings or combat actions.",
                ParametersSchema = Schema.Object().Prop("pawn",Schema.Ref("Optional pawn"))
                    .Prop("section",Schema.Enum("Context section (default all)","all","ideology","pawns","capabilities")).ToJson(), Execute = Read });
        }
        static JsonValue Values(object target, params string[] names)
        {
            var row = JsonValue.NewObject(); if (target == null) return row;
            foreach (var name in names)
            {
                try
                {
                    var type = target.GetType(); var value = type.GetProperty(name,BindingFlags.Public|BindingFlags.Instance)?.GetValue(target,null) ?? type.GetField(name,BindingFlags.Public|BindingFlags.Instance)?.GetValue(target);
                    if (value is bool b) row.Set(name,b); else if (value is int i) row.Set(name,i); else if (value is float f) row.Set(name,f); else if (value is double d) row.Set(name,d); else if (value is string s) row.Set(name,s);
                }
                catch { }
            }
            return row;
        }
        static ToolResult Read(ToolContext ctx, JsonValue args)
        {
            if (!RequireMap(out var map,out var fail)) return fail;
            var pawns = map.mapPawns.FreeColonistsSpawned.ToList();
            if (args.Has("pawn")) { if (!new Refs(map).TryPawn(args["pawn"],out var p,out var error)) return NotFound(error); pawns = new List<Pawn>{p}; }
            string section = args.GetString("section","all"); var result = JsonValue.NewObject().Set("map_id",map.uniqueID).Set("tick",Find.TickManager.TicksGame);
            if ((section == "all" || section == "ideology") && ModsConfig.IdeologyActive)
            {
                var ideos = pawns.Select(p => p.Ideo).Where(i => i != null).Distinct().ToList(); var rows = JsonValue.NewArray();
                foreach (var ideo in ideos)
                {
                    var row = JsonValue.NewObject().Set("name",ideo.name).Set("primary",ideo == Faction.OfPlayer.ideos.PrimaryIdeo);
                    row["memes"] = JsonValue.ArrayOf(ideo.memes.Select(m => m.defName + ": " + m.description));
                    row["precepts"] = JsonValue.ArrayOf(ideo.PreceptsListForReading.Select(p => p.def.defName + ": " + p.LabelCap + " — " + p.def.description));
                    var roles = JsonValue.NewArray();
                    foreach (var role in ideo.PreceptsListForReading.OfType<Precept_Role>())
                    {
                        var rr = JsonValue.NewObject().Set("def",role.def.defName).Set("name",role.LabelCap.ToString()).Set("active",role.Active);
                        rr["holders"] = JsonValue.ArrayOf(role.ChosenPawns().Select(p => p.thingIDNumber.ToString()));
                        var candidates = JsonValue.NewArray();
                        foreach (var pawn in pawns.Where(p => p.Ideo == ideo)) candidates.Add(JsonValue.NewObject().Set("pawn",pawn.thingIDNumber).Set("eligible",role.RequirementsMet(pawn)).Set("unmet",role.GetFirstUnmetRequirement(pawn)?.GetType().Name ?? ""));
                        rr["candidates"] = candidates; roles.Add(rr);
                    }
                    row["roles"] = roles;
                    var rituals = JsonValue.NewArray(); foreach (var ritual in ideo.PreceptsListForReading.OfType<Precept_Ritual>())
                        rituals.Add(JsonValue.NewObject().Set("def",ritual.def.defName).Set("name",ritual.LabelCap.ToString()).Set("last_finished_tick",ritual.lastFinishedTick)
                            .Set("cooldown_until_tick",ritual.abilityOnCooldownUntilTick).Set("repeat_quality_penalty",ritual.RepeatQualityPenalty).Set("active_obligations",ritual.activeObligations?.Count ?? 0)
                            .Set("execution","manage_rituals list/plan/start exposes native target, role, quality and obligation validation where supported; role abilities use pawn_abilities."));
                    row["rituals"] = rituals; rows.Add(row);
                }
                result["ideologies"] = rows;
            }
            if (section == "all" || section == "pawns")
            {
                var rows = JsonValue.NewArray(); foreach (var pawn in pawns)
                {
                    var row = PawnInfo.Colonist(pawn,true,true);
                    row["psychic"] = Values(pawn.psychicEntropy,"CurrentPsyfocus","EntropyValue","MaxEntropy","PsychicSensitivity");
                    if (pawn.genes != null) row["genes"] = JsonValue.ArrayOf(pawn.genes.GenesListForReading.Select(g => g.def.defName + (g.Active ? " (active)" : " (inactive)")));
                    var abilities = JsonValue.NewArray(); if (pawn.abilities != null) foreach (var ability in pawn.abilities.AllAbilitiesForReading) abilities.Add(AbilityTools.Describe(ability)); row["abilities"] = abilities;
                    rows.Add(row);
                }
                result["pawns"] = rows;
            }
            if (section == "all" || section == "capabilities") result["capabilities"] = CapabilityRegistry.Snapshot(map);
            return ToolResult.NoChange("Live constraints and native capability state. Knowledge notes alone are not evidence that an operation is supported.",result);
        }
    }
}
