using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Which cheat calls are harmless enough for the Cheat permission, which need Destructive, and which Rimling never
    // does at all (game-ending effects). One place, so fire_incident, start_condition, edit_pawn and offer_pact all
    // judge the same thing the same way. Harmful is the default: only explicitly known-harmless things are Cheat.
    public static class CheatSafety
    {
        // ---------------- game conditions ----------------

        // Vanilla/DLC conditions that do nobody any harm (checked against the 1.6 Core/Royalty/Ideology/Biotech/Anomaly/Odyssey data).
        static readonly HashSet<string> HarmlessConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Aurora", "PsychicSoothe", "BioluminescentSpores", "ClimateCycle", "WindyGameCondition"
        };

        // A condition whose end is a forced game over (Planetkiller: GameCondition_Planetkiller.End -> Impact ->
        // GenGameEnd.EndGameDialogMessage(allowKeepPlaying: false)). Refused at every permission level.
        public static bool IsGameOverCondition(GameConditionDef def)
        {
            if (def == null) return false;
            if (string.Equals(def.defName, "Planetkiller", StringComparison.OrdinalIgnoreCase)) return true;
            return def.conditionClass != null && typeof(GameCondition_Planetkiller).IsAssignableFrom(def.conditionClass);
        }

        public static bool IsHarmlessCondition(GameConditionDef def)
        {
            if (def == null || IsGameOverCondition(def)) return false;
            if (HarmlessConditions.Contains(def.defName)) return true;
            // Modded conditions: only when the def itself announces good news; a psychic emanation only when it soothes.
            if (def.letterDef != LetterDefOf.PositiveEvent) return false;
            if (def.conditionClass != null && typeof(GameCondition_PsychicEmanation).IsAssignableFrom(def.conditionClass))
                return def.defaultDroneLevel == PsychicDroneLevel.GoodMedium;
            return true;
        }

        // ---------------- incidents ----------------

        // Categories whose incidents are harmless by design (visitors, traders, quests the player may decline, allies).
        static readonly HashSet<string> HarmlessIncidentCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FactionArrival", "OrbitalVisitor", "ShipChunkDrop", "AllyAssistance", "GiveQuest"
        };

        // Categories that are always harmful, whatever the letter says.
        static readonly HashSet<string> HarmfulIncidentCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ThreatBig", "ThreatSmall", "DiseaseHuman", "DiseaseAnimal", "DeepDrillInfestation"
        };

        // Harmless incidents from the mixed "Misc"/"Special" categories (checked one by one against the 1.6 data).
        static readonly HashSet<string> HarmlessIncidents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AmbrosiaSprout", "Aurora", "BioluminescentSpores", "BoomshroomSprout", "CaravanMeeting", "FarmAnimalsWanderIn",
            "HerdMigration", "MeteoriteImpact", "PsychicSoothe", "RefugeePodCrash", "RefugeePodCrash_Baby", "ResourcePodCrash",
            "SelfTame", "ThrumboPasses", "WandererJoin", "WandererJoinAbasia", "WildManWandersIn", "StrangerInBlackJoin",
            "AnimaTreeSpawn", "GauranlenPodSpawn", "PoluxTreeSpawn", "WanderersSkylantern", "Infestation_Jelly"
        };

        public static bool IsGameOverIncident(IncidentDef def) => def != null && def.gameCondition != null && IsGameOverCondition(def.gameCondition);

        public static bool IsHarmlessIncident(IncidentDef def)
        {
            if (def == null || IsGameOverIncident(def)) return false;
            string cat = def.category?.defName ?? "";
            if (HarmfulIncidentCategories.Contains(cat)) return false;
            if (IsHarmfulLetter(def.letterDef)) return false;
            if (def.gameCondition != null && !IsHarmlessCondition(def.gameCondition)) return false;
            if (HarmlessIncidents.Contains(def.defName)) return true;
            if (HarmlessIncidentCategories.Contains(cat)) return true;
            // Modded incidents in other categories: only when they announce themselves as good news.
            return def.letterDef == LetterDefOf.PositiveEvent;
        }

        static bool IsHarmfulLetter(LetterDef l)
        {
            if (l == null) return false;
            if (l == LetterDefOf.ThreatBig || l == LetterDefOf.ThreatSmall || l == LetterDefOf.NegativeEvent) return true;
            return l.defName != null && l.defName.IndexOf("Threat", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---------------- hediffs ----------------

        // Anything that hurts, sickens, maims or can kill (edit_pawn's add_hediff needs Destructive for these, like inflict).
        public static bool IsHarmfulHediff(HediffDef hd)
        {
            if (hd == null) return false;
            if (hd.isBad || hd.lethalSeverity > 0f || hd.injuryProps != null || hd.makesSickThought || hd.chronic) return true;
            var cls = hd.hediffClass;
            return cls != null && (typeof(Hediff_Injury).IsAssignableFrom(cls) || typeof(Hediff_MissingPart).IsAssignableFrom(cls));
        }

        // ---------------- effective tier ----------------

        // The permission a concrete call really needs: some Cheat tools step up to Destructive for harmful arguments.
        // null + error = this call can never run (unknown tool/def, or a game-ending effect).
        public static ToolTier? EffectiveTier(string tool, JsonValue args, out string error)
        {
            error = null;
            var def = ToolRegistry.Get(tool);
            if (def == null) { error = "Unknown tool '" + tool + "'."; return null; }
            args = args ?? JsonValue.NewObject();
            ToolTier tier = def.Tier;
            switch (tool)
            {
                case "fire_incident":
                {
                    string n = args.GetString("defName", null);
                    var inc = CheatCommon.DefOrLabel<IncidentDef>(n);
                    if (inc == null) { error = "No such IncidentDef: " + (n ?? "(none)") + " (use list_defs incident)."; return null; }
                    if (IsGameOverIncident(inc)) { error = GameOverRefusal(inc.defName); return null; }
                    if (!IsHarmlessIncident(inc)) tier = ToolTier.Destructive;
                    break;
                }
                case "start_condition":
                {
                    string n = args.GetString("defName", null);
                    var gc = CheatCommon.DefOrLabel<GameConditionDef>(n);
                    if (gc == null) { error = "No such GameConditionDef: " + (n ?? "(none)") + " (use list_defs game_condition)."; return null; }
                    if (IsGameOverCondition(gc)) { error = GameOverRefusal(gc.defName); return null; }
                    if (!IsHarmlessCondition(gc)) tier = ToolTier.Destructive;
                    break;
                }
                case "set_weather":
                {
                    string n = args.GetString("defName", null);
                    var w = CheatCommon.DefOrLabel<WeatherDef>(n);
                    if (w != null && !IsHarmlessWeather(w)) tier = ToolTier.Destructive;
                    break;
                }
                case "spawn_pawns":
                    if (string.Equals((args.GetString("mode", "") ?? "").Trim(), "hostile", StringComparison.OrdinalIgnoreCase)) tier = ToolTier.Destructive;
                    break;
                case "edit_pawn":
                {
                    string n = args.GetString("add_hediff", null);
                    if (!string.IsNullOrEmpty(n))
                    {
                        var hd = CheatCommon.DefOrLabel<HediffDef>(n);
                        if (hd == null) { error = "No such HediffDef: " + n + "."; return null; }
                        if (IsHarmfulHediff(hd)) tier = ToolTier.Destructive;
                    }
                    break;
                }
            }
            return (int)tier > (int)def.Tier ? tier : def.Tier;
        }

        // Weather without lightning, fire or damage. WeatherDef.isBad is not enough (vanilla DryThunderstorm has
        // isBad = false but starts fires), so anything with weather events (lightning) or a storm/flash name counts.
        public static bool IsHarmlessWeather(WeatherDef w)
        {
            if (w == null) return false;
            if (w.isBad) return false;
            try { if (w.eventMakers != null && w.eventMakers.Count > 0) return false; } catch { return false; }
            string n = (w.defName ?? "").ToLowerInvariant();
            if (n.Contains("thunder") || n.Contains("flash") || n.Contains("storm") || n.Contains("lightning") || n.Contains("toxic") || n.Contains("acid")) return false;
            return true;
        }

        public static string GameOverRefusal(string defName) =>
            defName + " would end the game for good. Rimling never does that, at any permission level. Pick something else.";

        // ---------------- pacts ----------------

        // The only tools a pact may use as boon or price: in-game gameplay effects. Never save/load, editors, UI,
        // meta tools (apply_actions), or offer_pact itself.
        public static readonly string[] PactToolList =
        {
            "give_items", "spawn_pawns", "fire_incident", "start_condition", "set_weather", "heal", "inspire", "edit_pawn",
            "group_blessing", "group_punishment", "set_factor", "affect_goodwill", "finish_research", "fire_raid", "inflict"
        };
        static readonly HashSet<string> PactTools = new HashSet<string>(PactToolList, StringComparer.Ordinal);

        public static bool IsPactTool(string tool) => !string.IsNullOrEmpty(tool) && PactTools.Contains(tool);
    }
}
