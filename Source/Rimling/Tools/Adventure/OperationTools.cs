using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Adventure.AdvUtil;

namespace Rimling.Tools.Adventure
{
    // list_operations, add_operation, remove_operation: the "Operations" list on a pawn's Health tab. The available options
    // mirror HealthCardUtility.DrawMedOperationsTab (AvailableNow, Worker.AvailableReport, missing ingredients, body parts
    // via Worker.GetPartsToApplyOn/AvailableOnNow); a bill is added with HealthCardUtility.CreateSurgeryBill like the menu.
    // Operations that kill, harvest/remove parts, break a guest faction's trust or ask for a confirmation in vanilla are
    // "risky": they need the player's approval card (ctx.Confirmed) or acknowledge_risk=true.
    [RimlingToolProvider]
    public static class OperationTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "list_operations",
                Category = ReadCategory,
                Description = "List the operations (surgery, implants, administering drugs…) that can be planned for a pawn right now, like the Operations list on " +
                              "the Health tab: recipe defName, label, body part, required ingredients, what is missing, skill needed, and whether it is risky " +
                              "(kills, removes a healthy part or angers a faction). Also lists the operations already planned (index 1 = first). Use it before add_operation.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawn", AdvSchema.Ref("Patient (colonist, prisoner or animal)"), true)
                    .Prop("filter", AdvSchema.String("Only operations whose name contains this text (optional)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => List(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "add_operation",
                Category = Category,
                Description = "Plan an operation on a pawn (adds it to the Health tab's operations; a doctor does it when a medical bed and the ingredients are ready). " +
                              "recipe = defName or label from list_operations; part = the body part when the operation lists several. Use it when the player asks for " +
                              "surgery, an implant or prosthetic, or treatment that needs an operation. Risky operations (euthanasia, harvesting organs, amputating, " +
                              "anything that angers a faction) need acknowledge_risk=true and should only be planned when the player clearly asked for exactly that " +
                              "(if in doubt, ask for their approval). Can be undone.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawn", AdvSchema.Ref("Patient"), true)
                    .Prop("recipe", AdvSchema.String("Operation defName or label from list_operations."), true)
                    .Prop("part", AdvSchema.String("Body part label from list_operations (e.g. \"left leg\"), when needed."))
                    .Prop("acknowledge_risk", AdvSchema.Boolean("Required for risky operations: the player really wants it."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanAdd(a, out var plan); return PreviewOrProblem(err, () => AddPreview(plan)); },
                Execute = (ctx, a) => Add(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "remove_operation",
                Category = Category,
                Description = "Cancel a planned operation on a pawn (removes it from the Health tab). index = position from list_operations (1 = first), or recipe = its " +
                              "defName/label. Use it when the player changes their mind or an operation is no longer needed. Can be undone.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawn", AdvSchema.Ref("Patient"), true)
                    .Prop("index", AdvSchema.Integer("Planned operation number from list_operations (1 = first).", 1))
                    .Prop("recipe", AdvSchema.String("Or: defName/label of the planned operation."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanRemove(a, out var pawn, out var bill, out _); return PreviewOrProblem(err, () => Tx("PreviewRemoveOperation", Label(pawn), BillLabel(bill))); },
                Execute = (ctx, a) => Remove(a)
            });
        }

        // ---------------- patient ----------------
        // Like ITab_Pawn_Health.ShouldAllowOperations.
        static string WhyNoOperations(Pawn p)
        {
            if (p.Dead) return Label(p) + " is dead.";
#if RW15_OR_NEWER
            try { if (p.IsMutant && !p.mutant.Def.entitledToMedicalCare) return Label(p) + " can't get medical care."; } catch { }
#endif
            if (p.Faction == Faction.OfPlayer) return null;
            if (p.IsPrisonerOfColony) return null;
            try { if (p.HostFaction == Faction.OfPlayer && !p.health.capacities.CapableOf(PawnCapacityDefOf.Moving)) return null; } catch { }
            if (p.RaceProps.IsFlesh && p.Faction != null && p.Faction.HostileTo(Faction.OfPlayer)) return Label(p) + " belongs to a hostile faction (capture them first).";
            if (!p.RaceProps.Humanlike && p.Downed) return null;
            return "You can't plan operations for " + Label(p) + " (not your colonist, prisoner or animal).";
        }

        static ToolResult ResolvePatient(JsonValue a, out Pawn pawn)
        {
            pawn = null;
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new AdvRefs(map);
            if (!refs.TryPawn(a["pawn"], p => !p.Dead, "the pawns on this map", out pawn, out var err)) return NotFound(err);
            var why = WhyNoOperations(pawn);
            if (why != null) return Invalid(why);
            if (pawn.MapHeld == null) return Invalid(Label(pawn) + " is not on a map.");
            return null;
        }

        // ---------------- options ----------------
        sealed class OpOption
        {
            public RecipeDef recipe;
            public BodyPartRecord part;
            public string label;
            public string unavailable;          // vanilla "(reason)" → can't be planned
            public List<ThingDef> missing = new List<ThingDef>();
            public string risk;                 // non-null = risky
        }

        static List<OpOption> Options(Pawn pawn)
        {
            var res = new List<OpOption>();
            var map = pawn.MapHeld;
            foreach (var recipe in pawn.def.AllRecipes)
            {
                try
                {
                    if (recipe == null || !recipe.AvailableNow) continue;
                    var report = recipe.Worker.AvailableReport(pawn);
                    if (!report.Accepted && string.IsNullOrEmpty(report.Reason)) continue;
                    var missing = recipe.PotentiallyMissingIngredients(null, map).ToList();
                    if (missing.Any(x => x.isTechHediff) || missing.Any(x => x.IsDrug) || (missing.Any() && recipe.dontShowIfAnyIngredientMissing)) continue;
                    if (recipe.targetsBodyPart)
                    {
                        foreach (var part in recipe.Worker.GetPartsToApplyOn(pawn, recipe))
                            if (recipe.AvailableOnNow(pawn, part)) res.Add(Make(pawn, recipe, part, report, missing));
                    }
                    else if (!pawn.health.hediffSet.HasHediff(recipe.addsHediff)) res.Add(Make(pawn, recipe, null, report, missing));
                }
                catch (Exception e) { LogOnce("operation options " + recipe?.defName, e); }
            }
            return res;
        }

        static OpOption Make(Pawn pawn, RecipeDef recipe, BodyPartRecord part, AcceptanceReport report, List<ThingDef> missing)
        {
            var o = new OpOption { recipe = recipe, part = part, missing = missing };
            try { o.label = Strip(recipe.Worker.GetLabelWhenUsedOn(pawn, part).CapitalizeFirst()); } catch { o.label = Label(recipe); }
            if (!report.Accepted || !string.IsNullOrEmpty(report.Reason)) o.unavailable = Strip(report.Reason);
            if (recipe.Worker is Recipe_ImplantXenogerm) o.unavailable = "needs the game's own xenogerm window (use the Health tab)";
            o.risk = Risk(pawn, recipe, part);
            return o;
        }

        static string Risk(Pawn pawn, RecipeDef recipe, BodyPartRecord part)
        {
            var w = recipe.Worker;
            if (w is Recipe_ExecuteByCut) return "kills the patient";
            if (w is Recipe_RemoveBodyPart) return "removes a body part";
            try { if (w.IsViolationOnPawn(pawn, part, Faction.OfPlayer)) return "angers their faction / is a crime against them"; } catch { }
            if (recipe.isViolation) return "harmful to the patient";
            try
            {
                var hediff = recipe.addsHediff ?? recipe.changesHediffLevel;
                if (hediff != null)
                {
                    var roy = CompRoyalImplant.CheckForViolations(pawn, hediff, recipe.hediffLevelOffset);
                    if (!roy.NullOrEmpty()) return Strip(roy.Resolve());
                }
            }
            catch { }
            try { var conf = w.GetConfirmation(pawn); if (!conf.NullOrEmpty()) return Strip(conf.Resolve()); } catch { }
            return null;
        }

        static string PartLabel(BodyPartRecord part)
        {
            if (part == null) return null;
            try { return Strip(part.Label); } catch { return part.def?.defName; }
        }

        static JsonValue OptionJson(OpOption o)
        {
            var j = JsonValue.NewObject().Set("recipe", o.recipe.defName).Set("label", o.label);
            if (o.part != null) j.Set("part", PartLabel(o.part));
            var ings = new List<string>();
            try
            {
                foreach (var ing in o.recipe.ingredients)
                    ings.Add(Strip(ing.SummaryFor(o.recipe)));
            }
            catch { }
            if (ings.Count > 0) j["ingredients"] = JsonValue.ArrayOf(ings);
            if (o.missing.Count > 0) j["missing"] = JsonValue.ArrayOf(o.missing.Select(d => d.label ?? d.defName));
            try { var skill = o.recipe.MinSkillString; if (!string.IsNullOrEmpty(skill)) j.Set("skill", Strip(skill)); } catch { }
            if (o.unavailable != null) j.Set("unavailable", o.unavailable);
            if (o.risk != null) j.Set("risky", o.risk);
            return j;
        }

        static string BillLabel(Bill b)
        {
            if (b == null) return "?";
            try { return Strip(b.LabelCap); } catch { return Label(b.recipe); }
        }

        // ---------------- list ----------------
        static ToolResult List(JsonValue a)
        {
            var err = ResolvePatient(a, out var pawn);
            if (err != null) return err;
            string filter = a.GetString("filter", null)?.Trim();
            var data = JsonValue.NewObject().Set("patient", Label(pawn) + " (id " + pawn.thingIDNumber + ")");
            var planned = JsonValue.NewArray();
            var bills = pawn.BillStack?.Bills ?? new List<Bill>();
            for (int i = 0; i < bills.Count; i++)
            {
                var b = bills[i];
                var o = JsonValue.NewObject().Set("index", i + 1).Set("recipe", b.recipe?.defName ?? "?").Set("label", BillLabel(b));
                if (b is Bill_Medical bm && bm.Part != null) o.Set("part", PartLabel(bm.Part));
                if (b.suspended) o.Set("suspended", true);
                planned.Add(o);
            }
            data["planned"] = planned;
            var opts = Options(pawn);
            var arr = JsonValue.NewArray();
            int used = 0, shown = 0, total = 0;
            foreach (var o in opts.OrderBy(o => o.unavailable != null).ThenBy(o => o.missing.Count > 0).ThenBy(o => o.label))
            {
                if (!string.IsNullOrEmpty(filter) && o.label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 && o.recipe.defName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                total++;
                if (AddWithBudget(arr, OptionJson(o), ref used, 7000)) shown++;
            }
            data["available"] = arr;
            if (shown < total) data.Set("truncated", "showing " + shown + " of " + total + "; use filter");
            try
            {
                var map = pawn.MapHeld;
                bool doctor = map.mapPawns.FreeColonistsSpawned.Any(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor));
                if (!doctor) data.Set("warning", "No colonist on this map can do doctor work.");
            }
            catch { }
            return ToolResult.Success(Label(pawn) + ": " + total + " possible operation(s), " + bills.Count + " planned.", data);
        }

        // ---------------- add ----------------
        sealed class AddPlan { public Pawn pawn; public OpOption option; }

        static ToolResult PlanAdd(JsonValue a, out AddPlan plan)
        {
            plan = new AddPlan();
            var err = ResolvePatient(a, out var pawn);
            if (err != null) return err;
            plan.pawn = pawn;
            string q = a.GetString("recipe", null)?.Trim();
            if (string.IsNullOrEmpty(q)) return Invalid("recipe is required (defName or label from list_operations).");
            var opts = Options(pawn);
            var byRecipe = opts.Where(o => string.Equals(o.recipe.defName, q, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byRecipe.Count == 0) byRecipe = MatchByNames(opts, q, o => new[] { o.recipe.label, o.label, o.recipe.defName });
            if (byRecipe.Count == 0) return NotFound("'" + q + "' is not an operation that can be planned for " + Label(pawn) + " right now. list_operations shows the options.");
            if (byRecipe.Select(o => o.recipe).Distinct().Count() > 1)
                return Invalid("'" + q + "' matches several operations: " + string.Join(", ", byRecipe.Select(o => o.recipe.defName).Distinct().Take(8)) + ". Use the defName.");

            OpOption pick;
            string partQ = a.GetString("part", null)?.Trim();
            if (!string.IsNullOrEmpty(partQ))
            {
                var hits = MatchByNames(byRecipe.Where(o => o.part != null), partQ, o => new[] { PartLabel(o.part), o.part.def?.label, o.part.def?.defName });
                if (hits.Count == 0) return NotFound("'" + partQ + "' is not a body part for this operation. Possible: " + string.Join(", ", byRecipe.Where(o => o.part != null).Select(o => PartLabel(o.part)).Distinct().Take(12)) + ".");
                if (hits.Count > 1) return Invalid("Several body parts match '" + partQ + "': " + string.Join(", ", hits.Select(o => PartLabel(o.part)).Distinct()) + ". Be more specific (e.g. left/right).");
                pick = hits[0];
            }
            else if (byRecipe.Count == 1) pick = byRecipe[0];
            else return Invalid("Give part: this operation can be done on " + string.Join(", ", byRecipe.Select(o => PartLabel(o.part) ?? "(whole body)").Distinct().Take(12)) + ".");

            if (pick.unavailable != null) return Invalid(pick.label + " can't be planned: " + pick.unavailable + ".");
            if (pick.missing.Count > 0) return Invalid(pick.label + " needs " + string.Join(", ", pick.missing.Select(d => d.label ?? d.defName)) + ", which the colony doesn't have.");
            plan.option = pick;
            return null;
        }

        static string AddPreview(AddPlan plan)
        {
            var o = plan.option;
            var s = Tx("PreviewAddOperation", Label(plan.pawn), o.part != null && !o.recipe.hideBodyPartNames ? o.label + " (" + PartLabel(o.part) + ")" : o.label);
            if (o.risk != null) s += " " + Tx("PreviewOperationRisk", Label(plan.pawn));
            return s;
        }

        static ToolResult Add(ToolContext ctx, JsonValue a)
        {
            var err = PlanAdd(a, out var plan);
            if (err != null) return err;
            var o = plan.option;
            var pawn = plan.pawn;
            if (o.risk != null && !ctx.Confirmed && !a.GetBool("acknowledge_risk"))
                return Invalid(o.label + " is risky (" + o.risk + "). Only plan it if the player clearly asked for it, then call again with acknowledge_risk=true.");
            var bill = HealthCardUtility.CreateSurgeryBill(pawn, o.recipe, o.part, null, sendMessages: false);
            if (bill == null || pawn.BillStack == null || !pawn.BillStack.Bills.Contains(bill)) return ToolResult.Fail("failed", "The game did not add the operation.");

            var warnings = new List<string>();
            try
            {
                var map = pawn.MapHeld;
                if (!map.mapPawns.PawnsInFaction(Faction.OfPlayer).Where(p => p.IsFreeColonist || p.IsColonyMechPlayerControlled).Any(p => o.recipe.PawnSatisfiesSkillRequirements(p)))
                    warnings.Add("No colonist has the medicine skill this needs (" + Strip(o.recipe.MinSkillString) + ").");
                if (!pawn.InBed() && pawn.RaceProps.IsFlesh && !map.listerBuildings.allBuildingsColonist.Any(b => b is Building_Bed bed && RestUtility.CanUseBedEver(pawn, b.def) && (bed.Medical || !pawn.RaceProps.Humanlike)))
                    warnings.Add(pawn.RaceProps.Humanlike ? "There is no medical bed for the operation." : "There is no animal bed for the operation.");
                if (pawn.Faction != null && !pawn.Faction.Hidden && !pawn.Faction.HostileTo(Faction.OfPlayer) && o.recipe.Worker.IsViolationOnPawn(pawn, o.part, Faction.OfPlayer))
                    warnings.Add("This will anger " + Strip(pawn.HomeFaction?.Name ?? "their faction") + ".");
            }
            catch (Exception e) { LogOnce("operation warnings", e); }

            string what = o.part != null ? o.label + " (" + PartLabel(o.part) + ")" : o.label;
            var r = ToolResult.Success("Planned operation for " + Label(pawn) + ": " + what + ". A doctor will do it when possible." +
                                       (warnings.Count > 0 ? " " + string.Join(" ", warnings) : ""))
                .WithChange(Tx("ChangeAddOperation", Label(pawn), what));
            r.WithUndo(() =>
            {
                try { if (pawn != null && !pawn.Destroyed && pawn.BillStack != null && pawn.BillStack.Bills.Contains(bill)) pawn.BillStack.Delete(bill); }
                catch (Exception e) { LogOnce("undo add operation", e); }
            }, Tx("UndoAddOperation"));
            return r;
        }

        // ---------------- remove ----------------
        static ToolResult PlanRemove(JsonValue a, out Pawn pawn, out Bill bill, out int index)
        {
            bill = null;
            index = -1;
            var err = ResolvePatient(a, out pawn);
            if (err != null) return err;
            var bills = pawn.BillStack?.Bills;
            if (bills == null || bills.Count == 0) return NotFound(Label(pawn) + " has no planned operations.");
            if (TryGetInt(a, "index", out int idx))
            {
                if (idx < 1 || idx > bills.Count) return Invalid("index must be 1-" + bills.Count + " for " + Label(pawn) + ".");
                index = idx - 1;
                bill = bills[index];
                return null;
            }
            string q = a.GetString("recipe", null)?.Trim();
            if (string.IsNullOrEmpty(q)) return Invalid("Give index (1 = first planned operation) or recipe.");
            var hits = MatchByNames(bills, q, b => new[] { b.recipe?.defName, b.recipe?.label, BillLabel(b) });
            if (hits.Count == 0) return NotFound("No planned operation '" + q + "' for " + Label(pawn) + ". list_operations shows them.");
            if (hits.Count > 1) return Invalid("Several planned operations match '" + q + "'; use index: " + string.Join(", ", hits.Select(b => (bills.IndexOf(b) + 1) + " = " + BillLabel(b))) + ".");
            bill = hits[0];
            index = bills.IndexOf(bill);
            return null;
        }

        static ToolResult Remove(JsonValue a)
        {
            var err = PlanRemove(a, out var pawn, out var bill, out int index);
            if (err != null) return err;
            string label = BillLabel(bill);
            var recipe = bill.recipe;
            var part = (bill as Bill_Medical)?.Part;
            bool unique = (bill as Bill_Medical)?.uniqueRequiredIngredients != null && ((Bill_Medical)bill).uniqueRequiredIngredients.Count > 0;
            bool suspended = bill.suspended;
            pawn.BillStack.Delete(bill);
            var r = ToolResult.Success("Cancelled the planned operation for " + Label(pawn) + ": " + label + ".")
                .WithChange(Tx("ChangeRemoveOperation", Label(pawn), label));
            if (!unique && recipe != null)
            {
                r.WithUndo(() =>
                {
                    try
                    {
                        if (pawn == null || pawn.Destroyed || pawn.Dead || pawn.BillStack == null) return;
                        var nb = HealthCardUtility.CreateSurgeryBill(pawn, recipe, part, null, sendMessages: false);
                        if (nb == null) return;
                        nb.suspended = suspended;
                        int now = pawn.BillStack.IndexOf(nb);
                        if (now > index && index >= 0) pawn.BillStack.Reorder(nb, index - now);
                    }
                    catch (Exception e) { LogOnce("undo remove operation", e); }
                }, Tx("UndoRemoveOperation"));
            }
            return r;
        }
    }
}
