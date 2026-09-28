using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // draft and move_pawn: the combat/emergency orders a player gives with the Draft button and right-click "Go here".
    [RimlingToolProvider]
    public static class PawnOrderTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "draft",
                Category = Category,
                Description = "Draft (drafted=true) or release (drafted=false) colonists, like the Draft button. Drafted pawns stop working, eating and sleeping " +
                              "until released, so release them after the danger. Use \"all\" for every colonist on the map. Undo restores the draft state (interrupted jobs are not resumed).",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Colonist, or \"all\""), "Who to draft/release.", 40), true)
                    .Prop("drafted", Schema.Boolean("true = draft, false = release."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanDraft(a, out var plan); return PreviewOrProblem(err, () => Tx(plan.drafted ? "PreviewDraft" : "PreviewUndraft", JoinLimited(plan.change.Select(p => Label(p)).ToList(), 6))); },
                Execute = (ctx, a) => Draft(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "move_pawn",
                Category = Category,
                Description = "Order drafted pawns to walk to a cell (right-click 'Go here'). Pawns must be drafted; set draft_if_needed=true to draft them first. " +
                              "Several pawns get neighbouring cells. Cells near the map edge are moved inwards so nobody leaves the map by accident.",
                ParametersSchema = Schema.Object()
                    .Prop("pawn", Schema.Ref("The pawn to move"))
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn"), "Several pawns (alternative to pawn).", 20))
                    .Prop("x", Schema.Integer("Target cell x."), true)
                    .Prop("z", Schema.Integer("Target cell z."), true)
                    .Prop("draft_if_needed", Schema.Boolean("Draft undrafted pawns first (default false)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanMove(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewMove", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), CellText(plan.dest)) + (plan.toDraft.Count > 0 ? " " + Tx("PreviewMoveDraft") : "")); },
                Execute = (ctx, a) => Move(ctx, a)
            });
        }

        static string Draftability(Pawn p, bool forDraft)
        {
            if (p.drafter == null || !p.drafter.ShowDraftGizmo) return Label(p) + " can't be drafted (" + PawnInfo.Status(p) + ").";
            if (!p.Spawned) return Label(p) + " is not on the map right now.";
            if (forDraft && p.Downed) return Label(p) + " is downed.";
            if (forDraft && p.InMentalState) return Label(p) + " is having a mental break and won't take orders.";
            return null;
        }

        // ---------------- draft ----------------
        sealed class DraftPlan { public bool drafted; public List<Pawn> change = new List<Pawn>(); public List<string> skipped = new List<string>(); public int already; }

        static ToolResult PlanDraft(JsonValue a, out DraftPlan plan)
        {
            plan = new DraftPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!a.Has("drafted")) return Invalid("drafted (true/false) is required.");
            plan.drafted = a.GetBool("drafted");
            var refs = new Refs(map);
            var pawns = new List<Pawn>();
            bool hasAll = HasAll(a["pawns"] ?? a["pawn"]);
            if (!refs.TryPawns(a["pawns"] ?? a["pawn"], pawns, out var perr)) return NotFound(perr);
            foreach (var p in pawns)
            {
                var why = Draftability(p, plan.drafted);
                if (why != null)
                {
                    if (hasAll && p.Faction == Faction.OfPlayer) { plan.skipped.Add(Label(p)); continue; }
                    return Invalid(why);
                }
                if (p.Drafted == plan.drafted) { plan.already++; continue; }
                plan.change.Add(p);
            }
            if (plan.change.Count == 0 && plan.already == 0) return Invalid("None of these pawns can be " + (plan.drafted ? "drafted" : "released") + " right now.");
            return null;
        }

        static bool TrackRecovery(ToolContext ctx) => ToolRegistry.IsFairAutopilot(ctx) && Rimling.Brain.CombatWatcher.AnyFight;
        static void NoteDraft(ToolContext ctx, Pawn p, bool before, bool after)
        {
            if (!TrackRecovery(ctx) || before == after) return;
            CombatRecoveryState.Note("draft:" + p.thingIDNumber, before ? "drafted" : "undrafted", after ? "drafted" : "undrafted",
                (before ? "draft" : "undraft") + " " + Label(p) + " (id " + p.thingIDNumber + ") back to its pre-fight state");
        }

        static ToolResult Draft(ToolContext ctx, JsonValue a)
        {
            var err = PlanDraft(a, out var plan);
            if (err != null) return err;
            if (plan.change.Count == 0) return ToolResult.NoChange("All of them are already " + (plan.drafted ? "drafted" : "undrafted") + "; nothing changed.");
            var done = new List<Pawn>();
            foreach (var p in plan.change)
            {
                p.drafter.Drafted = plan.drafted;
                if (p.Drafted == plan.drafted) done.Add(p);
            }
            var r = ToolResult.Success((plan.drafted ? "Drafted: " : "Released from draft: ") + string.Join(", ", done.Select(p => Label(p) + " (id " + p.thingIDNumber + ")")) + "." +
                                       (plan.skipped.Count > 0 ? " Skipped (downed, in mental break or not draftable): " + string.Join(", ", plan.skipped) + "." : "") +
                                       (plan.drafted ? " Remember to release them when the danger is over." : ""));
            foreach (var p in done) r.WithChange(Tx(plan.drafted ? "ChangeDrafted" : "ChangeUndrafted", Label(p)));
            foreach (var p in done) NoteDraft(ctx, p, !plan.drafted, plan.drafted);
            bool target = plan.drafted;
            r.WithUndo(() =>
            {
                foreach (var p in done)
                    if (p != null && !p.Destroyed && p.Spawned && p.drafter != null && p.Drafted == target && (target || !p.Downed)) p.drafter.Drafted = !target;
            }, Tx(target ? "UndoUndraft" : "UndoDraft"));
            return r;
        }

        // ---------------- move ----------------
        sealed class MovePlan { public List<Pawn> pawns = new List<Pawn>(); public List<Pawn> toDraft = new List<Pawn>(); public IntVec3 click; public IntVec3 dest; public string note; }

        static ToolResult PlanMove(JsonValue a, out MovePlan plan)
        {
            plan = new MovePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!TryReadCell(a, map, out var cell, out var cerr)) return Invalid(cerr);
            var inner = CellRect.WholeMap(map).ContractedBy(3);
            if (!inner.Contains(cell))
            {
                cell = new IntVec3(Math.Max(inner.minX, Math.Min(inner.maxX, cell.x)), 0, Math.Max(inner.minZ, Math.Min(inner.maxZ, cell.z)));
                plan.note = "Target moved away from the map edge to " + CellText(cell) + ".";
            }
            if (cell.Fogged(map)) return Invalid(CellText(cell) + " is unexplored (fogged); pick a visible cell.");
            var dest = CellFinder.StandableCellNear(cell, map, 2.9f);
            if (!dest.IsValid) return Invalid("There is no walkable cell near " + CellText(cell) + ".");
            plan.click = cell;
            plan.dest = dest;

            var refs = new Refs(map);
            var arg = a.Has("pawns") ? a["pawns"] : a["pawn"];
            if (arg == null || arg.IsNull) return Invalid("Give pawn or pawns.");
            if (!refs.TryPawns(arg, plan.pawns, out var perr)) return NotFound(perr);
            bool draftIfNeeded = a.GetBool("draft_if_needed");
            foreach (var p in plan.pawns)
            {
                var why = Draftability(p, true);
                if (why != null) return Invalid(why);
                if (p.Map != map) return Invalid(Label(p) + " is on another map.");
                if (!p.Drafted)
                {
                    if (!draftIfNeeded) return Invalid(Label(p) + " is not drafted. Draft first (draft tool) or set draft_if_needed=true.");
                    plan.toDraft.Add(p);
                }
                var rep = FloatMenuOptionProvider_DraftedMove.PawnCanGoto(p, dest);
                if (!rep.Accepted) return Invalid(Label(p) + " can't go there: " + Strip(rep.Reason) + ".");
            }
            return null;
        }

        static ToolResult Move(ToolContext ctx, JsonValue a)
        {
            var err = PlanMove(a, out var plan);
            if (err != null) return err;
            var drafted = new List<Pawn>();
            foreach (var p in plan.toDraft)
            {
                p.drafter.Drafted = true;
                if (p.Drafted) drafted.Add(p);
            }
            var used = new HashSet<IntVec3>();
            var moved = new List<string>();
            var failed = new List<string>();
            var r = ToolResult.Success("");
            foreach (var p in plan.pawns)
            {
                if (!p.Drafted) { failed.Add(Label(p)); continue; }
                IntVec3 go = RCellFinder.BestOrderedGotoDestNear(plan.dest, p, c => !used.Contains(c));
                if (!go.IsValid) { failed.Add(Label(p)); continue; }
                used.Add(go);
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(plan.click, p, go);
                moved.Add(Label(p) + " -> " + CellText(go));
                r.WithChange(Tx("ChangeMove", Label(p), CellText(go)));
            }
            foreach (var p in drafted) r.Changes.Insert(0, Tx("ChangeDrafted", Label(p)));
            foreach (var p in drafted.Where(p => p.Drafted)) NoteDraft(ctx, p, false, true);
            if (moved.Count == 0)
            {
                foreach (var p in drafted) if (!p.Destroyed && p.drafter != null) p.drafter.Drafted = false;
                return ToolResult.Fail("failed", "Nobody could be sent to " + CellText(plan.dest) + ".");
            }
            r.Text = "Moving: " + string.Join(", ", moved) + "." + (failed.Count > 0 ? " Could not move: " + string.Join(", ", failed) + "." : "") +
                     (plan.note != null ? " " + plan.note : "") + (drafted.Count > 0 ? " Drafted first: " + string.Join(", ", drafted.Select(p => Label(p))) + "." : "");
            if (drafted.Count > 0)
                r.WithUndo(() => { foreach (var p in drafted) if (p != null && !p.Destroyed && p.drafter != null && p.Drafted) p.drafter.Drafted = false; }, Tx("UndoUndraft"));
            return r;
        }
    }
}
