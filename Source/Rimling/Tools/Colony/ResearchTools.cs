using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_research (read) and set_research (help): mirrors the Research tab's start button.
    [RimlingToolProvider]
    public static class ResearchTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_research",
                Category = ReadCategory,
                Description = "Research status: the current project with progress, projects that can be started right now (cheapest first, with what they unlock), " +
                              "and optionally projects that are blocked (with the reason: missing prerequisite, bench, techprints...). Use before set_research.",
                ParametersSchema = Schema.Object()
                    .Prop("filter", Schema.String("Optional text to search in project names (e.g. 'electric')."))
                    .Prop("limit", Schema.Integer("Max projects to list (default 15).", 1, 40))
                    .Prop("include_blocked", Schema.Boolean("Also list blocked projects whose prerequisites are done (default false)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => GetResearch(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_research",
                Category = Category,
                Description = "Start researching a project (like pressing 'Research' in the Research tab). Only projects that can start now are accepted; " +
                              "the error explains what is missing otherwise. Progress on the previous project is kept. queue: up to 5 projects that start one after " +
                              "another when the current one finishes (replaces the queue; [] clears it; a queued project may wait for its prerequisites). " +
                              "Plan a sensible order so research never stalls.",
                ParametersSchema = Schema.Object()
                    .Prop("project", Schema.String("defName (preferred, from get_research) or name of the research project to start now."))
                    .Prop("queue", Schema.Array(Schema.String("Project defName or name."), "Projects to research next, in order (max 5).", 5))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) =>
                {
                    if (string.IsNullOrEmpty(a.GetString("project"))) return Tx("PreviewResearchQueue");
                    var err = Plan(a, out var proj, out _); return PreviewOrProblem(err, () => Tx("PreviewResearch", Strip(proj.LabelCap)));
                },
                Execute = (ctx, a) => SetResearch(a)
            });
        }

        // Mirrors MainTabWindow_Research.DrawStartButton's locked reasons (English, model-facing).
        public static List<string> LockedReasons(ResearchProjectDef r)
        {
            var l = new List<string>();
            try
            {
                if (r.IsFinished) { l.Add("already finished"); return l; }
                if (!r.PrerequisitesCompleted)
                {
                    var missing = (r.prerequisites ?? new List<ResearchProjectDef>()).Concat(r.hiddenPrerequisites ?? new List<ResearchProjectDef>())
                        .Where(x => x != null && !x.IsFinished).Select(x => x.defName + " (" + Strip(x.LabelCap) + ")");
                    l.Add("needs research first: " + string.Join(", ", missing));
                }
                if (!r.TechprintRequirementMet) l.Add("needs techprints " + r.TechprintsApplied + "/" + r.TechprintCount);
                if (r.requiredResearchBuilding != null && !r.PlayerHasAnyAppropriateResearchBench) l.Add("needs a " + Strip(r.requiredResearchBuilding.LabelCap) + " (and its facilities)");
                if (!r.PlayerMechanitorRequirementMet) l.Add("needs a mechanitor");
#if RW15_OR_NEWER
                if (!r.AnalyzedThingsRequirementsMet) l.Add("needs something studied first");
#endif
#if RW16
                if (!r.InspectionRequirementsMet) l.Add("needs an inspection first");
#endif
#if RW15_OR_NEWER
                if (r.IsHidden) l.Add("hidden");
#endif
            }
            catch (Exception e) { LogOnce("locked reasons", e); }
            if (l.Count == 0) l.Add("not available right now");
            return l;
        }

        static JsonValue ProjectJson(ResearchProjectDef r, bool withUnlocks)
        {
            var o = JsonValue.NewObject().Set("defName", r.defName).Set("label", Strip(r.LabelCap)).Set("cost", (int)Math.Round(r.CostApparent));
            try { o.Set("tech", r.techLevel.ToString().ToLowerInvariant()); } catch { }
            try { float pr = r.ProgressPercent; if (pr > 0f) o.Set("progress", Pct(pr)); } catch { }
            if (withUnlocks)
            {
                try
                {
                    var un = r.UnlockedDefs.Where(d => d != null && !string.IsNullOrEmpty(d.label)).Select(d => Strip(d.LabelCap)).Distinct().Take(4).ToList();
                    if (un.Count > 0) o["unlocks"] = StrArray(un);
                }
                catch { }
            }
            return o;
        }

