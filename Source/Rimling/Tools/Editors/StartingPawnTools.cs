using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // Starting colonist tools: get_starting_pawns, edit_starting_pawn, reroll_starting_pawn,
    // swap_starting_pawns, set_starting_pawn_count.
    [RimlingToolProvider]
    public static class StartingPawnTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "get_starting_pawns",
                Description = "Detailed view of the new game colonists (starting group first, then optional ones left behind, shown compact unless index is given): names, age, gender, xenotype, traits with ids, " +
                              "skills and passions, backstories, health, possessions, work they cannot do, rules kept for rerolls, and what currently blocks the Start button.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'index':{'type':'integer','description':'Only this colonist.'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.PreGame, Mutates = false,
                Execute = GetPawns
            });
            Kit.Reg(new ToolDef
            {
                Name = "edit_starting_pawn",
                Description = "Edit one starting colonist in one validated step: name {first,nick,last}, age, gender, traits_add / traits_remove (labels like Optimist, Tough or ids like NaturalMood:2), " +
                              "skills {Shooting: 12} (0-20), passions {Shooting: major|minor|none}, backstory_child, backstory_adult, xenotype (Biotech). " +
                              "Gender, xenotype and an age in another life stage regenerate the colonist first (like the vanilla buttons; kept for later rerolls), then the other edits apply. " +
                              "Trait changes do not recalculate skill levels. A new backstory brings its skill gains (explicit skills win), its forced traits, removes traits it rules out and, for adulthood, its body type.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'index':{'type':'integer'}," +
                    "'name':{'type':'object','properties':{'first':{'type':'string'},'nick':{'type':'string'},'last':{'type':'string'}}}," +
                    "'age':{'type':'number'},'gender':{'type':'string','enum':['male','female']}," +
                    "'traits_add':{'type':'array','items':{'type':'string'}},'traits_remove':{'type':'array','items':{'type':'string'}}," +
                    "'skills':{'type':'object','description':'Skill name to level 0-20, e.g. {Shooting: 12, Cooking: 8}.'},'passions':{'type':'object','description':'Skill name to none, minor or major, e.g. {Shooting: major}.'}," +
                    "'backstory_child':{'type':'string'},'backstory_adult':{'type':'string'},'xenotype':{'type':'string'}},'required':['index']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = EditPawn, Preview = PreviewEdit
            });
            Kit.Reg(new ToolDef
            {
                Name = "reroll_starting_pawn",
                Description = "Randomize one starting colonist like the vanilla Randomize button (keeps chosen xenotype/gender/age rules unless clear_rules=true).",
                ParametersSchema = Kit.J("{'type':'object','properties':{'index':{'type':'integer'},'clear_rules':{'type':'boolean','description':'Forget fixed gender and age set by earlier edits.'}},'required':['index']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = Reroll, Preview = (ctx, a) => StartingPawnOps.TryIndex(a, "index", out int i, out var err)
                    ? Kit.T("Rimling.Editors.Pawn.RerollPreview", PawnDescriber.Name(PreGame.Pawns[i])) : Kit.Blocked(err)
            });
            Kit.Reg(new ToolDef
            {
                Name = "swap_starting_pawns",
                Description = "Swap the positions of two colonists, e.g. to bring an optional colonist into the starting group (the first N colonists start; N = starting count).",
                ParametersSchema = Kit.J("{'type':'object','properties':{'a':{'type':'integer'},'b':{'type':'integer'}},'required':['a','b']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = Swap, Preview = PreviewSwap
            });
            Kit.Reg(new ToolDef
            {
                Name = "set_starting_pawn_count",
                Description = "Set how many colonists start (1-10). Once colonists exist, the first N of the list start and the rest stay behind (more are generated if needed); " +
                              "before that, the scenario count is changed. Not possible for scenarios that define starting people by kind or xenotype.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'count':{'type':'integer','minimum':1,'maximum':10}},'required':['count']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = SetCount, Preview = (ctx, a) => Kit.T("Rimling.Editors.Pawn.CountPreview", a.GetInt("count"))
            });
        }

        static ToolResult GetPawns(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(false, out var err)) return ToolResult.Fail("unavailable", err);
            if (!StartingPawnOps.CheckPawnStage(out err)) return ToolResult.Fail("unavailable", err);
            var pawns = PreGame.Pawns;
            int sc = PreGame.StartingCount;
            var data = JsonValue.NewObject().Set("starting_count", sc).Set("total", pawns.Count);
            var arr = JsonValue.NewArray();
            if (a.Has("index"))
            {
                if (!StartingPawnOps.TryIndex(a, "index", out int i, out err)) return ToolResult.Fail("invalid_args", err);
                arr.Add(PawnDescriber.Detailed(pawns[i], i, sc));
            }
            else for (int i = 0; i < pawns.Count; i++) arr.Add(i < sc ? PawnDescriber.Detailed(pawns[i], i, sc) : PawnDescriber.Compact(pawns[i], i, sc));   // optional ones compact (use index for details)
            data["pawns"] = arr;
            var blockers = StartingPawnOps.StartBlockers();
            if (blockers.Count > 0) data["start_blockers"] = Kit.StrArr(blockers);
            return ToolResult.Success(pawns.Count + " colonists, the first " + sc + " start." + (blockers.Count > 0 ? " Start is blocked or warned: " + Kit.Join(blockers, " ") : ""), data);
        }

        // ---------- edit ----------
        static string PreviewEdit(ToolContext ctx, JsonValue a)
        {
            var e = StartingPawnEdit.Parse(a, out var err);
            if (e == null) return Kit.Blocked(err);
            var p = PreGame.Pawns[e.Index];
            var lines = new List<string>();
            if (e.NeedsRegen) lines.Add(Kit.T("Rimling.Editors.Pawn.RegenWarn", PawnDescriber.Name(p)));
            if (e.Gender.HasValue) lines.Add(Kit.T("Rimling.Editors.Pawn.Gender", e.Gender.Value.GetLabel()));
            if (e.Xeno != null) lines.Add(Kit.T("Rimling.Editors.Pawn.Xenotype", e.Xeno.LabelLocal));
            if (e.Age.HasValue) lines.Add(Kit.T("Rimling.Editors.Pawn.Age", PawnDescriber.Name(p), (int)e.Age.Value));
            if (e.First != null || e.Last != null || e.Nick != null) lines.Add(Kit.T("Rimling.Editors.Pawn.Name", Kit.Join(new[] { e.First, e.Nick, e.Last }, " ")));
            foreach (var t in e.TraitsAdd) lines.Add(Kit.T("Rimling.Editors.Pawn.TraitAdded", PawnDescriber.Name(p), t.Label));
            foreach (var t in e.TraitsRemove) lines.Add(Kit.T("Rimling.Editors.Pawn.TraitRemoved", PawnDescriber.Name(p), t.AnyDegree ? t.Def.label : t.Label));
            foreach (var kv in e.Skills) lines.Add(Kit.T("Rimling.Editors.Pawn.Skill", PawnDescriber.Name(p), kv.Key.LabelCap.ToString(), kv.Value));
            foreach (var kv in e.Passions) lines.Add(Kit.T("Rimling.Editors.Pawn.Passion", PawnDescriber.Name(p), kv.Key.LabelCap.ToString(), Kit.T("Rimling.Editors.Passion." + kv.Value)));
            if (e.Childhood != null) lines.Add(Kit.T("Rimling.Editors.Pawn.Childhood", PawnDescriber.Name(p), e.Childhood.TitleCapFor(p.gender)));
            if (e.Adulthood != null) lines.Add(Kit.T("Rimling.Editors.Pawn.Adulthood", PawnDescriber.Name(p), e.Adulthood.TitleCapFor(p.gender)));
            if (!e.NeedsRegen) { var probs = e.CheckInPlace(p); if (probs.Count > 0) lines.Add(Kit.Problem(Kit.Join(probs, " "))); }
            return string.Join("\n", lines.Select(l => "- " + l));
        }

        static ToolResult EditPawn(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            var e = StartingPawnEdit.Parse(a, out err);
            if (e == null) return ToolResult.Fail("invalid_args", err);
            var pawn = PreGame.Pawns[e.Index];
            var changes = new List<string>();
            PawnSnapshot snap = null;
            if (!e.NeedsRegen)
            {
                var probs = e.CheckInPlace(pawn);
                if (probs.Count > 0) return ToolResult.Fail("invalid_args", "Rejected, nothing was changed: " + Kit.Join(probs, " "));
                snap = PawnSnapshot.Take(pawn);
            }
            else
            {
                string before = PawnDescriber.Name(pawn);
                try { pawn = StartingPawnOps.Regenerate(e.Index, e.ChangeRequest); }
                catch (Exception ex) { RLog.Exception("edit_starting_pawn regenerate", ex); return ToolResult.Fail("failed", "Regenerating the colonist failed: " + ex.Message); }
                changes.Add(Kit.T("Rimling.Editors.Pawn.Regenerated", before, PawnDescriber.Name(pawn)));
                e.Warnings.Add("The colonist was regenerated (gender/xenotype/life stage); later rerolls keep these rules.");
            }
            PreGame.CloseTransient(false, true);
            try { changes.AddRange(e.ApplyInPlace(pawn)); }
            catch (Exception ex)
            {
                RLog.Exception("edit_starting_pawn", ex);
                if (snap != null) { try { snap.Restore(); } catch { } return ToolResult.Fail("failed", "Editing the colonist failed (" + ex.Message + "); nothing was changed."); }
                return ToolResult.Fail("failed", "Editing the colonist partly failed after regenerating: " + ex.Message);
            }
            if (e.Age.HasValue && !e.StageChange)
            {
                // Keep an age rule from an earlier edit in step with the new age (it is used by rerolls).
                var req = StartingPawnUtility.GetGenerationRequest(e.Index);
                if (req.FixedBiologicalAge.HasValue) { req.FixedBiologicalAge = e.Age.Value; StartingPawnUtility.SetGenerationRequest(e.Index, req); }
            }
            PreGame.ShowPawnOnPage(pawn);
            PreGame.RequestUnfocus();
            var res = ToolResult.Success("Edited colonist " + e.Index + " (" + PawnDescriber.Name(pawn) + "): " + changes.Count + " changes. " + Kit.Join(e.Warnings, " "),
                                         PawnDescriber.Compact(pawn, e.Index, PreGame.StartingCount));
            res.Changes.AddRange(changes);
            if (snap != null && changes.Count > 0)
            {
                res.WithUndo(() =>
                {
                    PreGame.EnsureStillInSetup();
                    if (PreGame.Pawns == null || !PreGame.Pawns.Contains(snap.Pawn)) throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoGone"));
                    snap.Restore();
                    PreGame.ShowPawnOnPage(snap.Pawn);
                    PreGame.RequestUnfocus();
                }, Kit.T("Rimling.Editors.Pawn.Undo", PawnDescriber.Name(pawn)));
            }
            return res;
        }

        // ---------- reroll ----------
        static ToolResult Reroll(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            if (!StartingPawnOps.CheckPawnStage(out err)) return ToolResult.Fail("unavailable", err);
            if (!StartingPawnOps.TryIndex(a, "index", out int i, out err)) return ToolResult.Fail("invalid_args", err);
            string before = PawnDescriber.Name(PreGame.Pawns[i]);
            bool clear = a.GetBool("clear_rules");
            Pawn p;
            try
            {
                p = StartingPawnOps.Regenerate(i, !clear ? (Func<PawnGenerationRequest, PawnGenerationRequest>)null : req =>
                {
                    req.FixedGender = null;
                    req.FixedBiologicalAge = null;
                    req.FixedChronologicalAge = null;
                    if (ModsConfig.BiotechActive && req.AllowedDevelopmentalStages.Has(DevelopmentalStage.Adult) && !req.BiologicalAgeRange.HasValue)
                        req.ExcludeBiologicalAgeRange = new FloatRange(12.1f, 13f);   // vanilla default for starting adults
                    return req;
                });
            }
            catch (Exception ex) { RLog.Exception("reroll_starting_pawn", ex); return ToolResult.Fail("failed", "Randomizing failed: " + ex.Message); }
            var res = ToolResult.Success("Colonist " + i + " (" + before + ") was randomized: now " + PawnDescriber.Name(p) + ".", PawnDescriber.Compact(p, i, PreGame.StartingCount));
            res.Changes.Add(Kit.T("Rimling.Editors.Pawn.Regenerated", before, PawnDescriber.Name(p)));
            return res;
        }

        // ---------- swap ----------
        static bool ParseSwap(JsonValue a, out int x, out int y, out string error)
        {
            x = y = -1;
            if (!StartingPawnOps.CheckPawnStage(out error)) return false;
            if (!StartingPawnOps.TryIndex(a, "a", out x, out error) || !StartingPawnOps.TryIndex(a, "b", out y, out error)) return false;
            if (x == y) { error = "a and b must be different colonists."; return false; }
            return true;
        }

        static string PreviewSwap(ToolContext ctx, JsonValue a)
        {
            if (!ParseSwap(a, out int x, out int y, out var err)) return Kit.Blocked(err);
            return Kit.T("Rimling.Editors.Pawn.Swapped", PawnDescriber.Name(PreGame.Pawns[x]), PawnDescriber.Name(PreGame.Pawns[y]));
        }

        static void DoSwap(int x, int y)
        {
            var list = PreGame.Pawns;
            var px = list[x]; list[x] = list[y]; list[y] = px;
            var rx = StartingPawnUtility.GetGenerationRequest(x);
            var ry = StartingPawnUtility.GetGenerationRequest(y);
            StartingPawnUtility.SetGenerationRequest(x, ry);
            StartingPawnUtility.SetGenerationRequest(y, rx);
        }

        static ToolResult Swap(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            if (!ParseSwap(a, out int x, out int y, out err)) return ToolResult.Fail("invalid_args", err);
            PreGame.CloseTransient(false, true);
            var px = PreGame.Pawns[x]; var py = PreGame.Pawns[y];
            DoSwap(x, y);
            PreGame.ShowPawnOnPage(py);
            int sc = PreGame.StartingCount;
            string group(int i) => i < sc ? "starting" : "optional";
            var res = ToolResult.Success(PawnDescriber.Name(px) + " is now #" + y + " (" + group(y) + "), " + PawnDescriber.Name(py) + " is now #" + x + " (" + group(x) + ").");
            res.Changes.Add(Kit.T("Rimling.Editors.Pawn.Swapped", PawnDescriber.Name(px), PawnDescriber.Name(py)));
            res.WithUndo(() =>
            {
                PreGame.EnsureStillInSetup();
                var list = PreGame.Pawns;
                if (list == null || x >= list.Count || y >= list.Count || list[x] != py || list[y] != px) throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoGone"));
                DoSwap(x, y);
            }, Kit.T("Rimling.Editors.Pawn.UndoSwap"));
            return res;
        }

        // ---------- count ----------
        static ToolResult SetCount(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            if (!Kit.TryInt(a, "count", out int n) || n < 1 || n > 10) return ToolResult.Fail("invalid_args", "count must be 1-10.");
            if (!PreGame.HasPawns)
            {
                // Before colonists exist the scenario decides the count.
                var args = JsonValue.NewObject().Set("set_starting_pawn_count", n);
                return ScenarioTools.EditScenario(ctx, args);
            }
            var init = Find.GameInitData;
            int old = init.startingPawnCount;
            if (old == n) return ToolResult.Success(n + " colonists already start.");
            if (!init.startingPawnsRequired.NullOrEmpty() || !init.startingXenotypesRequired.NullOrEmpty())
                return ToolResult.Fail("unavailable", "This scenario fixes which kinds of people start, so the starting count cannot be changed.");
            PreGame.CloseTransient(false, true);
            int added = 0;
            try { while (init.startingAndOptionalPawns.Count < n) { StartingPawnUtility.AddNewPawn(init.startingAndOptionalPawns.Count); added++; } }
            catch (Exception ex) { RLog.Exception("set_starting_pawn_count", ex); return ToolResult.Fail("failed", "Generating extra colonists failed: " + ex.Message); }
            init.startingPawnCount = n;
            var blockers = StartingPawnOps.StartBlockers();
            var res = ToolResult.Success(n + " colonists now start (was " + old + ")" + (added > 0 ? "; " + added + " new colonists were generated" : "") + "." +
                                         (blockers.Count > 0 ? " Note: " + Kit.Join(blockers, " ") : ""));
            res.Changes.Add(Kit.T("Rimling.Editors.Pawn.Count", n));
            res.WithUndo(() =>
            {
                PreGame.EnsureStillInSetup();
                var gi = Find.GameInitData;
                gi.startingPawnCount = Math.Min(old, gi.startingAndOptionalPawns.Count);
            }, Kit.T("Rimling.Editors.Pawn.UndoCount", old));
            return res;
        }
    }
}
