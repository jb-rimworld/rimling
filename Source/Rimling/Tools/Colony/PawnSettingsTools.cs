using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // set_allowed_area and set_policy (Assign tab), fully undoable.
    [RimlingToolProvider]
    public static class PawnSettingsTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "set_allowed_area",
                Category = Category,
                Description = "Restrict pawns (colonists or colony animals) to an allowed area, like the Assign tab. area: the area's name, \"home\" for the home area, " +
                              "or \"unrestricted\" to remove the restriction. The error lists existing areas if the name is unknown.",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn, or \"all\""), "Who to restrict.", 60), true)
                    .Prop("area", Schema.String("Area name, \"home\" or \"unrestricted\"."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanArea(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewArea", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), AreaLabel(plan.area))); },
                Execute = (ctx, a) => SetArea(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_policy",
                Category = Category,
                Description = "Assign an existing apparel, food or drug policy to pawns (Assign tab). policy is the policy's name as shown in the game; " +
                              "the error lists available policies if it is unknown. Policies are shared, so this does not edit the policy itself.",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn, or \"all\""), "Who gets the policy.", 60), true)
                    .Prop("kind", Schema.Enum("Which policy type.", "apparel", "food", "drug"), true)
                    .Prop("policy", Schema.String("Policy name, e.g. 'Worker', 'Lavish', 'No drugs'."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanPolicy(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewPolicy", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), KindLabel(plan.kind), plan.policy.label)); },
                Execute = (ctx, a) => SetPolicy(a)
            });
        }

        // ================= allowed area =================
        static string AreaLabel(Area a) => a == null ? Tx("Unrestricted") : Strip(a.Label);

        sealed class AreaPlan { public List<Pawn> pawns = new List<Pawn>(); public Area area; }

        static ToolResult PlanArea(JsonValue a, out AreaPlan plan)
        {
            plan = new AreaPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            string q = a.GetString("area")?.Trim();
            if (string.IsNullOrEmpty(q)) return Invalid("area is required (a name, \"home\" or \"unrestricted\").");
            var ql = q.ToLowerInvariant();
            if (ql == "unrestricted" || ql == "none" || ql == "any" || ql == "anywhere" || ql == "everywhere") plan.area = null;
            else
            {
                var areas = map.areaManager.AllAreas.Where(x => x != null && x.AssignableAsAllowed()).ToList();
                if (ql == "home") plan.area = map.areaManager.Home;
                if (plan.area == null) plan.area = areas.FirstOrDefault(x => string.Equals(x.Label, q, StringComparison.OrdinalIgnoreCase));
                if (plan.area == null)
                {
                    var partial = areas.Where(x => x.Label != null && x.Label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (partial.Count == 1) plan.area = partial[0];
                    else return NotFound("No allowed area called '" + q + "'. Areas on this map: " + (areas.Count == 0 ? "none" : string.Join(", ", areas.Select(x => x.Label))) +
                                         ". (Use manage_area with action=create to make a new allowed area.)");
                }
            }
            var refs = new Refs(map);
            var tmp = new List<Pawn>();
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (!refs.TryPawns(pawnArg, tmp, out var perr)) return NotFound(perr);
            bool all = HasAll(pawnArg);
            foreach (var p in tmp)
            {
                string why = null;
                if (p.playerSettings == null || !p.playerSettings.SupportsAllowedAreas || p.Faction != Faction.OfPlayer)
                    why = Label(p) + " (" + PawnInfo.Status(p) + ") can't be restricted to an area.";
                else if (p.MapHeld != map) why = Label(p) + " is not on this map.";
                if (why != null) { if (all) continue; return Invalid(why); }
                plan.pawns.Add(p);
            }
            if (plan.pawns.Count == 0) return Invalid("None of these pawns can be restricted to an area here.");
            return null;
        }

        static ToolResult SetArea(JsonValue a)
        {
            var err = PlanArea(a, out var plan);
            if (err != null) return err;
            var old = new List<(Pawn p, Area area)>();
            var r = ToolResult.Success("");
            foreach (var p in plan.pawns)
            {
#if RW15_OR_NEWER
                var prev = p.playerSettings.AreaRestrictionInPawnCurrentMap;
                if (prev == plan.area) continue;
                old.Add((p, prev));
                p.playerSettings.AreaRestrictionInPawnCurrentMap = plan.area;
#else
                var prev = p.playerSettings.AreaRestriction;
                if (prev == plan.area) continue;
                old.Add((p, prev));
                p.playerSettings.AreaRestriction = plan.area;
#endif
                r.WithChange(Tx("ChangeArea", Label(p), AreaLabel(prev), AreaLabel(plan.area)));
            }
            r.Text = old.Count == 0 ? "Everyone already had that area; nothing changed."
                : "Allowed area set to " + (plan.area == null ? "unrestricted" : "'" + Strip(plan.area.Label) + "'") + " for " + string.Join(", ", old.Select(x => Label(x.p))) + ".";
            if (plan.area != null && plan.area.TrueCount == 0) r.Text += " Warning: that area is empty, so they can't go anywhere useful.";
            if (old.Count > 0)
                r.WithUndo(() =>
                {
                    foreach (var (p, prev) in old)
                    {
                        if (p == null || p.Destroyed || p.playerSettings == null || p.MapHeld == null) continue;
                        if (prev != null && (prev.areaManager == null || !prev.areaManager.AllAreas.Contains(prev) || prev.Map != p.MapHeld)) continue;
#if RW15_OR_NEWER
                        p.playerSettings.AreaRestrictionInPawnCurrentMap = prev;
#else
                        p.playerSettings.AreaRestriction = prev;
#endif
                    }
                }, Tx("UndoRestore"));
            return r;
        }

        // ================= policies =================
        static string KindLabel(string kind) => Tx(kind == "apparel" ? "KindApparel" : kind == "food" ? "KindFood" : "KindDrug");

        sealed class PolicyPlan { public List<Pawn> pawns = new List<Pawn>(); public string kind; public Policy policy; }

#if RW15_OR_NEWER
        static List<Policy> AllPolicies(string kind)
        {
            var g = Current.Game;
            if (kind == "apparel") return g.outfitDatabase.AllOutfits.Cast<Policy>().ToList();
            if (kind == "food") return g.foodRestrictionDatabase.AllFoodRestrictions.Cast<Policy>().ToList();
            return g.drugPolicyDatabase.AllPolicies.Cast<Policy>().ToList();
        }

        static Policy Current_(Pawn p, string kind)
        {
            if (kind == "apparel") return p.outfits?.CurrentApparelPolicy;
            if (kind == "food") return p.foodRestriction?.CurrentFoodPolicy;
            return p.drugs?.CurrentPolicy;
        }

        static void Assign(Pawn p, string kind, Policy pol)
        {
            if (kind == "apparel") p.outfits.CurrentApparelPolicy = (ApparelPolicy)pol;
            else if (kind == "food") p.foodRestriction.CurrentFoodPolicy = (FoodPolicy)pol;
            else p.drugs.CurrentPolicy = (DrugPolicy)pol;
        }
#else
        // 1.4: Outfit, FoodRestriction and DrugPolicy share no base class (1.5 added Policy); wrapped for this tool.
        sealed class Policy : IEquatable<Policy>
        {
            public readonly object value;
            public Policy(object value) { this.value = value; }
            public static Policy Of(object value) => value == null ? null : new Policy(value);
            public string label => value is Outfit o ? o.label : value is FoodRestriction f ? f.label : (value as DrugPolicy)?.label;
            public bool Equals(Policy other) => !ReferenceEquals(other, null) && ReferenceEquals(value, other.value);
            public override bool Equals(object obj) => Equals(obj as Policy);
            public override int GetHashCode() => value.GetHashCode();
            public static bool operator ==(Policy a, Policy b) => ReferenceEquals(a, null) ? ReferenceEquals(b, null) : a.Equals(b);
            public static bool operator !=(Policy a, Policy b) => !(a == b);
        }

        static List<Policy> AllPolicies(string kind)
        {
            var g = Current.Game;
            if (kind == "apparel") return g.outfitDatabase.AllOutfits.Select(x => new Policy(x)).ToList();
            if (kind == "food") return g.foodRestrictionDatabase.AllFoodRestrictions.Select(x => new Policy(x)).ToList();
            return g.drugPolicyDatabase.AllPolicies.Select(x => new Policy(x)).ToList();
        }

        static Policy Current_(Pawn p, string kind)
        {
            if (kind == "apparel") return Policy.Of(p.outfits?.CurrentOutfit);
            if (kind == "food") return Policy.Of(p.foodRestriction?.CurrentFoodRestriction);
            return Policy.Of(p.drugs?.CurrentPolicy);
        }

        static void Assign(Pawn p, string kind, Policy pol)
        {
            if (kind == "apparel") p.outfits.CurrentOutfit = (Outfit)pol.value;
            else if (kind == "food") p.foodRestriction.CurrentFoodRestriction = (FoodRestriction)pol.value;
            else p.drugs.CurrentPolicy = (DrugPolicy)pol.value;
        }
#endif

        static bool Supports(Pawn p, string kind)
        {
            if (kind == "apparel") return p.outfits != null;
            if (kind == "food") return p.foodRestriction != null && p.foodRestriction.Configurable;
            return p.drugs != null;
        }

        static ToolResult PlanPolicy(JsonValue a, out PolicyPlan plan)
        {
            plan = new PolicyPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.kind = a.GetString("kind")?.Trim().ToLowerInvariant();
            if (plan.kind == "drugs" || plan.kind == "drug_policy") plan.kind = "drug";
            if (plan.kind == "outfit" || plan.kind == "clothes" || plan.kind == "clothing") plan.kind = "apparel";
            if (plan.kind != "apparel" && plan.kind != "food" && plan.kind != "drug") return Invalid("kind must be apparel, food or drug.");
            string q = a.GetString("policy")?.Trim();
            if (string.IsNullOrEmpty(q)) return Invalid("policy (name) is required.");
            var all = AllPolicies(plan.kind);
            plan.policy = all.FirstOrDefault(x => string.Equals(x.label, q, StringComparison.OrdinalIgnoreCase));
            if (plan.policy == null)
            {
                var partial = all.Where(x => x.label != null && x.label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partial.Count == 1) plan.policy = partial[0];
                else return NotFound("No " + plan.kind + " policy called '" + q + "'. Available: " + string.Join(", ", all.Select(x => x.label)) + ".");
            }
            var refs = new Refs(map);
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (!refs.TryPawns(pawnArg, plan.pawns, out var perr)) return NotFound(perr);
            string kind = plan.kind;
            if (HasAll(pawnArg)) plan.pawns.RemoveAll(p => !Supports(p, kind));
            foreach (var p in plan.pawns)
                if (!Supports(p, plan.kind)) return Invalid(Label(p) + " (" + PawnInfo.Status(p) + ") has no " + plan.kind + " policy.");
            if (plan.pawns.Count == 0) return Invalid("None of these pawns use " + plan.kind + " policies.");
            return null;
        }

        static ToolResult SetPolicy(JsonValue a)
        {
            var err = PlanPolicy(a, out var plan);
            if (err != null) return err;
            var old = new List<(Pawn p, Policy pol)>();
            var r = ToolResult.Success("");
            foreach (var p in plan.pawns)
            {
                var prev = Current_(p, plan.kind);
                if (prev == plan.policy) continue;
                Assign(p, plan.kind, plan.policy);
                old.Add((p, prev));
                r.WithChange(Tx("ChangePolicy", Label(p), KindLabel(plan.kind), prev?.label ?? "-", plan.policy.label));
            }
            r.Text = old.Count == 0 ? "They already use '" + plan.policy.label + "'; nothing changed."
                : plan.kind + " policy '" + plan.policy.label + "' assigned to " + string.Join(", ", old.Select(x => Label(x.p))) + ".";
            string kind = plan.kind;
            if (old.Count > 0)
                r.WithUndo(() =>
                {
                    var still = AllPolicies(kind);
                    foreach (var (p, prev) in old)
                        if (p != null && !p.Destroyed && prev != null && still.Contains(prev) && Supports(p, kind)) Assign(p, kind, prev);
                }, Tx("UndoRestore"));
            return r;
        }
    }
}