#if RW15_OR_NEWER
        static bool NormalProject(ResearchProjectDef r) => r != null && r.baseCost > 0f && r.knowledgeCategory == null;
#else
        static bool NormalProject(ResearchProjectDef r) => r != null && r.baseCost > 0f;
#endif

        static ToolResult GetResearch(JsonValue a)
        {
            if (!RequireMap(out _, out var fail)) return fail;
            int limit = Mathf.Clamp(a.GetInt("limit", 15), 1, 40);
            string filter = a.GetString("filter");
            bool blocked = a.GetBool("include_blocked");
            var rm = Find.ResearchManager;
            var data = JsonValue.NewObject();

            var cur = rm.GetProject();
            if (cur != null)
            {
                var c = ProjectJson(cur, true);
                c.Set("progress", Pct(cur.ProgressPercent));
                data["current"] = c;
            }
            else data.Set("current", "none");

            var all = DefDatabase<ResearchProjectDef>.AllDefsListForReading.Where(NormalProject).ToList();
            data.Set("finished", all.Count(r => r.IsFinished)).Set("total", all.Count);
            bool Match(ResearchProjectDef r) => string.IsNullOrEmpty(filter) ||
                (r.label != null && r.label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) || r.defName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

            var available = all.Where(r => !r.IsFinished && Match(r)).Where(r => { try { return r.CanStartNow; } catch { return false; } })
                               .OrderBy(r => r.CostApparent).ToList();
            var arr = JsonValue.NewArray();
            foreach (var r in available.Take(limit)) arr.Add(ProjectJson(r, true));
            data["available"] = arr;
            if (available.Count > limit) data.Set("availableNotListed", available.Count - limit);
            // cheapest projects that actually unlock something new: a good default suggestion
            var suggested = available.Where(r => { try { return r.UnlockedDefs.Any(); } catch { return false; } }).Take(3).Select(r => r.defName).ToList();
            if (suggested.Count > 0) data["suggested"] = StrArray(suggested);

            if (blocked)
            {
                var bl = JsonValue.NewArray();
#if RW15_OR_NEWER
                foreach (var r in all.Where(r => !r.IsFinished && Match(r) && !r.IsHidden && r.PrerequisitesCompleted && !SafeCanStart(r)).OrderBy(r => r.CostApparent).Take(10))
#else
                foreach (var r in all.Where(r => !r.IsFinished && Match(r) && r.PrerequisitesCompleted && !SafeCanStart(r)).OrderBy(r => r.CostApparent).Take(10))
#endif
                    bl.Add(ProjectJson(r, false).Set("blockedBy", string.Join("; ", LockedReasons(r))));
                data["blocked"] = bl;
            }
            string text = (cur != null ? "Researching " + Strip(cur.LabelCap) + " (" + Pct(cur.ProgressPercent) + "%). " : "Nothing is being researched. ") +
                          available.Count + " projects can be started" + (string.IsNullOrEmpty(filter) ? "" : " matching '" + filter + "'") + ". Queue: " + Rimling.Core.ResearchAssist.Describe() + ".";
            return ToolResult.Success(text, data);
        }

        static bool SafeCanStart(ResearchProjectDef r) { try { return r.CanStartNow; } catch { return false; } }

        // Validation shared by preview and execute. Returns null when OK.
        static ToolResult Plan(JsonValue a, out ResearchProjectDef proj, out string note)
        {
            proj = null;
            note = null;
            if (!RequireMap(out _, out var fail)) return fail;
            proj = Refs.FindDef<ResearchProjectDef>(a.GetString("project"), r => r.baseCost > 0f, out var err, "research project");
            if (proj == null) return NotFound(err + " Use get_research to see project defNames.");
            if (proj.IsFinished) return Invalid(proj.defName + " is already finished.");
            if (!SafeCanStart(proj)) return Invalid("Can't start " + Strip(proj.LabelCap) + " yet: " + string.Join("; ", LockedReasons(proj)) + ".");
            return null;
        }

        static ToolResult SetQueue(JsonValue a, out string text)
        {
            text = null;
            var list = a?["queue"];
            if (list == null || !list.IsArray) return null;
            var q = Rimling.Core.ResearchAssist.Queue;
            if (q == null) return ToolResult.Fail("unavailable", "Needs a loaded game.");
            var names = new List<string>();
            foreach (var v in list.Arr)
            {
                var p = Refs.FindDef<ResearchProjectDef>(v.AsString(""), r => r.baseCost > 0f, out var err, "research project");
                if (p == null) return NotFound(err + " Use get_research to see project defNames.");
                if (p.IsFinished) continue;
                if (!names.Contains(p.defName)) names.Add(p.defName);
                if (names.Count >= Rimling.Core.ResearchAssist.MaxQueue) break;
            }
            var old = new List<string>(q);
            q.Clear(); q.AddRange(names);
            text = "Research queue: " + Rimling.Core.ResearchAssist.Describe() + ".";
            var r = ToolResult.Success(text);
            r.WithChange(Tx("ChangeResearchQueue", Rimling.Core.ResearchAssist.Describe()));
            r.WithUndo(() => { var qq = Rimling.Core.ResearchAssist.Queue; if (qq != null) { qq.Clear(); qq.AddRange(old); } }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult SetResearch(JsonValue a)
        {
            bool hasProject = !string.IsNullOrEmpty(a?.GetString("project"));
            var qr = SetQueue(a, out _);
            if (qr != null && (!qr.Ok || !hasProject)) return qr;
            if (!hasProject) return Invalid("Give project and/or queue.");
            var res = SetResearchNow(a);
            if (qr != null && res.Ok) { res.Text += " " + qr.Text; foreach (var c in qr.Changes) res.WithChange(c); }
            return res;
        }

        static ToolResult SetResearchNow(JsonValue a)
        {
            var err = Plan(a, out var proj, out _);
            if (err != null) return err;
            var rm = Find.ResearchManager;
#if RW15_OR_NEWER
            var old = rm.GetProject(proj.knowledgeCategory);
#else
            var old = rm.GetProject();
#endif
            if (old == proj) return ToolResult.Success(Strip(proj.LabelCap) + " is already being researched; nothing changed.");
            rm.SetCurrentProject(proj);
            try { SoundDefOf.ResearchStart.PlayOneShotOnCamera(); } catch { }
            string oldLabel = old != null ? Strip(old.LabelCap) : Tx("Nothing");
            var r = ToolResult.Success("Now researching " + Strip(proj.LabelCap) + " (" + Pct(proj.ProgressPercent) + "% done, cost " + (int)proj.CostApparent + ").");
            r.WithChange(Tx("ChangeResearch", oldLabel, Strip(proj.LabelCap)));
            bool noBench = false;
            try { noBench = !MapContext.Current.listerBuildings.allBuildingsColonist.Any(b => b is Building_ResearchBench); } catch { }
            if (noBench) r.Text += " Warning: the colony has no research bench, so nobody can research yet.";
#if RW15_OR_NEWER
            var cat = proj.knowledgeCategory;
#endif
            r.WithUndo(() =>
            {
                var manager = Find.ResearchManager;
                if (manager == null) return;
                if (old != null && !old.IsFinished) manager.SetCurrentProject(old);
#if RW15_OR_NEWER
                else if (manager.GetProject(cat) == proj) manager.StopProject(proj);
#else
                else if (manager.GetProject() == proj) manager.StopProject(proj);
#endif
            }, Tx("UndoResearch", oldLabel));
            return r;
        }
    }
}
