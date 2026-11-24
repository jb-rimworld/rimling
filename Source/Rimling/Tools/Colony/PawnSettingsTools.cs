using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
                              "or \"unrestricted\" to remove the restriction. The error lists existing areas if the name is unknown. Tips: during raids or toxic " +
                              "fallout a small area inside the walls keeps non-fighters safe (set it back afterwards); an area can also keep pawns away from a " +
                              "dangerous spot or far-off tasks. For whole animal groups use manage_animals set_area.",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn, or \"all\""), "Who to restrict.", 60), true)
                    .Prop("area", Schema.String("Area name, \"home\" or \"unrestricted\"."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanArea(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewArea", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), AreaLabel(plan.area))); },
                Execute = (ctx, a) => SetArea(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_policy",
                Category = Category,
                Description = "Assign an apparel, food, drug or reading (1.5+) policy, or a Combat Extended loadout, to pawns (Assign tab). policy is the name as " +
                              "shown in the game; omit it (or \"?\") to list all policies of that kind with how many pawns use them (loadouts with their slots). " +
                              "Unknown names list the options. Policies are shared, so this does not edit a policy; create_from copies an existing policy under " +
                              "the new name given in policy (1.5+, not for loadouts) and assigns it to pawns if given. " +
                              "For CE loadouts supply slots [{def: Ammo_556x45mmNATO_FMJ, count: 60}] to create/replace a named loadout; actual items must still be picked up. Tips: Worker/Soldier apparel for fighters, a food policy without lavish meals saves resources, 'No drugs' or social-only for addiction-prone pawns.",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn, or \"all\""), "Who gets the policy (needed to assign).", 60))
                    .Prop("kind", Schema.Enum("Which policy type. loadout = Combat Extended only.", "apparel", "food", "drug", "reading", "loadout"), true)
                    .Prop("policy", Schema.String("Policy name, e.g. 'Worker', 'Lavish', 'No drugs'. Omit or \"?\" to list."))
                    .Prop("create_from", Schema.String("Existing policy to copy; the copy is named after policy."))
                    .Prop("slots", Schema.Array(Schema.Object().Prop("def", Schema.String("Exact item defName"), true).Prop("count", Schema.Integer("Desired count", 1, 200), true).Build(), "CE only: replace own slots; creates named loadout if absent.", 20))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => PreviewPolicy(a),
                Execute = (ctx, a) => SetPolicy(ctx, a)
            });
        }

        // ================= allowed area (shared with manage_animals) =================
        internal static string AreaLabel(Area a) => a == null ? Tx("Unrestricted") : Strip(a.Label);

        // Resolves an allowed-area argument; null area = unrestricted.
        internal static ToolResult ResolveAllowedArea(Map map, string q, out Area area)
        {
            area = null;
            q = q?.Trim();
            if (string.IsNullOrEmpty(q)) return Invalid("area is required (a name, \"home\" or \"unrestricted\").");
            var ql = q.ToLowerInvariant();
            if (ql == "unrestricted" || ql == "none" || ql == "any" || ql == "anywhere" || ql == "everywhere") return null;
            var areas = map.areaManager.AllAreas.Where(x => x != null && x.AssignableAsAllowed()).ToList();
            if (ql == "home") area = map.areaManager.Home;
            if (area == null) area = areas.FirstOrDefault(x => string.Equals(x.Label, q, StringComparison.OrdinalIgnoreCase));
            if (area == null)
            {
                var partial = areas.Where(x => x.Label != null && x.Label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partial.Count == 1) area = partial[0];
                else return NotFound("No allowed area called '" + q + "'. Areas on this map: " + (areas.Count == 0 ? "none" : string.Join(", ", areas.Select(x => x.Label))) +
                                     ". (Use manage_area with action=create to make a new allowed area.)");
            }
            return null;
        }

        internal static bool CanRestrict(Pawn p, Map map, out string why)
        {
            why = null;
            if (p.playerSettings == null || !p.playerSettings.SupportsAllowedAreas || p.Faction != Faction.OfPlayer)
                why = Label(p) + " (" + PawnInfo.Status(p) + ") can't be restricted to an area.";
            else if (p.MapHeld != map) why = Label(p) + " is not on this map.";
            return why == null;
        }

        internal static Area CurrentArea(Pawn p)
        {
            if (p?.playerSettings == null) return null;
#if RW15_OR_NEWER
            return p.playerSettings.AreaRestrictionInPawnCurrentMap;
#else
            return p.playerSettings.AreaRestriction;
#endif
        }

        static void AssignArea(Pawn p, Area a)
        {
#if RW15_OR_NEWER
            p.playerSettings.AreaRestrictionInPawnCurrentMap = a;
#else
            p.playerSettings.AreaRestriction = a;
#endif
        }

        // Sets the area for every pawn (already validated) and returns an undoable result.
        internal static ToolResult ApplyArea(List<Pawn> pawns, Area area, ToolContext ctx = null)
        {
            var old = new List<(Pawn p, Area area)>();
            var r = ToolResult.Success("");
            foreach (var p in pawns)
            {
                var prev = CurrentArea(p);
                if (prev == area) continue;
                old.Add((p, prev));
                AssignArea(p, area);
                if (ToolRegistry.IsFairAutopilot(ctx) && Rimling.Brain.CombatWatcher.AnyFight)
                    CombatRecoveryState.Note("area:" + p.thingIDNumber, AreaLabel(prev), AreaLabel(area),
                        "set allowed area for " + Label(p) + " (id " + p.thingIDNumber + ") back to '" + AreaLabel(prev) + "'");
                r.WithChange(Tx("ChangeArea", Label(p), AreaLabel(prev), AreaLabel(area)));
            }
            r.Text = old.Count == 0 ? "Everyone already had that area; nothing changed."
                : "Allowed area set to " + (area == null ? "unrestricted" : "'" + Strip(area.Label) + "'") + " for " + string.Join(", ", old.Select(x => Label(x.p))) + ".";
            if (area != null && area.TrueCount == 0) r.Text += " Warning: that area is empty, so they can't go anywhere useful.";
            if (old.Count > 0)
                r.WithUndo(() =>
                {
                    foreach (var (p, prev) in old)
                    {
                        if (p == null || p.Destroyed || p.playerSettings == null || p.MapHeld == null) continue;
                        if (prev != null && (prev.areaManager == null || !prev.areaManager.AllAreas.Contains(prev) || prev.Map != p.MapHeld)) continue;
                        AssignArea(p, prev);
                    }
                }, Tx("UndoRestore"));
            return r;
        }

        sealed class AreaPlan { public List<Pawn> pawns = new List<Pawn>(); public Area area; }

        static ToolResult PlanArea(JsonValue a, out AreaPlan plan)
        {
            plan = new AreaPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var aerr = ResolveAllowedArea(map, a.GetString("area"), out plan.area);
            if (aerr != null) return aerr;
            var refs = new Refs(map);
            var tmp = new List<Pawn>();
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (!refs.TryPawns(pawnArg, tmp, out var perr)) return NotFound(perr);
            bool all = HasAll(pawnArg);
            foreach (var p in tmp)
            {
                if (!CanRestrict(p, map, out var why)) { if (all) continue; return Invalid(why); }
                plan.pawns.Add(p);
            }
            if (plan.pawns.Count == 0) return Invalid("None of these pawns can be restricted to an area here.");
            return null;
        }

        static ToolResult SetArea(ToolContext ctx, JsonValue a)
        {
            var err = PlanArea(a, out var plan);
            if (err != null) return err;
            return ApplyArea(plan.pawns, plan.area, ctx);
        }

        // ================= policies =================
        static string KindLabel(string kind) => Tx(kind == "apparel" ? "KindApparel" : kind == "food" ? "KindFood" : kind == "reading" ? "KindReading" : kind == "loadout" ? "KindLoadout" : "KindDrug");

        sealed class PolicyPlan
        {
            public List<Pawn> pawns = new List<Pawn>();
            public string kind;
            public Policy policy;
            public bool list;
            public Policy createFrom;    // create mode: copy of this under newName
            public string newName;
        }

