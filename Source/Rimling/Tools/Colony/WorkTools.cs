using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // set_work_priorities and set_schedule (Work tab / Schedule tab), both fully undoable.
    [RimlingToolProvider]
    public static class WorkTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "set_work_priorities",
                Category = Category,
                Description = "Change work priorities like in the Work tab. priority: 1 = highest ... 4 = lowest, 0 = don't do this work. " +
                              "pawn may be \"all\" to change every colonist who is capable. Priorities 1, 2 and 4 need manual priorities; they are switched on " +
                              "automatically (existing jobs stay at their stored value) unless enable_manual_priorities is false. Check get_work_table first.",
                ParametersSchema = Schema.Object()
                    .Prop("changes", Schema.Array(Schema.Object()
                        .Prop("pawn", Schema.Ref("Colonist, or \"all\""), true)
                        .Prop("work", Schema.String("Work type, e.g. Cooking, Hauling, Growing, Doctor, Research (name or defName)."), true)
                        .Prop("priority", Schema.Integer("0 = off, 1 = highest, 4 = lowest.", 0, 4), true)
                        .Build(), "List of priority changes.", 80), true)
                    .Prop("enable_manual_priorities", Schema.Boolean("Default: turned on automatically when needed. false = never switch it on."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanWork(a, out var plan); return PreviewOrProblem(err, () => DescribeWork(plan)); },
                Execute = (ctx, a) => SetWork(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_schedule",
                Category = Category,
                Description = "Change daily schedules (Schedule tab). Each entry sets one hour (hour) or a range of hours (from..to, inclusive, may wrap past midnight) to an " +
                              "assignment: anything, work, joy (recreation), sleep or meditate (Royalty). Hours are local map time 0-23. Use pawn \"all\" for every colonist. " +
                              "Tips: the default is sleep 22-5 and anything otherwise; 1-2 hours of joy before bed keeps recreation up; night owls are happier " +
                              "working at night and sleeping by day; a staggered shift keeps someone awake to react at night.",
                ParametersSchema = Schema.Object()
                    .Prop("pawn", Schema.Ref("Colonist, or \"all\""))
                    .Prop("pawns", Schema.Array(Schema.Ref("Colonist"), "Several colonists (alternative to pawn).", 40))
                    .Prop("hours", Schema.Array(Schema.Object()
                        .Prop("hour", Schema.Integer("A single hour 0-23.", 0, 23))
                        .Prop("from", Schema.Integer("Range start hour 0-23 (inclusive).", 0, 23))
                        .Prop("to", Schema.Integer("Range end hour 0-23 (inclusive).", 0, 23))
                        .Prop("assignment", Schema.Enum("What to do in these hours.", "anything", "work", "joy", "sleep", "meditate"), true)
                        .Build(), "Hours to change.", 48), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanSchedule(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewSchedule", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 5), plan.summary)); },
                Execute = (ctx, a) => SetSchedule(a)
            });
        }

        // ===================== work priorities =====================
        sealed class WorkChange { public Pawn pawn; public WorkTypeDef work; public int oldRaw; public int prio; }
        sealed class WorkPlan { public List<WorkChange> changes = new List<WorkChange>(); public bool enableManual; public bool manualNeededButOff; public List<string> skipped = new List<string>(); }

        public static WorkTypeDef FindWorkType(string q, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(q)) { error = "work is required."; return null; }
            q = q.Trim();
            foreach (var w in DefDatabase<WorkTypeDef>.AllDefsListForReading)
            {
                if (string.Equals(w.defName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(w.labelShort, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(w.label, q, StringComparison.OrdinalIgnoreCase) || string.Equals(w.gerundLabel, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(w.pawnLabel, q, StringComparison.OrdinalIgnoreCase))
                    return w;
            }
            var partial = DefDatabase<WorkTypeDef>.AllDefsListForReading.Where(w => q.Length >= 3 &&
                ((w.labelShort ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || w.defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            if (partial.Count == 1) return partial[0];
            error = "Unknown work type '" + q + "'. Work types: " + string.Join(", ", PawnInfo.VisibleWorkTypes().Select(PawnInfo.WorkLabel)) + ".";
            return null;
        }

        static string PrioText(int p) => p == 0 ? Tx("Off") : p.ToString();

        static ToolResult PlanWork(JsonValue a, out WorkPlan plan)
        {
            plan = new WorkPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var items = Items(a["changes"]);
            if (items.Count == 0) return Invalid("changes must list at least one {pawn, work, priority}.");
            var refs = new Refs(map);
            var byKey = new Dictionary<(Pawn, WorkTypeDef), WorkChange>();
            foreach (var it in items)
            {
                if (!it.IsObject) return Invalid("Each change must be an object {pawn, work, priority}.");
                var w = FindWorkType(it.GetString("work"), out var werr);
                if (w == null) return Invalid(werr);
                if (!TryGetInt(it, "priority", out int prio) || prio < 0 || prio > 4) return Invalid("priority must be a number 0-4 (0 = off, 1 = highest).");
                var pawns = new List<Pawn>();
                bool all = string.Equals(it.GetString("pawn")?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
                if (!refs.TryPawns(it["pawn"], pawns, out var perr)) return NotFound(perr);
                foreach (var p in pawns)
                {
                    if (p.workSettings == null || !p.workSettings.EverWork || !p.RaceProps.Humanlike)
                    {
                        if (all) continue;
                        return Invalid(Label(p) + " (" + PawnInfo.Status(p) + ") has no work settings that can be changed.");
                    }
                    if (prio != 0 && p.WorkTypeIsDisabled(w))
                    {
                        if (all) { plan.skipped.Add(Label(p)); continue; }
                        return Invalid(Label(p) + " is incapable of " + PawnInfo.WorkLabel(w) + " (backstory, traits or genes). Pick someone else.");
                    }
                    byKey[(p, w)] = new WorkChange { pawn = p, work = w, oldRaw = PawnInfo.RawPriority(p, w), prio = prio };
                }
            }
            plan.changes = byKey.Values.ToList();
            if (plan.changes.Count == 0) return Invalid("Nobody can do that work.");
            bool manualOn = Find.PlaySettings.useWorkPriorities;
            bool needed = plan.changes.Any(c => c.prio == 1 || c.prio == 2 || c.prio == 4);
            var flag = a["enable_manual_priorities"];
            bool? wanted = flag == null || flag.IsNull ? (bool?)null : flag.AsBool();
            if (!manualOn && (wanted == true || (wanted == null && needed))) plan.enableManual = true;
            if (!manualOn && needed && wanted == false) plan.manualNeededButOff = true;
            return null;
        }

        static List<string> WorkLines(WorkPlan plan) =>
            plan.changes.Select(c => Tx("ChangeWork", Label(c.pawn), PawnInfo.WorkLabel(c.work), PrioText(c.oldRaw), PrioText(c.prio))).ToList();

        static string DescribeWork(WorkPlan plan)
        {
            var s = Tx("PreviewWork", JoinLimited(WorkLines(plan), 6));
            if (plan.enableManual) s += " " + Tx("PreviewManualOn");
            return s;
        }

        static ToolResult SetWork(JsonValue a)
        {
            var err = PlanWork(a, out var plan);
            if (err != null) return err;
            var applied = new List<WorkChange>();
            foreach (var c in plan.changes)
            {
                if (c.oldRaw == c.prio) continue;
                c.pawn.workSettings.SetPriority(c.work, c.prio);
                applied.Add(c);
            }
            bool manualChanged = false;
            if (plan.enableManual && !Find.PlaySettings.useWorkPriorities)
            {
                SetManualPriorities(true);
                manualChanged = true;
            }
            var r = ToolResult.Success(applied.Count + " work priorities changed" + (manualChanged ? "; manual priorities were switched ON" : "") + ".");
            foreach (var c in applied) r.WithChange(Tx("ChangeWork", Label(c.pawn), PawnInfo.WorkLabel(c.work), PrioText(c.oldRaw), PrioText(c.prio)));
            if (manualChanged) r.WithChange(Tx("ChangeManualOn"));
            int unchanged = plan.changes.Count - applied.Count;
            if (unchanged > 0) r.Text += " " + unchanged + " already had that value.";
            if (plan.skipped.Count > 0) r.Text += " Skipped (incapable): " + string.Join(", ", plan.skipped.Distinct()) + ".";
            if (plan.manualNeededButOff) r.Text += " Note: manual priorities are OFF, so 1-4 all simply mean 'enabled'.";
            if (applied.Count == 0 && !manualChanged) return r;
            r.WithUndo(() =>
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    var c = applied[i];
                    if (c.pawn == null || c.pawn.Destroyed || c.pawn.workSettings == null || !c.pawn.workSettings.EverWork) continue;
                    if (c.oldRaw != 0 && c.pawn.WorkTypeIsDisabled(c.work)) continue;
                    c.pawn.workSettings.SetPriority(c.work, c.oldRaw);
                }
                if (manualChanged && Find.PlaySettings.useWorkPriorities) SetManualPriorities(false);
            }, Tx("UndoRestore"));
            return r;
        }

        // Mirrors MainTabWindow_Work.DoManualPrioritiesCheckbox.
        public static void SetManualPriorities(bool on)
        {
            if (Find.PlaySettings.useWorkPriorities == on) return;
            Find.PlaySettings.useWorkPriorities = on;
            foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_Alive)
                if (p.Faction == Faction.OfPlayer && p.workSettings != null) p.workSettings.Notify_UseWorkPrioritiesChanged();
        }

        // ===================== schedule =====================
        sealed class SchedulePlan { public List<Pawn> pawns = new List<Pawn>(); public TimeAssignmentDef[] hours = new TimeAssignmentDef[24]; public string summary; }

        public static TimeAssignmentDef FindAssignment(string q, out string error)
        {
            error = null;
            q = (q ?? "").Trim().ToLowerInvariant();
            TimeAssignmentDef res = null;
            switch (q)
            {
                case "anything": case "any": res = TimeAssignmentDefOf.Anything; break;
                case "work": res = TimeAssignmentDefOf.Work; break;
                case "joy": case "recreation": case "rec": res = TimeAssignmentDefOf.Joy; break;
                case "sleep": res = TimeAssignmentDefOf.Sleep; break;
                case "meditate": case "meditation":
                    res = TimeAssignmentDefOf.Meditate;
                    if (res == null) { error = "Meditate needs the Royalty DLC."; return null; }
                    break;
            }
            if (res == null && q.Length > 0)
                res = DefDatabase<TimeAssignmentDef>.AllDefsListForReading.FirstOrDefault(d =>
                    string.Equals(d.defName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(d.label, q, StringComparison.OrdinalIgnoreCase));
            if (res == null) error = "Unknown assignment '" + q + "'. Use anything, work, joy, sleep or meditate.";
            return res;
        }

        static ToolResult PlanSchedule(JsonValue a, out SchedulePlan plan)
        {
            plan = new SchedulePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            JsonValue pawnArg = a.Has("pawns") ? a["pawns"] : a["pawn"];
            if (pawnArg == null || pawnArg.IsNull) return Invalid("Give pawn (id, name or \"all\") or pawns.");
            if (!refs.TryPawns(pawnArg, plan.pawns, out var perr)) return NotFound(perr);
            if (HasAll(pawnArg)) plan.pawns.RemoveAll(p => p.timetable == null);
            foreach (var p in plan.pawns)
                if (p.timetable == null) return Invalid(Label(p) + " (" + PawnInfo.Status(p) + ") has no schedule.");
            if (plan.pawns.Count == 0) return Invalid("Nobody here has a schedule.");

            var entries = Items(a["hours"]);
            if (entries.Count == 0) return Invalid("hours must list at least one {hour or from/to, assignment}.");
            foreach (var e in entries)
            {
                if (!e.IsObject) return Invalid("Each hours entry must be an object.");
                var ta = FindAssignment(e.GetString("assignment"), out var aerr);
                if (ta == null) return Invalid(aerr);
                int from, to;
                if (TryGetInt(e, "hour", out int h)) { from = to = h; }
                else if (TryGetInt(e, "from", out from) && TryGetInt(e, "to", out to)) { }
                else return Invalid("Each hours entry needs hour, or from and to.");
                if (from < 0 || from > 23 || to < 0 || to > 23) return Invalid("Hours must be 0-23.");
                for (int x = from, guard = 0; guard < 24; x = (x + 1) % 24, guard++)
                {
                    plan.hours[x] = ta;
                    if (x == to) break;
                }
            }
            plan.summary = Summarize(plan.hours);
            return null;
        }

        // "22:00-05:59 Sleep, 06:00-06:59 Joy" (assignment labels come localized from the game).
        static string Summarize(TimeAssignmentDef[] hours)
        {
            var parts = new List<string>();
            int start = -1;
            for (int i = 0; i <= 24; i++)
            {
                var cur = i < 24 ? hours[i] : null;
                var prev = start >= 0 ? hours[start] : null;
                if (start >= 0 && cur != prev)
                {
                    parts.Add(start.ToString("00") + ":00-" + (i - 1).ToString("00") + ":59 " + Strip(prev.LabelCap));
                    start = -1;
                }
                if (start < 0 && cur != null) start = i;
            }
            return string.Join(", ", parts);
        }

        static ToolResult SetSchedule(JsonValue a)
        {
            var err = PlanSchedule(a, out var plan);
            if (err != null) return err;
            var snapshots = new List<(Pawn pawn, List<TimeAssignmentDef> times)>();
            foreach (var p in plan.pawns)
            {
                snapshots.Add((p, new List<TimeAssignmentDef>(p.timetable.times)));
                for (int h = 0; h < 24; h++)
                    if (plan.hours[h] != null) p.timetable.SetAssignment(h, plan.hours[h]);
            }
            var r = ToolResult.Success("Schedule changed for " + plan.pawns.Count + " pawn(s): " + plan.summary + ".");
            foreach (var p in plan.pawns) r.WithChange(Tx("ChangeSchedule", Label(p), plan.summary));
            r.WithUndo(() =>
            {
                foreach (var s in snapshots)
                {
                    if (s.pawn == null || s.pawn.Destroyed || s.pawn.timetable == null) continue;
                    for (int h = 0; h < 24 && h < s.times.Count; h++) s.pawn.timetable.SetAssignment(h, s.times[h]);
                }
            }, Tx("UndoRestore"));
            return r;
        }
    }
}
