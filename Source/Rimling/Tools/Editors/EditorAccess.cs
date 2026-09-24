using System;
using System.Collections.Generic;
using HarmonyLib;
using Rimling.Core;
using System.Reflection;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Rimling.Tools.Editors
{
    // Private-field accessors for the vanilla new-game pages and scenario parts (verified against the
    // RimWorld 1.6 Assembly-CSharp). Each accessor is created once and guarded: if a game update renames
    // a field, the accessor is null and the calling tool reports "unavailable" instead of crashing.
    internal static class EditorAccess
    {
        static AccessTools.FieldRef<TObj, TField> Ref<TObj, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<TObj, TField>(name); }
            catch (Exception e) { RLog.Warn("Editors: field " + typeof(TObj).Name + "." + name + " not found (" + e.Message + ")"); return null; }
        }

        // ---- Scenario ----
        public static readonly AccessTools.FieldRef<Scenario, List<ScenPart>> ScenParts = Ref<Scenario, List<ScenPart>>("parts");
        public static readonly AccessTools.FieldRef<Scenario, ScenPart_PlayerFaction> ScenPlayerFaction = Ref<Scenario, ScenPart_PlayerFaction>("playerFaction");
        public static readonly AccessTools.FieldRef<Scenario, ScenarioCategory> ScenCategory = Ref<Scenario, ScenarioCategory>("categoryInt");
        public static readonly AccessTools.FieldRef<ScenPart_PlayerFaction, FactionDef> PlayerFactionDef = Ref<ScenPart_PlayerFaction, FactionDef>("factionDef");

        // ---- Pages ----
        public static readonly AccessTools.FieldRef<Page_SelectScenario, Scenario> SelectCurScen = Ref<Page_SelectScenario, Scenario>("curScen");
        public static readonly AccessTools.FieldRef<Page_ScenarioEditor, Scenario> EditorCurScen = Ref<Page_ScenarioEditor, Scenario>("curScen");
        public static readonly AccessTools.FieldRef<Page_ScenarioEditor, bool> EditorEditMode = Ref<Page_ScenarioEditor, bool>("editMode");
        public static readonly AccessTools.FieldRef<Page_SelectStoryteller, StorytellerDef> PageStoryteller = Ref<Page_SelectStoryteller, StorytellerDef>("storyteller");
        public static readonly AccessTools.FieldRef<Page_SelectStoryteller, DifficultyDef> PageDifficulty = Ref<Page_SelectStoryteller, DifficultyDef>("difficulty");
        public static readonly AccessTools.FieldRef<Page_SelectStoryteller, Difficulty> PageDifficultyValues = Ref<Page_SelectStoryteller, Difficulty>("difficultyValues");
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, string> WorldSeed = Ref<Page_CreateWorldParams, string>("seedString");
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, float> WorldCoverage = Ref<Page_CreateWorldParams, float>("planetCoverage");
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, OverallRainfall> WorldRainfall = Ref<Page_CreateWorldParams, OverallRainfall>("rainfall");
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, OverallTemperature> WorldTemperature = Ref<Page_CreateWorldParams, OverallTemperature>("temperature");
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, OverallPopulation> WorldPopulation = Ref<Page_CreateWorldParams, OverallPopulation>("population");
#if RW16
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, LandmarkDensity> WorldLandmarks = Ref<Page_CreateWorldParams, LandmarkDensity>("landmarkDensity");
#endif
        public static readonly AccessTools.FieldRef<Page_CreateWorldParams, List<FactionDef>> WorldFactions = Ref<Page_CreateWorldParams, List<FactionDef>>("factions");
#if RW15_OR_NEWER
        public static readonly AccessTools.FieldRef<Page_ConfigureStartingPawns, int> PawnPageIndex = Ref<Page_ConfigureStartingPawns, int>("curPawnIndex");   // 1.4 keeps a Pawn curPawn