#if RW15_OR_NEWER
        static List<Policy> AllPolicies(string kind)
        {
            var g = Current.Game;
            if (kind == "apparel") return g.outfitDatabase.AllOutfits.Cast<Policy>().ToList();
            if (kind == "food") return g.foodRestrictionDatabase.AllFoodRestrictions.Cast<Policy>().ToList();
            if (kind == "reading") return g.readingPolicyDatabase?.AllReadingPolicies?.Cast<Policy>().ToList() ?? new List<Policy>();
            return g.drugPolicyDatabase.AllPolicies.Cast<Policy>().ToList();
        }

        static Policy Current_(Pawn p, string kind)
        {
            if (kind == "apparel") return p.outfits?.CurrentApparelPolicy;
            if (kind == "food") return p.foodRestriction?.CurrentFoodPolicy;
            if (kind == "reading") return p.reading?.CurrentPolicy;
            return p.drugs?.CurrentPolicy;
        }

        static void Assign(Pawn p, string kind, Policy pol)
        {
            if (kind == "apparel") p.outfits.CurrentApparelPolicy = (ApparelPolicy)pol;
            else if (kind == "food") p.foodRestriction.CurrentFoodPolicy = (FoodPolicy)pol;
            else if (kind == "reading") p.reading.CurrentPolicy = (ReadingPolicy)pol;
            else p.drugs.CurrentPolicy = (DrugPolicy)pol;
        }

        static Policy MakeNew(string kind)
        {
            var g = Current.Game;
            if (kind == "apparel") return g.outfitDatabase.MakeNewOutfit();
            if (kind == "food") return g.foodRestrictionDatabase.MakeNewFoodRestriction();
            if (kind == "reading") return g.readingPolicyDatabase.MakeNewReadingPolicy();
            return g.drugPolicyDatabase.MakeNewDrugPolicy();
        }

        static void TryDeletePolicy(string kind, Policy pol)
        {
            try
            {
                var g = Current.Game;
                if (kind == "apparel") g.outfitDatabase.TryDelete((ApparelPolicy)pol);
                else if (kind == "food") g.foodRestrictionDatabase.TryDelete((FoodPolicy)pol);
                else if (kind == "reading") g.readingPolicyDatabase.TryDelete((ReadingPolicy)pol);
                else g.drugPolicyDatabase.TryDelete((DrugPolicy)pol);
            }
            catch (Exception e) { LogOnce("delete policy", e); }
        }

        static readonly bool CanCreatePolicies = true;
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
            if (kind == "reading") return new List<Policy>();
            return g.drugPolicyDatabase.AllPolicies.Select(x => new Policy(x)).ToList();
        }

        static Policy Current_(Pawn p, string kind)
        {
            if (kind == "apparel") return Policy.Of(p.outfits?.CurrentOutfit);
            if (kind == "food") return Policy.Of(p.foodRestriction?.CurrentFoodRestriction);
            if (kind == "reading") return null;
            return Policy.Of(p.drugs?.CurrentPolicy);
        }

        static void Assign(Pawn p, string kind, Policy pol)
        {
            if (kind == "apparel") p.outfits.CurrentOutfit = (Outfit)pol.value;
            else if (kind == "food") p.foodRestriction.CurrentFoodRestriction = (FoodRestriction)pol.value;
            else if (kind == "drug") p.drugs.CurrentPolicy = (DrugPolicy)pol.value;
        }

        static Policy MakeNew(string kind) => null;
        static void TryDeletePolicy(string kind, Policy pol) { }
        static readonly bool CanCreatePolicies = false;
