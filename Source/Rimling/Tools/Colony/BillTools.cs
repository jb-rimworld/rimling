using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_bills, add_bill, modify_bill, remove_bill: the workbench "Bills" tab.
    [RimlingToolProvider]
    public static class BillTools
    {
        public static void Register()
        {
            var benchRef = Schema.Ref("Workbench (id from get_bills preferred; or its name/defName if there is only one)");
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_bills",
                Category = ReadCategory,
                Description = "Workbenches on the current map (id, name, position, usable) with their bills (index 1 = top, recipe, repeat mode, count, suspended, assigned worker and limits) " +
                              "and what each bench type can make; with a workbench given, the recipes it can do now (defNames for add_bill). Mods add benches and recipes, so check here. " +
                              "Tips: stove: simple/fine meals 'until you have X' (about colonists x 2-3 a day); butcher table: forever with a limit or 'until X meat'; " +
                              "stonecutter: blocks until X; tailor clothes when needed; drugs/medicine to match your policies; smelters and mod benches (RimFactory, VE...): " +
                              "check their recipes with workbench=...; unfinished bills block workers; an ingredient radius may be needed for far-away stock.",
                ParametersSchema = Schema.Object().Prop("workbench", benchRef).ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => GetBills(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "add_bill",
                Category = Category,
                Description = "Add a production bill to a workbench, like the 'Add bill' button. mode: forever (do forever), count (do X times) or target " +
                              "(do until you have X; only for recipes with a single countable product). Max 15 bills per bench.",
                ParametersSchema = Schema.Object()
                    .Prop("workbench", benchRef, true)
                    .Prop("recipe", Schema.String("Recipe defName (from get_bills) or name, e.g. 'CookMealSimple' or 'simple meal'."), true)
                    .Prop("mode", Schema.Enum("forever, count (default) or target.", "forever", "count", "target"))
                    .Prop("count", Schema.Integer("Repeat count (mode count, default 1) or target amount (mode target, default 10).", 1, 9999))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanAdd(a, out var p); return PreviewOrProblem(err, () => Tx("PreviewAddBill", Label(p.bench), Strip(p.recipe.LabelCap), ModeText(p.mode, p.count))); },
                Execute = (ctx, a) => AddBill(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "modify_bill",
                Category = Category,
                Description = "Change an existing bill on a workbench: repeat mode, count/target amount and/or suspended (paused). index as shown by get_bills (1 = top).",
                ParametersSchema = Schema.Object()
                    .Prop("workbench", benchRef, true)
                    .Prop("index", Schema.Integer("Bill position, 1 = top.", 1, 15), true)
                    .Prop("mode", Schema.Enum("New repeat mode.", "forever", "count", "target"))
                    .Prop("count", Schema.Integer("New repeat count (count mode) or target amount (target mode).", 1, 9999))
                    .Prop("suspended", Schema.Boolean("true = suspend the bill, false = resume it."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanModify(a, out var p); return PreviewOrProblem(err, () => Tx("PreviewModifyBill", Label(p.bench), Strip(p.bill.LabelCap), p.description)); },
                Execute = (ctx, a) => ModifyBill(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "remove_bill",
                Category = Category,
                Description = "Delete a bill from a workbench. index as shown by get_bills (1 = top). Can be undone (the bill is recreated with the same settings).",
                ParametersSchema = Schema.Object()
                    .Prop("workbench", benchRef, true)
                    .Prop("index", Schema.Integer("Bill position, 1 = top.", 1, 15), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanRemove(a, out var bench, out var bill, out _); return PreviewOrProblem(err, () => Tx("PreviewRemoveBill", Label(bench), Strip(bill.LabelCap))); },
                Execute = (ctx, a) => RemoveBill(a)
            });
        }

        // ---------------- helpers ----------------
        static BillStack Stack(Thing bench) => (bench as IBillGiver)?.BillStack;

        static string ModeKey(Bill_Production bp)
        {
            if (bp.repeatMode == BillRepeatModeDefOf.Forever) return "forever";
            if (bp.repeatMode == BillRepeatModeDefOf.TargetCount) return "target";
            return "count";
        }

        static string ModeText(string mode, int count)
        {
            if (mode == "forever") return Tx("ModeForever");
            if (mode == "target") return Tx("ModeTarget", count);
            return Tx("ModeCount", count);
        }

        static bool IsAvailable(RecipeDef r, Thing bench)
        {
            try { return r.AvailableNow && r.AvailableOnNow(bench); } catch { return false; }
        }

        static JsonValue BillJson(Bill b, int index)
        {
            var o = JsonValue.NewObject().Set("index", index).Set("recipe", b.recipe?.defName ?? "?").Set("label", Strip(b.LabelCap));
            if (b is Bill_Production bp)
            {
                string mode = ModeKey(bp);
                o.Set("mode", mode);
                if (mode == "count") o.Set("remaining", bp.repeatCount);
                if (mode == "target")
                {
                    o.Set("target", bp.targetCount);
                    try { if (bp.recipe.WorkerCounter.CanCountProducts(bp)) o.Set("have", bp.recipe.WorkerCounter.CountProducts(bp)); } catch { }
                }
                if (bp.paused) o.Set("pausedUntilBelow", bp.unpauseWhenYouHave);
            }
            if (b.PawnRestriction != null) o.Set("worker", b.PawnRestriction.thingIDNumber + " " + Label(b.PawnRestriction));
            if (b.allowedSkillRange.min > 0 || b.allowedSkillRange.max < 20) o.Set("skillRange", b.allowedSkillRange.min + "-" + b.allowedSkillRange.max);
            if (b.ingredientSearchRadius < 998f) o.Set("ingredientRadius", Math.Round(b.ingredientSearchRadius, 1));
            if (b.suspended) o.Set("suspended", true);
            return o;
        }

        static JsonValue BenchJson(Thing bench, bool withRecipes)
        {
            var o = JsonValue.NewObject().Set("id", bench.thingIDNumber).Set("name", Label(bench)).Set("def", bench.def.defName).Set("pos", Pos(bench.Position));
            try { if (bench is IBillGiver g && !g.CurrentlyUsableForBills()) o.Set("usableNow", false); } catch { }
            var stack = Stack(bench);
            var bills = JsonValue.NewArray();
            if (stack != null) for (int i = 0; i < stack.Count; i++) bills.Add(BillJson(stack[i], i + 1));
            o["bills"] = bills;
            if (withRecipes)
            {
                var recipes = bench.def.AllRecipes.Where(r => IsAvailable(r, bench)).ToList();
                o["recipes"] = StrArray(recipes.Take(40).Select(r => r.defName + " (" + Strip(r.LabelCap) + ")"));
                if (recipes.Count > 40) o.Set("recipesNotListed", recipes.Count - 40);
            }
            return o;
        }

        static ToolResult GetBills(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            var data = JsonValue.NewObject();
            if (a.Has("workbench"))
            {
                if (!refs.TryBillGiver(a["workbench"], out var bench, out var err)) return NotFound(err);
                data["workbench"] = BenchJson(bench, true);
                return ToolResult.Success(Label(bench) + " has " + (Stack(bench)?.Count ?? 0) + " bill(s).", data);
            }
            var benches = refs.BillGivers();
            var arr = JsonValue.NewArray();
            int used = 0;
            var ordered = benches.OrderBy(b => b.def.defName).ToList();
            foreach (var b in ordered) if (!AddWithBudget(arr, BenchJson(b, false), ref used, DataBudget - CanMakeBudget - 400)) break;   // room for canMake
            data["workbenches"] = arr;
            if (ordered.Count > arr.Count)
                data["notListed"] = StrArray(ordered.Skip(arr.Count).Take(40).Select(b => b.thingIDNumber + " " + Label(b)));
            var canMake = CanMake(ordered);
            if (canMake != null) data["canMake"] = canMake;
            return ToolResult.Success(benches.Count == 0 ? "No workbenches on this map." :
                benches.Count + " workbenches, " + benches.Sum(b => Stack(b)?.Count ?? 0) + " bills in total.", data);
        }

        // One compact line per workbench type: up to 8 products it can make right now. Omitted (with a hint) when too long.
        const int CanMakeBudget = 2500;
        static JsonValue CanMake(List<Thing> benches)
        {
            var o = JsonValue.NewObject();
            int used = 0, skipped = 0;
            foreach (var g in benches.GroupBy(b => b.def))
            {
                try
                {
                    var bench = g.First();
                    var names = new List<string>();
                    foreach (var r in bench.def.AllRecipes)
                    {
                        if (!IsAvailable(r, bench)) continue;
                        var n = r.ProducedThingDef != null ? Strip(r.ProducedThingDef.label) : Strip(r.label);
                        if (string.IsNullOrEmpty(n) || names.Contains(n)) continue;
                        names.Add(n);
                    }
                    if (names.Count == 0) continue;
                    var line = string.Join(", ", names.Take(8)) + (names.Count > 8 ? " +" + (names.Count - 8) + " more" : "");
                    var key = Label(bench.def);
                    if (used + key.Length + line.Length + 6 > CanMakeBudget) { skipped++; continue; }
                    used += key.Length + line.Length + 6;
                    o.Set(key, line);
                }
                catch (Exception e) { LogOnce("bills can make", e); }
            }
            if (skipped > 0) o.Set("_more", skipped + " more bench type(s): use get_bills workbench=...");
            return o.Count == 0 ? null : o;
        }

        static RecipeDef FindRecipe(Thing bench, string q, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(q)) { error = "recipe is required."; return null; }
            q = q.Trim();
            var all = bench.def.AllRecipes;
            bool Exact(RecipeDef r) => string.Equals(r.defName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(r.label, q, StringComparison.OrdinalIgnoreCase) ||
                                       (r.ProducedThingDef != null && (string.Equals(r.ProducedThingDef.label, q, StringComparison.OrdinalIgnoreCase) || string.Equals(r.ProducedThingDef.defName, q, StringComparison.OrdinalIgnoreCase)));
            var hits = all.Where(Exact).ToList();
            if (hits.Count > 1) { var avail = hits.Where(r => IsAvailable(r, bench)).ToList(); if (avail.Count == 1) return avail[0]; }
            if (hits.Count == 0 && q.Length >= 3)
                hits = all.Where(r => (r.label ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || r.defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1) { error = "'" + q + "' matches several recipes: " + string.Join(", ", hits.Take(10).Select(r => r.defName)) + ". Use the defName."; return null; }
            var some = all.Where(r => IsAvailable(r, bench)).Take(25).Select(r => r.defName).ToList();
            error = Label(bench) + " has no recipe '" + q + "'. Available: " + (some.Count == 0 ? "none" : string.Join(", ", some)) + ".";
            return null;
        }

        static string RecipeLockedReason(RecipeDef r)
        {
            var missing = new List<string>();
            if (r.researchPrerequisite != null && !r.researchPrerequisite.IsFinished) missing.Add(r.researchPrerequisite.defName);
            if (r.researchPrerequisites != null) missing.AddRange(r.researchPrerequisites.Where(x => x != null && !x.IsFinished).Select(x => x.defName));
            return missing.Count > 0 ? "needs research: " + string.Join(", ", missing.Distinct()) : "not available right now (ideoligion or building requirement)";
        }

        // ---------------- add ----------------
        sealed class AddPlan { public Thing bench; public RecipeDef recipe; public string mode; public int count; public Bill bill; }

        static ToolResult PlanAdd(JsonValue a, out AddPlan p)
        {
            p = new AddPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            if (!refs.TryBillGiver(a["workbench"], out p.bench, out var err)) return NotFound(err);
            p.recipe = FindRecipe(p.bench, a.GetString("recipe"), out err);
            if (p.recipe == null) return NotFound(err);
            if (!IsAvailable(p.recipe, p.bench)) return Invalid(Strip(p.recipe.LabelCap) + " can't be added yet: " + RecipeLockedReason(p.recipe) + ".");
            var stack = Stack(p.bench);
            if (stack == null) return Invalid(Label(p.bench) + " takes no bills.");
            if (stack.Count >= BillStack.MaxCount) return Invalid(Label(p.bench) + " already has " + BillStack.MaxCount + " bills (the maximum). Remove one first.");
            p.mode = (a.GetString("mode", "count") ?? "count").Trim().ToLowerInvariant();
            if (p.mode == "until" || p.mode == "target_count") p.mode = "target";
            if (p.mode != "forever" && p.mode != "count" && p.mode != "target") return Invalid("mode must be forever, count or target.");
            p.count = Math.Max(1, a.GetInt("count", p.mode == "target" ? 10 : 1));
            p.bill = p.recipe.MakeNewBill();
            if (!(p.bill is Bill_Production bp))
            {
                if (p.mode != "count" || a.Has("count")) return Invalid("This recipe has no repeat settings; leave mode and count out.");
            }
            else if (p.mode == "target" && !p.recipe.WorkerCounter.CanCountProducts(bp))
                return Invalid(Strip(p.recipe.LabelCap) + " can't use 'until you have X' (its products can't be counted). Use count or forever.");
            return null;
        }

        static ToolResult AddBill(JsonValue a)
        {
            var err = PlanAdd(a, out var p);
            if (err != null) return err;
            var bill = p.bill;
            if (bill is Bill_Production bp)
            {
                if (p.mode == "forever") bp.repeatMode = BillRepeatModeDefOf.Forever;
                else if (p.mode == "target") { bp.repeatMode = BillRepeatModeDefOf.TargetCount; bp.targetCount = p.count; }
                else { bp.repeatMode = BillRepeatModeDefOf.RepeatCount; bp.repeatCount = p.count; }
            }
            var stack = Stack(p.bench);
            stack.AddBill(bill);
            var r = ToolResult.Success("Added bill '" + Strip(bill.LabelCap) + "' (" + p.mode + (p.mode != "forever" ? " " + p.count : "") + ") to " + Label(p.bench) +
                                       " as #" + (stack.IndexOf(bill) + 1) + ".");
            r.WithChange(Tx("ChangeBillAdded", Label(p.bench), Strip(bill.LabelCap), ModeText(p.mode, p.count)));
            try
            {
                var map = p.bench.Map;
                if (ModsConfig.BiotechActive && p.recipe.mechanitorOnlyRecipe && !map.mapPawns.FreeColonists.Any(MechanitorUtility.IsMechanitor))
                    r.Text += " Warning: only a mechanitor can do this and the colony has none.";
                else if (!map.mapPawns.FreeColonists.Any(c => p.recipe.PawnSatisfiesSkillRequirements(c)))
                    r.Text += " Warning: no colonist has the skill level this recipe needs.";
                if (p.bench is IBillGiver g && !g.CurrentlyUsableForBills()) r.Text += " Note: the workbench can't be used right now (no power/fuel?).";
            }
            catch { }
            r.WithUndo(() => { if (!bill.deleted && bill.billStack != null) bill.billStack.Delete(bill); }, Tx("UndoRemoveBill"));
            return r;
        }

        // ---------------- modify ----------------
        sealed class ModifyPlan { public Thing bench; public Bill bill; public string mode; public int? count; public bool? suspended; public string description; }

        static ToolResult FindBill(JsonValue a, out Thing bench, out Bill bill, out int index)
        {
            bench = null; bill = null; index = -1;
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            if (!refs.TryBillGiver(a["workbench"], out bench, out var err)) return NotFound(err);
            var stack = Stack(bench);
            if (!TryGetInt(a, "index", out int idx)) return Invalid("index (1 = top bill) is required.");
            if (stack == null || stack.Count == 0) return NotFound(Label(bench) + " has no bills.");
            if (idx < 1 || idx > stack.Count) return Invalid("index must be 1-" + stack.Count + " for " + Label(bench) + ".");
            index = idx - 1;
            bill = stack[index];
            return null;
        }

        static ToolResult PlanModify(JsonValue a, out ModifyPlan p)
        {
            p = new ModifyPlan();
            var err = FindBill(a, out p.bench, out p.bill, out _);
            if (err != null) return err;
            var parts = new List<string>();
            if (a.Has("mode"))
            {
                p.mode = a.GetString("mode").Trim().ToLowerInvariant();
                if (p.mode == "until") p.mode = "target";
                if (p.mode != "forever" && p.mode != "count" && p.mode != "target") return Invalid("mode must be forever, count or target.");
            }
            if (a.Has("count"))
            {
                if (!TryGetInt(a, "count", out int c) || c < 1) return Invalid("count must be at least 1.");
                p.count = c;
            }
            if (a.Has("suspended")) p.suspended = a.GetBool("suspended");
            if (p.mode == null && p.count == null && p.suspended == null) return Invalid("Nothing to change: give mode, count and/or suspended.");

            var bp = p.bill as Bill_Production;
            if ((p.mode != null || p.count != null) && bp == null) return Invalid("This bill has no repeat settings; only 'suspended' can be changed.");
            if (bp != null)
            {
                string effMode = p.mode ?? ModeKey(bp);
                if (effMode == "target" && !bp.recipe.WorkerCounter.CanCountProducts(bp)) return Invalid("This recipe can't use 'until you have X'.");
                if (p.mode != null || p.count != null)
                {
                    int effCount = p.count ?? (effMode == "target" ? bp.targetCount : bp.repeatCount);
                    parts.Add(ModeText(effMode, effCount));
                }
            }
            if (p.suspended != null) parts.Add(Tx(p.suspended.Value ? "BillSuspended" : "BillResumed"));
            p.description = string.Join(", ", parts);
            return null;
        }

        static ToolResult ModifyBill(JsonValue a)
        {
            var err = PlanModify(a, out var p);
            if (err != null) return err;
            var bill = p.bill;
            var bp = bill as Bill_Production;
            // snapshot
            bool oldSusp = bill.suspended;
            BillRepeatModeDef oldMode = bp?.repeatMode;
            int oldRepeat = bp?.repeatCount ?? 0, oldTarget = bp?.targetCount ?? 0;
            bool oldPaused = bp?.paused ?? false;

            if (bp != null)
            {
                string mode = p.mode ?? ModeKey(bp);
                if (mode == "forever") bp.repeatMode = BillRepeatModeDefOf.Forever;
                else if (mode == "target") { bp.repeatMode = BillRepeatModeDefOf.TargetCount; if (p.count != null) bp.targetCount = p.count.Value; }
                else { bp.repeatMode = BillRepeatModeDefOf.RepeatCount; if (p.count != null) bp.repeatCount = p.count.Value; }
                if (p.mode != null && bp.repeatMode != oldMode) bp.paused = false;
            }
            if (p.suspended != null) bill.suspended = p.suspended.Value;

            var r = ToolResult.Success("Bill '" + Strip(bill.LabelCap) + "' on " + Label(p.bench) + " changed: " + p.description + ".");
            r.WithChange(Tx("ChangeBillModified", Label(p.bench), Strip(bill.LabelCap), p.description));
            r.WithUndo(() =>
            {
                if (bill.deleted) return;
                bill.suspended = oldSusp;
                if (bp != null) { bp.repeatMode = oldMode; bp.repeatCount = oldRepeat; bp.targetCount = oldTarget; bp.paused = oldPaused; }
            }, Tx("UndoRestore"));
            return r;
        }

        // ---------------- remove ----------------
        static ToolResult PlanRemove(JsonValue a, out Thing bench, out Bill bill, out int index) => FindBill(a, out bench, out bill, out index);

        static ToolResult RemoveBill(JsonValue a)
        {
            var err = PlanRemove(a, out var bench, out var bill, out int index);
            if (err != null) return err;
            var stack = Stack(bench);
            Bill copy = null;
            try { copy = bill.Clone(); } catch (Exception e) { LogOnce("bill clone", e); }
            stack.Delete(bill);
            var r = ToolResult.Success("Removed bill '" + Strip(bill.LabelCap) + "' from " + Label(bench) + ".");
            r.WithChange(Tx("ChangeBillRemoved", Label(bench), Strip(bill.LabelCap)));
            if (copy != null)
            {
                r.WithUndo(() =>
                {
                    if (bench.Destroyed || stack.Count >= BillStack.MaxCount) return;
                    copy.InitializeAfterClone();
                    stack.AddBill(copy);
                    int target = Math.Min(index, stack.Count - 1);
                    int offset = target - stack.IndexOf(copy);
                    if (offset != 0) stack.Reorder(copy, offset);
                }, Tx("UndoRestoreBill"));
            }
            return r;
        }
    }
}
