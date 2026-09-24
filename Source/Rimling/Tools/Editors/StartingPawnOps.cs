using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // Shared helpers for starting-colonist tools (research §5). Keeps GameInitData's pawn list, possessions
    // and the parallel generation-request list consistent; regeneration goes through the vanilla
    // StartingPawnUtility so everything the colonist page does (possessions, family cleanup) happens.
    internal static class StartingPawnOps
    {
        public static bool CheckPawnStage(out string error)
        {
            error = null;
            if (!PreGame.HasPawns)
            {
                var st = PreGame.Stage();
                error = "The starting colonists do not exist yet (they are created after the " + (ModsConfig.IdeologyActive ? "ideoligion" : "world") + " is chosen). Current screen: " + PreGame.StageId(st) + ". " + PreGame.StageHint(st);
                return false;
            }
            return true;
        }

        public static bool TryIndex(JsonValue a, string key, out int index, out string error)
        {
            error = null; index = -1;
            var pawns = PreGame.Pawns;
            if (!Kit.TryInt(a, key, out index))
            {
                // Also accept a name ("Engie").
                var q = a.GetString(key);
                if (!string.IsNullOrWhiteSpace(q) && pawns != null)
                {
                    var hit = Kit.Find(pawns, q, p => p.Name is NameTriple nt ? new[] { nt.First, nt.Nick, nt.Last, nt.ToStringFull } : new[] { p.LabelShort }, p => PawnDescriber.Name(p), "colonist", out error);
                    if (hit != null) { index = pawns.IndexOf(hit); return true; }
                    return false;
                }
                error = "Missing '" + key + "' (colonist index from get_setup_state).";
                return false;
            }
            if (pawns == null || index < 0 || index >= pawns.Count) { error = "No colonist with index " + index + " (0-" + ((pawns?.Count ?? 0) - 1) + ")."; return false; }
            return true;
        }

        // Changes the stored generation request and regenerates the colonist in place (vanilla "Randomize").
        public static Pawn Regenerate(int index, Func<PawnGenerationRequest, PawnGenerationRequest> changeRequest)
        {
            PreGame.CloseTransient(false, true);
            if (changeRequest != null)
            {
                var req = StartingPawnUtility.GetGenerationRequest(index);
                req = changeRequest(req);
                StartingPawnUtility.SetGenerationRequest(index, req);
            }
#if RW15_OR_NEWER
            StartingPawnUtility.RandomizePawn(index);
#else
            GameCompat.RandomizeStartingPawn(index);
#endif
            var p = PreGame.Pawns[index];
            PreGame.RefreshPawn(p);
            PreGame.ShowPawnOnPage(p);
            PreGame.RequestUnfocus();
            return p;
        }

        // Developmental stage a pawn of this race has at the given age (life stage table).
        public static DevelopmentalStage StageAtAge(Pawn p, float years)
        {
            var stages = p.RaceProps?.lifeStageAges;
            if (stages == null || stages.Count == 0) return DevelopmentalStage.Adult;
            DevelopmentalStage res = stages[0].def.developmentalStage;
            foreach (var s in stages) if (years >= s.minAge) res = s.def.developmentalStage;
            return res;
        }

        public static string StageWord(DevelopmentalStage s) => s.Baby() ? "baby" : s.Child() ? "child" : "adult";

        // Mirrors Page_ConfigureStartingPawns.ExtraCanDoNextReport so the model can tell the player what blocks Start.
        public static List<string> StartBlockers()
        {
            var res = new List<string>();
            try
            {
                var init = Find.GameInitData;
                var starting = init.startingAndOptionalPawns.Take(init.startingPawnCount).ToList();
                if (ModsConfig.BiotechActive && starting.Count > 0 && starting.All(p => p.DevelopmentalStage.Baby())) res.Add("At least one starting colonist must be a child or adult.");
#if RW16
                if (starting.Any(p => (p.DevelopmentalStage & init.allowedDevelopmentalStages) == 0)) res.Add("The scenario only allows " + init.allowedDevelopmentalStages + " starting colonists.");
                if (!init.startingSkillsRequired.NullOrEmpty())
                    foreach (var sk in init.startingSkillsRequired)
                        if (!starting.Any(p => !p.skills.GetSkill(sk).TotallyDisabled)) res.Add("Someone must be capable of " + sk.skillLabel + ".");
#endif
                if (!init.startingXenotypesRequired.NullOrEmpty())
                    foreach (var req in init.startingXenotypesRequired)
                        if (starting.Count(p => p.genes != null && p.genes.Xenotype == req.xenotype && req.allowedDevelopmentalStages.Has(p.DevelopmentalStage)) != req.count)
                            res.Add("The scenario requires exactly " + req.count + " " + req.xenotype.label + " among the starting colonists.");
                if (!init.startingPawnsRequired.NullOrEmpty())
                    foreach (var req in init.startingPawnsRequired)
                        if (starting.Count(p => p.kindDef == req.kindDef) < req.count) res.Add("The scenario requires " + req.count + " " + req.kindDef.label + ".");
                foreach (var p in init.startingAndOptionalPawns) if (p.Name == null || !p.Name.IsValid) res.Add(PawnDescriber.Name(p) + " needs a first and last name.");
                var missingWork = StartingPawnUtility.RequiredWorkTypesDisabledForEveryone().ToList();
                if (missingWork.Count > 0) res.Add("Nobody can do: " + Kit.Join(missingWork.Select(w => w.labelShort)) + " (the game will warn).");
            }
            catch (Exception e) { RLog.Debug("start blockers: " + e.Message); }
            return res;
        }
    }
}