#endif

        static bool Supports(Pawn p, string kind)
        {
            if (kind == "apparel") return p.outfits != null;
            if (kind == "food") return p.foodRestriction != null && p.foodRestriction.Configurable;
#if RW15_OR_NEWER
            if (kind == "reading") return p.reading != null;
#else
            if (kind == "reading") return false;
#endif
            return p.drugs != null;
        }

        static string NormalizeKind(string kind)
        {
            kind = kind?.Trim().ToLowerInvariant();
            if (kind == "drugs" || kind == "drug_policy") return "drug";
            if (kind == "outfit" || kind == "clothes" || kind == "clothing") return "apparel";
            if (kind == "books" || kind == "book") return "reading";
            if (kind == "loadouts" || kind == "ce_loadout") return "loadout";
            return kind;
        }

        static bool IsListQuery(string q) => string.IsNullOrEmpty(q) || q == "?" || string.Equals(q, "list", StringComparison.OrdinalIgnoreCase);

        static Policy FindPolicy(List<Policy> all, string q)
        {
            var hit = all.FirstOrDefault(x => string.Equals(x.label, q, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            var partial = all.Where(x => x.label != null && x.label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            return partial.Count == 1 ? partial[0] : null;
        }

        static ToolResult PlanPolicy(JsonValue a, out PolicyPlan plan)
        {
            plan = new PolicyPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.kind = NormalizeKind(a.GetString("kind"));
            if (plan.kind != "apparel" && plan.kind != "food" && plan.kind != "drug" && plan.kind != "reading")
                return Invalid("kind must be apparel, food, drug, reading or loadout.");
#if !RW15_OR_NEWER
            if (plan.kind == "reading") return ToolResult.Fail("unavailable", "Reading policies are not available in this RimWorld version (they came with 1.5).");
#endif
            string q = a.GetString("policy")?.Trim();
            string from = a.GetString("create_from")?.Trim();
            var all = AllPolicies(plan.kind);
            if (!string.IsNullOrEmpty(from))
            {
                if (!CanCreatePolicies) return ToolResult.Fail("unavailable", "Creating policies needs RimWorld 1.5 or newer.");
                if (IsListQuery(q)) return Invalid("create_from needs the new policy's name in policy.");
                if (all.Any(x => string.Equals(x.label, q, StringComparison.OrdinalIgnoreCase))) return Invalid("A " + plan.kind + " policy called '" + q + "' already exists.");
                plan.createFrom = FindPolicy(all, from);
                if (plan.createFrom == null) return NotFound("No " + plan.kind + " policy called '" + from + "' to copy. Available: " + string.Join(", ", all.Select(x => x.label)) + ".");
                plan.newName = q;
            }
            else if (IsListQuery(q)) { plan.list = true; return null; }
            else
            {
                plan.policy = FindPolicy(all, q);
                if (plan.policy == null) return NotFound("No " + plan.kind + " policy called '" + q + "'. Available: " + string.Join(", ", all.Select(x => x.label)) + ".");
            }
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (Items(pawnArg).Count == 0)
            {
                if (plan.createFrom != null) return null;   // create only
                return Invalid("pawns is required to assign a policy.");
            }
            var refs = new Refs(map);
            if (!refs.TryPawns(pawnArg, plan.pawns, out var perr)) return NotFound(perr);
            string kind = plan.kind;
            if (HasAll(pawnArg)) plan.pawns.RemoveAll(p => !Supports(p, kind));
            foreach (var p in plan.pawns)
                if (!Supports(p, plan.kind)) return Invalid(Label(p) + " (" + PawnInfo.Status(p) + ") has no " + plan.kind + " policy.");
            if (plan.pawns.Count == 0) return Invalid("None of these pawns use " + plan.kind + " policies.");
            return null;
        }

        static string PreviewPolicy(JsonValue a)
        {
            if (NormalizeKind(a.GetString("kind")) == "loadout" && a.Has("slots"))
                return "Rimling.Auto3.LoadoutChanged".Translate(a.GetString("policy", "")).Resolve();
            if (NormalizeKind(a.GetString("kind")) == "loadout")
            {
                var lerr = PlanLoadout(a, out var lp);
                return PreviewOrProblem(lerr, () => lp.list ? Tx("PreviewPolicyList", KindLabel("loadout"))
                    : Tx("PreviewPolicy", JoinLimited(lp.pawns.Select(p => Label(p)).ToList(), 6), KindLabel("loadout"), CELoadouts.LabelOf(lp.loadout)));
            }
            var err = PlanPolicy(a, out var plan);
            return PreviewOrProblem(err, () =>
            {
                if (plan.list) return Tx("PreviewPolicyList", KindLabel(plan.kind));
                if (plan.createFrom != null)
                {
                    var s = Tx("PreviewPolicyCreate", KindLabel(plan.kind), plan.newName, plan.createFrom.label);
                    if (plan.pawns.Count > 0) s += " " + Tx("PreviewPolicy", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), KindLabel(plan.kind), plan.newName);
                    return s;
                }
                return Tx("PreviewPolicy", JoinLimited(plan.pawns.Select(p => Label(p)).ToList(), 6), KindLabel(plan.kind), plan.policy.label);
            });
        }

        static List<Pawn> PolicyUsers(Map map)
        {
            return map.mapPawns.AllPawns.Where(p => p != null && !p.Dead && (p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony)).ToList();
        }

        static ToolResult ListPolicies(string kind)
        {
            RequireMap(out var map, out _);
            var all = AllPolicies(kind);
            var users = map != null ? PolicyUsers(map).Where(p => Supports(p, kind)).ToList() : new List<Pawn>();
            var arr = JsonValue.NewArray();
            foreach (var pol in all)
            {
                var who = users.Where(p => Current_(p, kind) == pol).ToList();
                var o = JsonValue.NewObject().Set("name", pol.label).Set("users", who.Count);
                if (who.Count > 0 && who.Count <= 6) o["who"] = StrArray(who.Select(p => Label(p)));
                arr.Add(o);
            }
            return ToolResult.Success(all.Count + " " + kind + " policies (users on this map).", JsonValue.NewObject().Set("policies", arr));
        }

        static bool IsUnrestrictedDrugPolicy(Policy policy)
        {
#if RW15_OR_NEWER
            var drug = policy as DrugPolicy;
#else
            var drug = policy?.value as DrugPolicy;
#endif
            string def = drug?.sourceDef?.defName ?? "";
            string label = policy?.label ?? "";
            return def.IndexOf("unrestricted", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.Equals("Unrestricted", StringComparison.OrdinalIgnoreCase) || label.Equals("Anything", StringComparison.OrdinalIgnoreCase) ||
                   label.Equals("Unbeschränkt", StringComparison.OrdinalIgnoreCase) || label.Equals("Uneingeschränkt", StringComparison.OrdinalIgnoreCase);
        }

        static ToolResult SetPolicy(ToolContext ctx, JsonValue a)
        {
            if (NormalizeKind(a.GetString("kind")) == "loadout") return a.Has("slots") ? EditLoadout(a) : SetLoadout(a);
            var err = PlanPolicy(a, out var plan);
            if (err != null) return err;
            if (plan.list) return ListPolicies(plan.kind);
            if (ToolRegistry.IsFairAutopilot(ctx) && plan.kind == "drug" && IsUnrestrictedDrugPolicy(plan.policy ?? plan.createFrom))
                return ToolResult.Fail("not_allowed", "Fair autopilot will not assign or copy an unrestricted drug policy. Address the causal need first or choose a controlled social/medical policy.");
            string kind = plan.kind;
            Policy created = null;
            var r = ToolResult.Success("");
            if (plan.createFrom != null)
            {
                created = MakeNew(kind);
                if (created == null) return ToolResult.Fail("failed", "Could not create the policy.");
#if RW15_OR_NEWER
                created.CopyFrom(plan.createFrom);
                created.label = plan.newName;
#endif
                plan.policy = created;
                r.WithChange(Tx("ChangePolicyCreated", KindLabel(kind), plan.newName, plan.createFrom.label));
            }
            var old = new List<(Pawn p, Policy pol)>();
            foreach (var p in plan.pawns)
            {
                var prev = Current_(p, kind);
                if (prev == plan.policy) continue;
                Assign(p, kind, plan.policy);
                old.Add((p, prev));
                r.WithChange(Tx("ChangePolicy", Label(p), KindLabel(kind), prev?.label ?? "-", plan.policy.label));
            }
            string text = created != null ? "Created " + kind + " policy '" + plan.newName + "' as a copy of '" + plan.createFrom.label + "' (edit its filter in the game's policy dialog if needed). " : "";
            if (old.Count > 0) text += kind + " policy '" + plan.policy.label + "' assigned to " + string.Join(", ", old.Select(x => Label(x.p))) + ".";
            else if (plan.pawns.Count > 0) text += "They already use '" + plan.policy.label + "'; nothing changed.";
            r.Text = text.Trim();
            if (old.Count > 0 || created != null)
                r.WithUndo(() =>
                {
                    var still = AllPolicies(kind);
                    foreach (var (p, prev) in old)
                        if (p != null && !p.Destroyed && prev != null && still.Contains(prev) && Supports(p, kind)) Assign(p, kind, prev);
                    if (created != null && still.Contains(created)) TryDeletePolicy(kind, created);
                }, Tx(created != null ? "UndoPolicyCreated" : "UndoRestore"));
            return r;
        }

        // ================= Combat Extended loadouts (reflection, never a hard reference) =================
        static class CELoadouts
        {
            static bool init, ok;
            static PropertyInfo pLoadouts;
            static MethodInfo mGet, mSet;

            public static bool Available
            {
                get
                {
                    if (!Rimling.Tools.Cheats.CECompat.Active) return false;
                    if (init) return ok;
                    init = true;
                    try
                    {
                        var tMgr = GenTypes.GetTypeInAnyAssembly("CombatExtended.LoadoutManager");
                        var tUtil = GenTypes.GetTypeInAnyAssembly("CombatExtended.Utility_Loadouts");
                        var tLoadout = GenTypes.GetTypeInAnyAssembly("CombatExtended.Loadout");
                        pLoadouts = tMgr?.GetProperty("Loadouts", BindingFlags.Public | BindingFlags.Static);
                        if (tUtil != null && tLoadout != null)
                        {
                            mGet = tUtil.GetMethod("GetLoadout", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Pawn) }, null);
                            mSet = tUtil.GetMethod("SetLoadout", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Pawn), tLoadout }, null);
                        }
                        ok = pLoadouts != null && mGet != null && mSet != null;
                    }
                    catch (Exception e) { LogOnce("CE loadouts init", e); ok = false; }
                    return ok;
                }
            }

            public static List<object> All()
            {
                var res = new List<object>();
                try { if (pLoadouts.GetValue(null) is IList l) foreach (var x in l) if (x != null) res.Add(x); }
                catch (Exception e) { LogOnce("CE loadouts list", e); }
                return res;
            }

            public static string LabelOf(object loadout)
            {
                if (loadout == null) return "-";
                try { return loadout.GetType().GetField("label")?.GetValue(loadout) as string ?? "?"; } catch { return "?"; }
            }

            public static object Get(Pawn p) { try { return mGet.Invoke(null, new object[] { p }); } catch (Exception e) { LogOnce("CE get loadout", e); return null; } }
            public static void Set(Pawn p, object l) { mSet.Invoke(null, new object[] { p, l }); }

            public static string Slots(object loadout)
            {
                try
                {
                    if (!(loadout.GetType().GetProperty("Slots")?.GetValue(loadout) is IEnumerable slots)) return "";
                    var parts = new List<string>();
                    foreach (var s in slots)
                    {
                        if (s == null) continue;
                        var t = s.GetType();
                        object count = t.GetProperty("count")?.GetValue(s);
                        string label = t.GetProperty("label")?.GetValue(s) as string;
                        parts.Add(count + "x " + (label ?? "?"));
                        if (parts.Count >= 12) { parts.Add("…"); break; }
                    }
                    return string.Join(", ", parts);
                }
                catch { return ""; }
            }
        }

        static bool SupportsLoadout(Pawn p) => p != null && p.IsColonist && p.RaceProps != null && p.RaceProps.Humanlike;

        sealed class LoadoutPlan { public List<Pawn> pawns = new List<Pawn>(); public object loadout; public bool list; }

        static ToolResult PlanLoadout(JsonValue a, out LoadoutPlan plan)
        {
            plan = new LoadoutPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!CELoadouts.Available) return ToolResult.Fail("unavailable", "Combat Extended is not active, so there are no loadouts.");
            if (a.Has("create_from")) return Invalid("create_from is not supported for loadouts; create them in Combat Extended's loadout dialog.");
            string q = a.GetString("policy")?.Trim();
            if (IsListQuery(q)) { plan.list = true; return null; }
            var all = CELoadouts.All();
            plan.loadout = all.FirstOrDefault(x => string.Equals(CELoadouts.LabelOf(x), q, StringComparison.OrdinalIgnoreCase));
            if (plan.loadout == null)
            {
                var partial = all.Where(x => CELoadouts.LabelOf(x).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partial.Count == 1) plan.loadout = partial[0];
                else return NotFound("No loadout called '" + q + "'. Available: " + string.Join(", ", all.Select(CELoadouts.LabelOf)) + ".");
            }
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (Items(pawnArg).Count == 0) return Invalid("pawns is required to assign a loadout.");
            var refs = new Refs(map);
            if (!refs.TryPawns(pawnArg, plan.pawns, out var perr)) return NotFound(perr);
            if (HasAll(pawnArg)) plan.pawns.RemoveAll(p => !SupportsLoadout(p));
            foreach (var p in plan.pawns)
                if (!SupportsLoadout(p)) return Invalid(Label(p) + " (" + PawnInfo.Status(p) + ") can't have a loadout.");
            if (plan.pawns.Count == 0) return Invalid("None of these pawns can have a loadout.");
            return null;
        }

        static ToolResult EditLoadout(JsonValue a)
        {
            if (!RequireMap(out var map, out var failure)) return failure;
            if (!CELoadouts.Available) return ToolResult.Fail("unavailable", "CE loadouts unavailable.");
            string name = a.GetString("policy", "").Trim();
            var slots = a["slots"];
            if (name.Length < 1 || name.Length > 80 || slots == null || !slots.IsArray || slots.Count > 20)
                return Invalid("policy needs a name (1..80 chars) and slots an array of at most 20 {def,count} entries.");
            var pawns = new List<Pawn>();
            if (a.Has("pawns") && !new Refs(map).TryPawns(a["pawns"], pawns, out var why)) return NotFound(why);
            if (pawns.Any(p => !SupportsLoadout(p))) return Invalid("Only human colonists support CE loadouts.");
            var definitions = new List<(ThingDef def, int count)>();
            foreach (var slot in slots.Arr)
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(slot.GetString("def", ""));
                int count = slot.GetInt("count", 1);
                if (def == null || def.category != ThingCategory.Item || count < 1 || count > 200) return Invalid("Each slot needs an existing item def and count 1..200.");
                if (definitions.Any(x => x.def == def)) return Invalid("Duplicate item def in slots.");
                definitions.Add((def, count));
            }
            var matches = CELoadouts.All().Where(x => string.Equals(CELoadouts.LabelOf(x), name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1) return ToolResult.Fail("ambiguous", "Multiple loadouts have this name.");
            object loadout = matches.FirstOrDefault(); bool created = loadout == null;
            var lt = GenTypes.GetTypeInAnyAssembly("CombatExtended.Loadout");
            var st = GenTypes.GetTypeInAnyAssembly("CombatExtended.LoadoutSlot");
            var mt = GenTypes.GetTypeInAnyAssembly("CombatExtended.LoadoutManager");
            var ctor = lt?.GetConstructor(new[] { typeof(string) });
            var slotCtor = st?.GetConstructor(new[] { typeof(ThingDef), typeof(int) });
            var add = mt?.GetMethod("AddLoadout", BindingFlags.Public | BindingFlags.Static);
            var remove = mt?.GetMethod("RemoveLoadout", BindingFlags.Public | BindingFlags.Static);
            var own = lt?.GetProperty("OwnSlots") ?? lt?.GetProperty("Slots");
            if (ctor == null || slotCtor == null || add == null || remove == null || own == null)
                return ToolResult.Fail("unavailable", "CE loadout API differs; no change made.");
            if (loadout != null && (bool?)lt.GetField("defaultLoadout")?.GetValue(loadout) == true) return Invalid("Do not edit CE's default loadout; give a new name.");
            if (created) loadout = ctor.Invoke(new object[] { name });
            var nativeSlots = own.GetValue(loadout) as IList;
            if (nativeSlots == null || nativeSlots.IsReadOnly) return ToolResult.Fail("unavailable", "CE own slots are not editable.");
            var oldSlots = nativeSlots.Cast<object>().ToList();
            var newSlots = definitions.Select(x => slotCtor.Invoke(new object[] { x.def, x.count })).ToList();
            var oldAssignments = pawns.Select(p => (p, l: CELoadouts.Get(p))).ToList();
            void Restore()
            {
                nativeSlots.Clear(); foreach (var slot in oldSlots) nativeSlots.Add(slot);
                foreach (var x in oldAssignments) if (!x.p.Destroyed && x.l != null) CELoadouts.Set(x.p, x.l);
                if (created && CELoadouts.All().Contains(loadout)) remove.Invoke(null, new[] { loadout });
            }
            try
            {
                nativeSlots.Clear(); foreach (var slot in newSlots) nativeSlots.Add(slot);
                if (created) add.Invoke(null, new[] { loadout });
                foreach (var p in pawns) CELoadouts.Set(p, loadout);
            }
            catch (Exception e) { Restore(); return ToolResult.Fail("failed", "CE loadout edit rolled back: " + (e.InnerException ?? e).Message); }
            return ToolResult.Success("Loadout configured. No items were created or moved: use normal loadout work or order_pawn take/reload and verify readiness.")
                .WithChange("Rimling.Auto3.LoadoutChanged".Translate(name).Resolve()).WithUndo(Restore, Tx("UndoRestore"));
        }

        static ToolResult SetLoadout(JsonValue a)
        {
            var err = PlanLoadout(a, out var plan);
            if (err != null) return err;
            if (plan.list)
            {
                RequireMap(out var map, out _);
                var cols = map != null ? map.mapPawns.FreeColonists.Where(SupportsLoadout).ToList() : new List<Pawn>();
                var assigned = cols.Select(p => (p, l: CELoadouts.Get(p))).ToList();
                var arr = JsonValue.NewArray();
                int used = 0;
                foreach (var l in CELoadouts.All())
                {
                    var who = assigned.Where(x => ReferenceEquals(x.l, l)).Select(x => Label(x.p)).ToList();
                    var o = JsonValue.NewObject().Set("name", CELoadouts.LabelOf(l)).Set("users", who.Count).Set("slots", CELoadouts.Slots(l));
                    if (who.Count > 0 && who.Count <= 6) o["who"] = StrArray(who);
                    if (!AddWithBudget(arr, o, ref used)) break;
                }
                return ToolResult.Success(arr.Count + " Combat Extended loadouts.", JsonValue.NewObject().Set("loadouts", arr));
            }
            var old = new List<(Pawn p, object l)>();
            var r = ToolResult.Success("");
            string name = CELoadouts.LabelOf(plan.loadout);
            foreach (var p in plan.pawns)
            {
                var prev = CELoadouts.Get(p);
                if (ReferenceEquals(prev, plan.loadout)) continue;
                try { CELoadouts.Set(p, plan.loadout); }
                catch (Exception e) { LogOnce("CE set loadout", e); return ToolResult.Fail("failed", "Combat Extended refused the loadout: " + (e.InnerException ?? e).Message); }
                old.Add((p, prev));
                r.WithChange(Tx("ChangePolicy", Label(p), KindLabel("loadout"), CELoadouts.LabelOf(prev), name));
            }
            r.Changed = old.Count > 0;
            r.Text = old.Count == 0 ? "They already use '" + name + "'; nothing changed." : "Loadout '" + name + "' assigned to " + string.Join(", ", old.Select(x => Label(x.p))) + ".";
            if (old.Count > 0)
                r.WithUndo(() =>
                {
                    if (!CELoadouts.Available) return;
                    var still = CELoadouts.All();
                    foreach (var (p, prev) in old)
                        if (p != null && !p.Destroyed && prev != null && still.Contains(prev))
                            try { CELoadouts.Set(p, prev); } catch (Exception e) { LogOnce("CE undo loadout", e); }
                }, Tx("UndoRestore"));
            return r;
        }
    }
}
