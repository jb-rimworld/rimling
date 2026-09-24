using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // Ideoligion tools (Ideology DLC): get_ideo, list_memes, list_precepts, edit_ideo, generate_ideo_from_memes.
    [RimlingToolProvider]
    public static class IdeoTools
    {
        public static void Register()
        {
            if (!ModsConfig.IdeologyActive) return;

            Kit.Reg(new ToolDef
            {
                Name = "get_ideo",
                Description = "Read the player's ideoligion: names, culture, structure and memes, deities, precepts by issue, roles, rituals, styles and problems the game would complain about. " +
                              "During setup this is the ideoligion being configured; in game the colony's primary ideoligion.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'detail':{'type':'string','enum':['summary','full'],'description':'full adds defNames, impact, leader title and description.'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.PreGame | ToolScope.InGame, Mutates = false,
                Execute = GetIdeo
            });
            Kit.Reg(new ToolDef
            {
                Name = "list_memes",
                Description = "List selectable memes: defName, label, category (structure or normal), impact (1 low - 3 high), which memes it conflicts with, whether it can start a fluid ideoligion and whether it is blocked for the current ideoligion.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'category':{'type':'string','enum':['structure','normal']},'filter':{'type':'string','description':'Text to search in defName or label.'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = ListMemes
            });
            Kit.Reg(new ToolDef
            {
                Name = "list_precepts",
                Description = "List ideoligion issues (e.g. Cannibalism, Slavery, Drug use) with their precept options. Each option shows impact, meme requirements and whether it is blocked for the current ideoligion; " +
                              "the current choice is marked. Use the defNames with edit_ideo precepts_set. Paged by issue.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'issue':{'type':'string','description':'Only this issue (defName or label).'},'filter':{'type':'string'},'offset':{'type':'integer'},'limit':{'type':'integer','description':'Issues per page (default 12, max 40).'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = ListPrecepts
            });
            Kit.Reg(new ToolDef
            {
                Name = "edit_ideo",
                Description = "Change the ideoligion being configured in one validated step (vanilla rules: one structure meme, 1-4 normal memes (fluid: exactly 1 with impact 1-2), no conflicting memes, precept requirements). " +
                              "Works in the ideoligion editor and later during setup (colonists then keep their current look; reroll to apply ideoligion-based generation). " +
                              "Changing memes keeps compatible precepts and the deities unless reroll_precepts=true (then all precepts are re-rolled like the vanilla editor, " +
                              "and a new structure meme also re-generates the deities). Deities are also re-generated when their number no longer fits the new memes " +
                              "and on every culture change; the result lists the new deity names, and deity_names in the same call renames them. " +
                              "precepts_set replaces the precept of a simple issue (precept none removes it where allowed).",
                ParametersSchema = Kit.J("{'type':'object','properties':{" +
                    "'name':{'type':'string'},'adjective':{'type':'string'},'member_name':{'type':'string'}," +
                    "'memes_add':{'type':'array','items':{'type':'string'}},'memes_remove':{'type':'array','items':{'type':'string'}}," +
                    "'structure_meme':{'type':'string','description':'Replaces the structure meme.'},'reroll_precepts':{'type':'boolean'}," +
                    "'precepts_set':{'type':'array','items':{'type':'object','properties':{'issue':{'type':'string'},'precept':{'type':'string','description':'Precept defName, or none.'}},'required':['precept']}}," +
                    "'fluid':{'type':'boolean'},'culture':{'type':'string'},'deity_names':{'type':'array','items':{'type':'string'},'description':'New names for the existing deities, in order.'}}}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = EditIdeo, Preview = PreviewEdit
            });
            Kit.Reg(new ToolDef
            {
                Name = "generate_ideo_from_memes",
                Description = "Create a new custom ideoligion from chosen memes (precepts, deities, names and symbols are generated like the vanilla presets) and show it in the vanilla ideoligion editor. " +
                              "Works on the ideoligion page and in the ideoligion editor (replaces the one being edited). If no structure meme is given, one is picked at random.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'memes':{'type':'array','items':{'type':'string'},'description':'1-4 normal memes plus optionally one structure meme.'}," +
                    "'fluid':{'type':'boolean','description':'Fluid ideoligion (exactly one normal meme with impact 1-2).'},'name':{'type':'string'}},'required':['memes']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = Generate, Preview = PreviewGenerate
            });
        }

        // ---------- reads ----------
        static ToolResult GetIdeo(ToolContext ctx, JsonValue a)
        {
            if (!IdeoOps.Available(out var err)) return ToolResult.Fail("unavailable", err);
            if (Current.ProgramState == ProgramState.Entry && !PreGame.CheckReady(false, out err)) return ToolResult.Fail("unavailable", err);
            var ideo = IdeoOps.Locate(out var where, out _);
            var stage = PreGame.Stage();
            if (ideo == null) return Kit.WrongStage("There is no ideoligion yet (it exists after the world is generated; in the ideoligion editor memes must be chosen first).", stage);
            var data = IdeoOps.Summary(ideo, a.GetString("detail") == "full");
            data.Set("where", where);
            if (where == "ideoligion_page_candidate") data.Set("note", "The player is still choosing on the ideoligion page; this is the classic candidate. generate_ideo_from_memes creates a custom one.");
            return ToolResult.Success("Ideoligion '" + ideo.name + "' (" + where + ").", data);
        }

        static ToolResult ListMemes(ToolContext ctx, JsonValue a)
        {
            if (!IdeoOps.Available(out var err)) return ToolResult.Fail("unavailable", err);
            var cat = a.GetString("category");
            var filter = Kit.Norm(a.GetString("filter"));
            Ideo ideo = null;
            if (Current.ProgramState == ProgramState.Entry && PreGame.CheckReady(false, out _)) ideo = IdeoOps.Locate(out _, out _);
            else if (Current.ProgramState == ProgramState.Playing) ideo = Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;
#if RW15_OR_NEWER
            var all = DefDatabase<MemeDef>.AllDefsListForReading.Where(m => !m.hiddenInChooseMemes).ToList();
#else
            var all = DefDatabase<MemeDef>.AllDefsListForReading.ToList();
#endif
            var arr = JsonValue.NewArray();
            foreach (var m in all.OrderBy(m => m.category).ThenBy(m => m.label))
            {
                if (cat == "structure" && m.category != MemeCategory.Structure) continue;
                if (cat == "normal" && m.category != MemeCategory.Normal) continue;
                if (filter.Length > 0 && !Kit.Norm(m.defName).Contains(filter) && !Kit.Norm(m.label).Contains(filter)) continue;
                var o = JsonValue.NewObject().Set("id", m.defName).Set("label", m.label).Set("cat", m.category == MemeCategory.Structure ? "structure" : "normal");
                if (m.category == MemeCategory.Normal) { o.Set("impact", m.impact); o.Set("fluid_ok", IdeoUtility.IsMemeAllowedForInitialFluidIdeo(m)); }
                var conflicts = all.Where(x => x != m && x.exclusionTags.Any(t => m.exclusionTags.Contains(t))).Select(x => x.defName).ToList();
                if (conflicts.Count > 0) o["conflicts"] = Kit.StrArr(conflicts);
                if (ideo != null)
                {
                    if (ideo.memes.Contains(m)) o.Set("chosen", true);
                    else { string why = null; try { why = IdeoOps.MemeBlockedReason(ideo, m); } catch { } if (why != null) o.Set("blocked", why); }
                }
                arr.Add(o);
            }
            return ToolResult.Success(arr.Count + " memes. Impact: 1 low, 2 medium, 3 high (drama and demands on colonists).", arr);
        }

        static ToolResult ListPrecepts(ToolContext ctx, JsonValue a)
        {
            if (!IdeoOps.Available(out var err)) return ToolResult.Fail("unavailable", err);
            Ideo ideo = null;
            if (Current.ProgramState == ProgramState.Entry && PreGame.CheckReady(false, out _)) ideo = IdeoOps.Locate(out _, out _);
            else if (Current.ProgramState == ProgramState.Playing) ideo = Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;
            if (IdeoOps.IsClassic(ideo)) ideo = null;

            var plain = DefDatabase<PreceptDef>.AllDefsListForReading.Where(p => IdeoOps.IsPlainPrecept(p) && p.visible).ToList();
            var issues = plain.Select(p => p.issue).Distinct().OrderBy(i => i.label).ToList();
            var iq = a.GetString("issue");
            if (!string.IsNullOrWhiteSpace(iq))
            {
                var one = Kit.Find(issues, iq, i => new[] { i.defName, i.label }, i => i.defName, "issue", out err);
                if (one == null) return ToolResult.Fail("not_found", err);
                issues = new List<IssueDef> { one };
            }
            var filter = Kit.Norm(a.GetString("filter"));
            if (filter.Length > 0) issues = issues.Where(i => Kit.Norm(i.defName).Contains(filter) || Kit.Norm(i.label).Contains(filter) || plain.Any(p => p.issue == i && (Kit.Norm(p.defName).Contains(filter) || Kit.Norm(p.label).Contains(filter)))).ToList();
            Kit.Paging(a, 12, 40, out int offset, out int limit);
            var page = issues.Skip(offset).Take(limit).ToList();
            var arr = JsonValue.NewArray();
            foreach (var issue in page)
            {
                var o = JsonValue.NewObject().Set("issue", issue.defName).Set("label", issue.label);
                Precept cur = ideo != null ? IdeoOps.IssuePrecept(ideo, issue) : null;
                if (cur != null) o.Set("current", cur.def.defName);
                if (ideo != null) o.Set("removable", cur == null || (cur.def.canRemoveInUI && !issue.HasDefaultPrecept && ideo.GetMemeThatRequiresPrecept(cur.def) == null));
                var opts = new List<string>();
                foreach (var p in plain.Where(p => p.issue == issue).OrderBy(p => p.displayOrderInIssue))
                {
                    string s = p.defName + " (" + p.label + ", " + p.impact.ToString().ToLowerInvariant() + ")";
                    if (!p.requiredMemes.NullOrEmpty()) s += " needs " + Kit.Join(p.requiredMemes.Select(m => m.defName), "/");
                    if (!p.conflictingMemes.NullOrEmpty()) s += " conflicts " + Kit.Join(p.conflictingMemes.Select(m => m.defName), "/");
                    if (ideo != null && cur?.def != p)
                    {
                        AcceptanceReport rep;
                        try { rep = ideo.CanAddPreceptAllFactions(p); } catch { rep = true; }
                        if (!rep.Accepted) s += " [blocked" + (string.IsNullOrEmpty(rep.Reason) ? "" : ": " + Kit.StripTags(rep.Reason)) + "]";
                    }
                    opts.Add(s);
                }
                o["options"] = Kit.StrArr(opts);
                arr.Add(o);
            }
            var res = ToolResult.Success("Issues " + (issues.Count == 0 ? 0 : offset + 1) + "-" + (offset + page.Count) + " of " + issues.Count +
                                         (offset + page.Count < issues.Count ? " (more: offset " + (offset + page.Count) + ")" : "") + (ideo == null ? ". No custom ideoligion to compare against yet." : "."), arr);
            return res;
        }

        // ---------- edit ----------
        static Ideo EditableIdeo(out Page_ConfigureIdeo page, out string error)
        {
            error = null;
            var ideo = IdeoOps.Locate(out var where, out page);
            var stage = PreGame.Stage();
            if (stage == SetupStage.IdeoPreset) { error = "The player is still choosing an ideoligion. Use generate_ideo_from_memes to create a custom one (it opens the editor), then edit_ideo."; return null; }
            if (ideo == null || (where != "ideoligion_editor" && where != "player_ideoligion"))
            {
                error = (stage == SetupStage.IdeoEditor ? "No ideoligion is selected in the editor yet; use generate_ideo_from_memes." : "There is no ideoligion to edit on this screen.") + " " + PreGame.StageHint(stage);
                return null;
            }
#if RW15_OR_NEWER
            if (ideo.classicMode) { error = "The player chose the classic ideoligion (no memes), which cannot be customised. Go back to the ideoligion page to pick a custom one."; return null; }
#else
            if (Find.IdeoManager != null && Find.IdeoManager.classicMode) { error = "The player chose the classic ideoligion (no memes), which cannot be customised. Go back to the ideoligion page to pick a custom one."; return null; }
#endif
            if (ideo.memes.NullOrEmpty()) { error = "The ideoligion has no memes yet (the player is picking them). Use generate_ideo_from_memes, or let the player finish the meme picker first."; return null; }
            return ideo;
        }

        static string PreviewEdit(ToolContext ctx, JsonValue a)
        {
            if (!IdeoOps.Available(out var err)) return Kit.Blocked(err);
            var ideo = EditableIdeo(out _, out err);
            if (ideo == null) return Kit.Blocked(err);
            var plan = IdeoEdit.Parse(a, ideo, out err);
            if (plan == null) return Kit.Blocked(err);
            var lines = new List<string>();
            if (plan.NewMemes != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Memes", Kit.Join(plan.NewMemes.Select(m => m.LabelCap.ToString()))));
            if (plan.NewMemes != null || plan.Reroll) lines.Add(Kit.T(plan.Reroll ? "Rimling.Editors.Ideo.PreceptsRerolled" : "Rimling.Editors.Ideo.PreceptsAdjusted"));
            if (plan.Fluid.HasValue && plan.Fluid.Value != ideo.Fluid) lines.Add(Kit.T(plan.Fluid.Value ? "Rimling.Editors.Ideo.FluidOn" : "Rimling.Editors.Ideo.FluidOff"));
            if (plan.Culture != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Culture", plan.Culture.LabelCap.ToString()));
            foreach (var ps in plan.Precepts)
            {
                if (ps.Precept == null) { lines.Add(Kit.T("Rimling.Editors.Ideo.PreceptRemoved", ps.Issue.LabelCap.ToString())); continue; }
                string line = Kit.T("Rimling.Editors.Ideo.Precept", ps.Issue.LabelCap.ToString(), ps.Precept.LabelCap.ToString());
                if (plan.NewMemes == null)
                {
                    var rep = ideo.CanAddPreceptAllFactions(ps.Precept);
                    if (!rep.Accepted) line += " (" + Kit.Problem(Kit.StripTags(rep.Reason ?? ""), true) + ")";
                }
                lines.Add(line);
            }
            if (plan.Name != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Name", plan.Name));
            if (plan.Adjective != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Adjective", plan.Adjective));
            if (plan.MemberName != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Member", plan.MemberName));
            if (plan.WillRegenerateDeities(ideo)) lines.Add(Kit.T("Rimling.Editors.Ideo.DeitiesWillChange"));
            if (plan.DeityNames != null) lines.Add(Kit.T("Rimling.Editors.Ideo.Deities", Kit.Join(plan.DeityNames)));
            return Kit.T("Rimling.Editors.Ideo.PreviewHeader", ideo.name) + "\n- " + string.Join("\n- ", lines);
        }

        static ToolResult EditIdeo(ToolContext ctx, JsonValue a)
        {
            if (!IdeoOps.Available(out var err)) return ToolResult.Fail("unavailable", err);
            if (!PreGame.CheckReady(true, out err)) return ToolResult.Fail("unavailable", err);
            var ideo = EditableIdeo(out var page, out err);
            if (ideo == null) return ToolResult.Fail("unavailable", err);
            var plan = IdeoEdit.Parse(a, ideo, out err);
            if (plan == null) return ToolResult.Fail("invalid_args", err);

            var closed = PreGame.CloseTransient(true, false);
            if (page != null) IdeoUIUtility.SetSelected(ideo);
            var snap = IdeoOps.Snapshot.Take(ideo);
            string incompatBefore = IdeoOps.IncompatibleKey(ideo);
            List<string> changes;
            try { changes = plan.Apply(ideo, out err); }
            catch (Exception e)
            {
                RLog.Exception("edit_ideo", e);
                SafeRestore(snap);
                return ToolResult.Fail("failed", "The ideoligion could not be changed (" + e.Message + "); nothing was changed.");
            }
            if (changes == null) { SafeRestore(snap); return ToolResult.Fail("invalid_args", "Rejected, nothing was changed: " + err); }
            string incompatAfter = IdeoOps.IncompatibleKey(ideo);
            if (incompatAfter != null && incompatAfter != incompatBefore)
            {
                SafeRestore(snap);
                return ToolResult.Fail("invalid_args", "Rejected, nothing was changed: the result would contain incompatible precepts (" + incompatAfter + "). Choose a different combination.");
            }
            if (page != null) IdeoUIUtility.SetSelected(ideo);
            PreGame.RequestUnfocus();

            var info = new List<string>(plan.Warnings);
            if (closed.Count > 0) info.Add("Closed open dialogs: " + Kit.Join(closed) + ".");
            if (PreGame.HasPawns) info.Add("The colonists already exist and keep their look and apparel; reroll_starting_pawn applies ideoligion-based generation.");
            var problems = IdeoOps.Problems(ideo);
            if (problems.Count > 0) info.Add("Still to fix before Next: " + Kit.Join(problems, " "));
            var res = ToolResult.Success("Ideoligion '" + ideo.name + "' updated (" + changes.Count + " changes). " + Kit.Join(info, " "), IdeoOps.Summary(ideo, false));
            res.Changes.AddRange(changes);
            var p = page;
            res.WithUndo(() =>
            {
                PreGame.EnsureStillInSetup();
                if (Find.World == null || !Find.IdeoManager.IdeosListForReading.Contains(snap.Target)) throw new InvalidOperationException(Kit.T("Rimling.Editors.UndoGone"));
                PreGame.CloseTransient(true, false);
                snap.Restore();
                if (p != null && Find.WindowStack.IsOpen(p)) IdeoUIUtility.SetSelected(snap.Target);
                PreGame.RequestUnfocus();
            }, Kit.T("Rimling.Editors.Ideo.Undo"));
            return res;
        }

        static void SafeRestore(IdeoOps.Snapshot snap)
        {
            try { snap.Restore(); } catch (Exception e) { RLog.Exception("edit_ideo rollback", e); }
        }

        // ---------- generate ----------
        sealed class GenPlan { public List<MemeDef> Forced; public bool Fluid; public string Name; public Page Page; public SetupStage Stage; public List<string> Warnings = new List<string>(); }

        static GenPlan ParseGenerate(JsonValue a, out string error)
        {
            error = null;
            if (!IdeoOps.Available(out error)) return null;
            var stage = PreGame.Stage(out var top);
            if (stage != SetupStage.IdeoPreset && stage != SetupStage.IdeoEditor)
            {
                error = stage == SetupStage.StartingPawns || stage == SetupStage.OtherConfigPage
                    ? "The colonists already exist; use edit_ideo to change memes of the current ideoligion (keeps the colonists)."
                    : "generate_ideo_from_memes works on the ideoligion page or in the ideoligion editor. Current screen: " + PreGame.StageId(stage) + ". " + PreGame.StageHint(stage);
                return null;
            }
            var g = new GenPlan { Page = top, Stage = stage };
            var memes = new List<MemeDef>();
            foreach (var q in Kit.StrList(a, "memes")) { var m = IdeoOps.FindMeme(q, out error); if (m == null) return null; if (!memes.Contains(m)) memes.Add(m); }
            if (memes.Count == 0) { error = "Give at least one normal meme (see list_memes)."; return null; }
            g.Fluid = a.GetBool("fluid") || top is Page_ConfigureFluidIdeo;
            if (top is Page_ConfigureFluidIdeo && Kit.OptBool(a, "fluid") == false) g.Warnings.Add("The player is configuring a fluid ideoligion, so the new one is fluid too.");
            var fac = Faction.OfPlayerSilentFail?.def;
            var required = fac?.requiredMemes ?? new List<MemeDef>();
            g.Forced = memes.Where(m => !required.Contains(m)).ToList();
            var check = required.Concat(g.Forced).ToList();
            error = IdeoOps.ValidateMemes(null, check, null, g.Fluid, true);
            if (error != null) return null;
            foreach (var m in g.Forced) { string why = null; if (fac != null && !IdeoUtility.IsMemeAllowedFor(m, fac)) why = "not allowed for " + fac.label; if (why != null) g.Warnings.Add(m.defName + ": " + why + " (the vanilla editor still allows it)."); }
            if (a.Has("name"))
            {
                g.Name = a.GetString("name", "").Trim();
                if (g.Name.Length == 0 || g.Name.Length > 40 || !System.Text.RegularExpressions.Regex.IsMatch(g.Name, "^[\\p{L}0-9 '\\-]*$")) { error = "name must be 1-40 letters, digits, spaces, apostrophes or dashes."; return null; }
            }
            return g;
        }

        static string PreviewGenerate(ToolContext ctx, JsonValue a)
        {
            var g = ParseGenerate(a, out var err);
            if (g == null) return Kit.Blocked(err);
            return Kit.T(g.Fluid ? "Rimling.Editors.Ideo.GenPreviewFluid" : "Rimling.Editors.Ideo.GenPreview", Kit.Join(g.Forced.Select(m => m.LabelCap.ToString())));
        }

        static ToolResult Generate(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            var g = ParseGenerate(a, out err);
            if (g == null) return ToolResult.Fail("invalid_args", err);
            PreGame.CloseTransient(true, false);

            Ideo ideo;
            try
            {
                ideo = IdeoGenerator.GenerateIdeo(new IdeoGenerationParms(Find.FactionManager.OfPlayer.def, false, null, null, g.Forced, false, true, g.Fluid));
                if (g.Fluid) ideo.Fluid = true;
                if (g.Name != null) { ideo.name = g.Name; ideo.MakeMemeberNamePluralDirty(); ideo.RegenerateAllPreceptNames(); }
            }
            catch (Exception e) { RLog.Exception("generate_ideo_from_memes", e); return ToolResult.Fail("failed", "Generating the ideoligion failed: " + e.Message); }

            try
            {
                if (g.Stage == SetupStage.IdeoPreset && g.Page is Page_ChooseIdeoPreset preset) OpenEditorWith(preset, ideo, g.Fluid);
                else if (g.Page is Page_ConfigureIdeo ed)
                {
                    ed.SelectOrMakeNewIdeo(ideo);
                    if (g.Fluid) ideo.Fluid = true;
                    Find.IdeoManager.RemoveUnusedStartingIdeos();
                    IdeoUIUtility.SetSelected(ideo);
                }
            }
            catch (Exception e) { RLog.Exception("generate_ideo_from_memes open", e); return ToolResult.Fail("failed", "The ideoligion was generated but could not be shown in the editor: " + e.Message); }
            PreGame.RequestUnfocus();

            var info = new List<string>(g.Warnings);
            var problems = IdeoOps.Problems(ideo);
            if (problems.Count > 0) info.Add("Still to fix before Next: " + Kit.Join(problems, " "));
            var res = ToolResult.Success("Created ideoligion '" + ideo.name + "' and opened it in the ideoligion editor. The player can adjust it or press Next. " + Kit.Join(info, " "), IdeoOps.Summary(ideo, false));
            res.Changes.Add(Kit.T("Rimling.Editors.Ideo.Generated", ideo.name, Kit.Join(ideo.memes.Select(m => m.LabelCap.ToString()))));
            return res;
        }

        // Replicates Page_ChooseIdeoPreset.DoCustomize + SelectOrMakeNewIdeo with our ideoligion (research §3.4).
        static void OpenEditorWith(Page_ChooseIdeoPreset page, Ideo ideo, bool fluid)
        {
            Find.IdeoManager.classicMode = false;
            foreach (var i in Find.IdeoManager.IdeosListForReading) i.initialPlayerIdeo = false;
            Faction.OfPlayer.ideos.RemoveAll();
            Find.IdeoManager.RemoveUnusedStartingIdeos();
            Page_ConfigureIdeo ed = fluid ? new Page_ConfigureFluidIdeo() : new Page_ConfigureIdeo();
            ed.SelectOrMakeNewIdeo(ideo);
            if (fluid) ed.ideo.Fluid = true;
            ed.prev = page;
            ed.next = page.next;
            if (page.next != null) page.next.prev = ed;
            Find.WindowStack.Add(ed);
            page.Close();
        }
    }
}