#endif

        // ---- Scenario parts ----
        public static readonly AccessTools.FieldRef<ScenPart_ThingCount, ThingDef> TcThing = Ref<ScenPart_ThingCount, ThingDef>("thingDef");
        public static readonly AccessTools.FieldRef<ScenPart_ThingCount, ThingDef> TcStuff = Ref<ScenPart_ThingCount, ThingDef>("stuff");
        public static readonly AccessTools.FieldRef<ScenPart_ThingCount, int> TcCount = Ref<ScenPart_ThingCount, int>("count");
        public static readonly AccessTools.FieldRef<ScenPart_ThingCount, QualityCategory?> TcQuality = Ref<ScenPart_ThingCount, QualityCategory?>("quality");
        public static readonly AccessTools.FieldRef<ScenPart_ThingCount, string> TcBuf = Ref<ScenPart_ThingCount, string>("countBuf");

        public static readonly AccessTools.FieldRef<ScenPart_StartingAnimal, PawnKindDef> AnimalKind = Ref<ScenPart_StartingAnimal, PawnKindDef>("animalKind");
        public static readonly AccessTools.FieldRef<ScenPart_StartingAnimal, int> AnimalCount = Ref<ScenPart_StartingAnimal, int>("count");
        public static readonly AccessTools.FieldRef<ScenPart_StartingAnimal, string> AnimalBuf = Ref<ScenPart_StartingAnimal, string>("countBuf");

        public static readonly AccessTools.FieldRef<ScenPart_StartingResearch, ResearchProjectDef> ResearchProject = Ref<ScenPart_StartingResearch, ResearchProjectDef>("project");

        public static readonly AccessTools.FieldRef<ScenPart_PawnModifier, float> ModChance = Ref<ScenPart_PawnModifier, float>("chance");
        public static readonly AccessTools.FieldRef<ScenPart_PawnModifier, PawnGenerationContext> ModContext = Ref<ScenPart_PawnModifier, PawnGenerationContext>("context");
        public static readonly AccessTools.FieldRef<ScenPart_PawnModifier, bool> ModHideOffMap = Ref<ScenPart_PawnModifier, bool>("hideOffMap");
        public static readonly AccessTools.FieldRef<ScenPart_PawnModifier, string> ModChanceBuf = Ref<ScenPart_PawnModifier, string>("chanceBuf");
        public static readonly AccessTools.FieldRef<ScenPart_ForcedTrait, TraitDef> ForcedTrait = Ref<ScenPart_ForcedTrait, TraitDef>("trait");
        public static readonly AccessTools.FieldRef<ScenPart_ForcedTrait, int> ForcedTraitDegree = Ref<ScenPart_ForcedTrait, int>("degree");
        public static readonly AccessTools.FieldRef<ScenPart_ForcedHediff, HediffDef> ForcedHediff = Ref<ScenPart_ForcedHediff, HediffDef>("hediff");
        public static readonly AccessTools.FieldRef<ScenPart_ForcedHediff, FloatRange> ForcedHediffSeverity = Ref<ScenPart_ForcedHediff, FloatRange>("severityRange");

        public static readonly AccessTools.FieldRef<ScenPart_StatFactor, StatDef> FactorStat = Ref<ScenPart_StatFactor, StatDef>("stat");
        public static readonly AccessTools.FieldRef<ScenPart_StatFactor, float> FactorValue = Ref<ScenPart_StatFactor, float>("factor");
        public static readonly AccessTools.FieldRef<ScenPart_StatFactor, string> FactorBuf = Ref<ScenPart_StatFactor, string>("factorBuf");

        public static readonly AccessTools.FieldRef<ScenPart_IncidentBase, IncidentDef> Incident = Ref<ScenPart_IncidentBase, IncidentDef>("incident");
        // ScenPart_CreateIncident is internal in 1.6: reach it through reflection.
        public static readonly Type CreateIncidentType = AccessTools.TypeByName("RimWorld.ScenPart_CreateIncident");
        static FieldInfo CiField(string n) { try { return CreateIncidentType != null ? AccessTools.Field(CreateIncidentType, n) : null; } catch { return null; } }
        public static readonly FieldInfo CiInterval = CiField("intervalDays");
        public static readonly FieldInfo CiMin = CiField("minDays");
        public static readonly FieldInfo CiMax = CiField("maxDays");
        public static readonly FieldInfo CiRepeat = CiField("repeat");
        public static readonly FieldInfo[] CiBuffers = { CiField("intervalDaysBuffer"), CiField("minDaysBuffer"), CiField("maxDaysBuffer") };
        public static bool CreateIncidentReady => CreateIncidentType != null && CiInterval != null && CiMin != null && CiMax != null && CiRepeat != null;

        public static readonly AccessTools.FieldRef<ScenPart_ConfigPage_ConfigureStartingPawns, string> PawnCountBuf = Ref<ScenPart_ConfigPage_ConfigureStartingPawns, string>("pawnCountBuffer");
        public static readonly AccessTools.FieldRef<ScenPart_ConfigPage_ConfigureStartingPawns, string> PawnChoiceBuf = Ref<ScenPart_ConfigPage_ConfigureStartingPawns, string>("pawnCountChoiceBuffer");

        // True when all accessors the scenario editing tools depend on resolved.
        public static bool ScenarioReady => ScenParts != null && ScenPlayerFaction != null && PlayerFactionDef != null && SelectCurScen != null && EditorCurScen != null;

        public static ScenarioCategory CategoryOf(Scenario s)
        {
            if (s == null) return ScenarioCategory.Undefined;
            try { return ScenCategory != null ? ScenCategory(s) : s.Category; } catch { return ScenarioCategory.Undefined; }
        }

        public static FactionDef FactionOf(Scenario s)
        {
            try
            {
                if (s == null || ScenPlayerFaction == null || PlayerFactionDef == null) return null;
                var pf = ScenPlayerFaction(s);
                return pf != null ? PlayerFactionDef(pf) : null;
            }
            catch { return null; }
        }
    }
}
