using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // set_pawn_options: hostility response, medical care, self-tend and native bed ownership per pawn, and group care
    // (the game's "default medicine" dialog). Undoable. Without any change it reports the current settings.
    [RimlingToolProvider]
    public static class PawnOptionsTools
    {
        static readonly string[] Cares = { "none", "no_meds", "herbal_or_worse", "industrial_or_worse", "best" };
        static readonly string[] Groups = { "colonists", "prisoners", "slaves", "animals", "friendly", "neutral", "hostile", "no_faction", "wildlife", "entities", "ghouls" };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "set_pawn_options",
                Category = Category,
                Description = "Per-pawn options from the colonist bar/health tab: hostility (attack/flee/ignore when enemies come near), medical_care " +
                              "(best medicine allowed when tended: none = no care at all, no_meds, herbal_or_worse, industrial_or_worse, best), self_tend " +
                              "(colonist may tend own wounds, needs Doctor work). default_care sets the group defaults of the Medicine dialog (only for pawns " +
                              "arriving later; existing pawns keep theirs). pawns: ids/names, \"all\" (colonists), \"animals\", \"prisoners\". Without any " +
                              "option it only reports current settings. Tips: fighters usually attack, non-violent or weak pawns flee; herbal is plenty for " +
                              "animals; best medicine for colonists with serious wounds or infections; industrial for prisoners you want to recruit. " +
                              "bed assigns ONE colonist to an existing non-medical colony bed by id (or \"none\" to unassign); native eligibility, ideology " +
                              "and free sleeping-slot checks apply, and an occupied bed is never silently stolen. " +
                              "ideo_role (Ideology): give ONE colonist (pawns) an ideoligion role like the Ideoligion tab (e.g. moralist, leader, a specialist " +
                              "role), or \"none\" to remove their role; unfilled key roles cost mood, pick a colonist whose skills fit the role.",
                ParametersSchema = Schema.Object()
                    .Prop("pawns", Schema.Array(Schema.Ref("Pawn, \"all\", \"animals\" or \"prisoners\""), "Who to change.", 80))
                    .Prop("hostility", Schema.Enum("Response to nearby enemies.", "attack", "flee", "ignore"))
                    .Prop("medical_care", Schema.Enum("Best medicine allowed.", Cares))
                    .Prop("self_tend", Schema.Boolean("Allow self-tending (colonists only)."))
                    .Prop("bed", Schema.Ref("Existing colony bed id, or \"none\" to unassign; exactly one pawn"))
                    .Prop("default_care", Schema.Array(Schema.Object()
                        .Prop("group", Schema.Enum("Pawn group.", Groups), true)
                        .Prop("care", Schema.Enum("Default medicine.", Cares), true)
                        .Build(), "Group defaults for new pawns.", 11))
                    .Prop("ideo_role", Schema.String("Ideology: role name for ONE colonist, or \"none\"; used alone (other options are ignored)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) =>
                {
                    if (a.Has("ideo_role")) { var e = PlanRole(a, out var pawn, out var role, out _); return PreviewOrProblem(e, () => Label(pawn) + ": " + (role != null ? RoleName(role) : "-")); }
                    var err = Plan(a, out var plan); return PreviewOrProblem(err, () => Describe(plan));
                },
                Execute = (ctx, a) => a.Has("ideo_role") ? AssignRole(a) : Apply(a)
            });
        }

        // ---------- enums ----------
        static bool TryCare(string s, out MedicalCareCategory c)
        {
            c = MedicalCareCategory.Best;
            switch ((s ?? "").Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_'))
            {
                case "none": case "no_care": case "nocare": c = MedicalCareCategory.NoCare; return true;
                case "no_meds": case "nomeds": case "no_medicine": c = MedicalCareCategory.NoMeds; return true;
                case "herbal_or_worse": case "herbal": case "herbalorworse": c = MedicalCareCategory.HerbalOrWorse; return true;
                case "industrial_or_worse": case "normal_or_worse": case "industrial": case "normal": case "normalorworse": c = MedicalCareCategory.NormalOrWorse; return true;
                case "best": case "glitterworld": c = MedicalCareCategory.Best; return true;
            }
            return false;
        }

        static string CareName(MedicalCareCategory c) =>
            c == MedicalCareCategory.NoCare ? "none" : c == MedicalCareCategory.NoMeds ? "no_meds" : c == MedicalCareCategory.HerbalOrWorse ? "herbal_or_worse"
            : c == MedicalCareCategory.NormalOrWorse ? "industrial_or_worse" : "best";

        static string CareLabel(MedicalCareCategory c) { try { return Strip(c.GetLabel()); } catch { return CareName(c); } }

        static bool TryHostility(string s, out HostilityResponseMode m)
        {
            m = HostilityResponseMode.Flee;
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "attack": case "fight": m = HostilityResponseMode.Attack; return true;
                case "flee": case "run": m = HostilityResponseMode.Flee; return true;
                case "ignore": m = HostilityResponseMode.Ignore; return true;
            }
            return false;
        }

        static string HostName(HostilityResponseMode m) => m == HostilityResponseMode.Attack ? "attack" : m == HostilityResponseMode.Flee ? "flee" : "ignore";
        static string HostLabel(HostilityResponseMode m) { try { return Strip(m.GetLabel()); } catch { return HostName(m); } }

        // ---------- group defaults (field names differ per version) ----------
        static bool GroupAccess(string group, out Func<MedicalCareCategory> get, out Action<MedicalCareCategory> set)
        {
            var ps = Find.PlaySettings;
            get = null; set = null;
            switch (group)
            {
#if RW15_OR_NEWER
                case "colonists": get = () => ps.defaultCareForColonist; set = v => ps.defaultCareForColonist = v; break;
                case "prisoners": get = () => ps.defaultCareForPrisoner; set = v => ps.defaultCareForPrisoner = v; break;
                case "slaves": get = () => ps.defaultCareForSlave; set = v => ps.defaultCareForSlave = v; break;
                case "animals": get = () => ps.defaultCareForTamedAnimal; set = v => ps.defaultCareForTamedAnimal = v; break;
                case "friendly": get = () => ps.defaultCareForFriendlyFaction; set = v => ps.defaultCareForFriendlyFaction = v; break;
                case "neutral": get = () => ps.defaultCareForNeutralFaction; set = v => ps.defaultCareForNeutralFaction = v; break;
                case "hostile": get = () => ps.defaultCareForHostileFaction; set = v => ps.defaultCareForHostileFaction = v; break;
                case "no_faction": get = () => ps.defaultCareForNoFaction; set = v => ps.defaultCareForNoFaction = v; break;
                case "wildlife": get = () => ps.defaultCareForWildlife; set = v => ps.defaultCareForWildlife = v; break;
                case "entities": get = () => ps.defaultCareForEntities; set = v => ps.defaultCareForEntities = v; break;
                case "ghouls": get = () => ps.defaultCareForGhouls; set = v => ps.defaultCareForGhouls = v; break;
#else
                case "colonists": get = () => ps.defaultCareForColonyHumanlike; set = v => ps.defaultCareForColonyHumanlike = v; break;
                case "prisoners": get = () => ps.defaultCareForColonyPrisoner; set = v => ps.defaultCareForColonyPrisoner = v; break;
                case "slaves": get = () => ps.defaultCareForColonySlave; set = v => ps.defaultCareForColonySlave = v; break;
                case "animals": get = () => ps.defaultCareForColonyAnimal; set = v => ps.defaultCareForColonyAnimal = v; break;
                case "neutral": get = () => ps.defaultCareForNeutralFaction; set = v => ps.defaultCareForNeutralFaction = v; break;
                case "hostile": get = () => ps.defaultCareForHostileFaction; set = v => ps.defaultCareForHostileFaction = v; break;
                case "wildlife": get = () => ps.defaultCareForNeutralAnimal; set = v => ps.defaultCareForNeutralAnimal = v; break;
#endif
            }
            return get != null;
        }

        // ---------- plan ----------
        sealed class PawnChange { public Pawn pawn; public HostilityResponseMode? host; public MedicalCareCategory? care; public bool? selfTend; public bool bedSet; public Building_Bed bed; }
        sealed class GroupChange { public string group; public MedicalCareCategory care; }

        sealed class OptionsPlan
        {
            public List<Pawn> pawns = new List<Pawn>();
            public HostilityResponseMode? host;
            public MedicalCareCategory? care;
            public bool? selfTend;
            public bool bedSpecified;
            public Building_Bed bed;
            public List<GroupChange> groups = new List<GroupChange>();
            public List<PawnChange> changes = new List<PawnChange>();
            public List<string> skipped = new List<string>();
            public bool reportOnly;
        }

        static bool CanHost(Pawn p) { try { return p.playerSettings != null && p.playerSettings.UsesConfigurableHostilityResponse; } catch { return false; } }
        static bool CanCare(Pawn p) => p.playerSettings != null && p.RaceProps != null && p.RaceProps.IsFlesh && !p.Dead;
        static bool CanSelfTend(Pawn p) => p.playerSettings != null && p.IsColonist && !p.Dead;

        static bool ResolvePawns(Map map, JsonValue arg, List<Pawn> result, out string error)
        {
            error = null;
            var refs = new Refs(map);
            var rest = JsonValue.NewArray();
            foreach (var it in Items(arg))
            {
                var s = it.AsString()?.Trim().ToLowerInvariant();
                if (s == "animals" || s == "all_animals")
                {
                    foreach (var p in map.mapPawns.SpawnedColonyAnimals) if (!result.Contains(p)) result.Add(p);
                    continue;
                }
                if (s == "prisoners" || s == "all_prisoners")
                {
                    foreach (var p in map.mapPawns.PrisonersOfColony) if (!result.Contains(p)) result.Add(p);
                    continue;
                }
                rest.Add(it);
            }
            if (rest.Count > 0 && !refs.TryPawns(rest, result, out error)) return false;
            if (result.Count == 0) { error = "No matching pawns."; return false; }
            return true;
        }

        static ToolResult Plan(JsonValue a, out OptionsPlan plan)
        {
            plan = new OptionsPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            if (a.Has("hostility")) { if (!TryHostility(a.GetString("hostility"), out var h)) return Invalid("hostility must be attack, flee or ignore."); plan.host = h; }
            if (a.Has("medical_care")) { if (!TryCare(a.GetString("medical_care"), out var c)) return Invalid("medical_care must be one of: " + string.Join(", ", Cares) + "."); plan.care = c; }
            if (a.Has("self_tend")) plan.selfTend = a.GetBool("self_tend");
            if (a.Has("bed"))
            {
                plan.bedSpecified = true;
                string q = a["bed"]?.AsString()?.Trim();
                if (!string.Equals(q, "none", StringComparison.OrdinalIgnoreCase) && !string.Equals(q, "unassigned", StringComparison.OrdinalIgnoreCase))
                {
                    var refs = new Refs(map);
                    if (!refs.TryThing(a["bed"], out var thing, out var berr)) return NotFound(berr);
                    plan.bed = thing as Building_Bed;
                    if (plan.bed == null) return Invalid(Refs.Describe(thing) + " is not a bed.");
                }
            }
            foreach (var g in Items(a["default_care"]))
            {
                string group = g.GetString("group")?.Trim().ToLowerInvariant();
                if (!TryCare(g.GetString("care"), out var c)) return Invalid("default_care: care must be one of: " + string.Join(", ", Cares) + ".");
                if (Array.IndexOf(Groups, group) < 0) return Invalid("default_care: group must be one of: " + string.Join(", ", Groups) + ".");
                if (!GroupAccess(group, out _, out _)) return ToolResult.Fail("unavailable", "The default care group '" + group + "' does not exist in this RimWorld version.");
                plan.groups.RemoveAll(x => x.group == group);
                plan.groups.Add(new GroupChange { group = group, care = c });
            }
            bool perPawn = plan.host.HasValue || plan.care.HasValue || plan.selfTend.HasValue || plan.bedSpecified;
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (!perPawn && plan.groups.Count == 0) plan.reportOnly = true;
            if (Items(pawnArg).Count == 0)
            {
                if (perPawn) return Invalid("pawns is required for hostility, medical_care or self_tend.");
                if (plan.reportOnly) plan.pawns.AddRange(map.mapPawns.FreeColonists);
                return null;
            }
            if (!ResolvePawns(map, pawnArg, plan.pawns, out var perr)) return NotFound(perr);
            if (plan.bedSpecified && plan.pawns.Count != 1) return Invalid("bed needs exactly one pawn so ownership is unambiguous.");
            if (plan.reportOnly) return null;
            foreach (var p in plan.pawns)
            {
                var ch = new PawnChange { pawn = p };
                if (plan.host.HasValue)
                {
                    if (!CanHost(p)) plan.skipped.Add(Label(p) + ": no hostility setting");
                    else if (plan.host == HostilityResponseMode.Attack && p.WorkTagIsDisabled(WorkTags.Violent)) plan.skipped.Add(Label(p) + ": incapable of violence, can't attack");
                    else if (p.playerSettings.hostilityResponse != plan.host.Value) ch.host = plan.host;
                }
                if (plan.care.HasValue)
                {
                    if (!CanCare(p)) plan.skipped.Add(Label(p) + ": no medical care setting");
                    else if (p.playerSettings.medCare != plan.care.Value) ch.care = plan.care;
                }
                if (plan.selfTend.HasValue)
                {
                    if (!CanSelfTend(p)) plan.skipped.Add(Label(p) + ": only colonists can self-tend");
                    else if (plan.selfTend.Value && p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)) plan.skipped.Add(Label(p) + ": incapable of Doctor work, can't self-tend");
                    else if (p.playerSettings.selfTend != plan.selfTend.Value) ch.selfTend = plan.selfTend;
                }
                if (plan.bedSpecified)
                {
                    ch.bedSet = true;
                    ch.bed = plan.bed;
                    var current = p.ownership?.OwnedBed;
                    if (current == plan.bed) ch.bedSet = false;
                    else if (plan.bed == null)
                    {
                        if (current == null) ch.bedSet = false;
                    }
                    else
                    {
                        var bed = plan.bed;
                        var comp = bed.CompAssignableToPawn;
                        if (!p.IsColonist || p.Faction != Faction.OfPlayer || p.ownership == null) return Invalid(Label(p) + " cannot own a colony bed.");
                        if (!bed.Spawned || bed.Map != map || bed.Faction != Faction.OfPlayer) return Invalid(Label(bed) + " is not an installed colony bed on this map.");
                        if (!bed.def.building.bed_humanlike || bed.ForPrisoners || bed.Medical) return Invalid(Label(bed) + " is not an assignable non-medical colonist bed.");
                        if (comp == null) return Invalid(Label(bed) + " has no native owner assignment component.");
                        var report = comp.CanAssignTo(p);
                        if (!report.Accepted) return Invalid(Label(p) + " cannot use " + Label(bed) + (string.IsNullOrEmpty(report.Reason) ? "." : ": " + Strip(report.Reason) + "."));
                        if (comp.IdeoligionForbids(p)) return Invalid(Label(p) + "'s ideoligion forbids sharing " + Label(bed) + " with its current owners.");
                        if (!RestUtility.CanUseBedEver(p, bed.def)) return Invalid(Label(p) + " cannot use this bed type.");
                        if (!bed.OwnersForReading.Contains(p) && bed.OwnersForReading.Count >= bed.SleepingSlotsCount)
                            return Invalid(Label(bed) + " has no free sleeping slot (owners: " + string.Join(", ", bed.OwnersForReading.Select(x => Label(x))) + "). Choose another bed; no owner was displaced.");
                    }
                }
                if (ch.host.HasValue || ch.care.HasValue || ch.selfTend.HasValue || ch.bedSet) plan.changes.Add(ch);
            }
            if (plan.changes.Count == 0 && plan.groups.Count == 0 && plan.skipped.Count > 0)
                return Invalid("Nothing to change: " + string.Join("; ", plan.skipped) + ".");
            return null;
        }

        static string Describe(OptionsPlan plan)
        {
            if (plan.reportOnly) return Tx("PreviewPawnOptionsReport");
            var parts = new List<string>();
            var who = JoinLimited(plan.changes.Select(c => Label(c.pawn)).ToList(), 5);
            if (plan.host.HasValue && plan.changes.Any(c => c.host.HasValue)) parts.Add(Tx("PreviewHostility", who, HostLabel(plan.host.Value)));
            if (plan.care.HasValue && plan.changes.Any(c => c.care.HasValue)) parts.Add(Tx("PreviewMedCare", who, CareLabel(plan.care.Value)));
            if (plan.selfTend.HasValue && plan.changes.Any(c => c.selfTend.HasValue)) parts.Add(Tx(plan.selfTend.Value ? "PreviewSelfTendOn" : "PreviewSelfTendOff", who));
            if (plan.bedSpecified && plan.changes.Any(c => c.bedSet))
            {
                var ch = plan.changes.First(c => c.bedSet);
                parts.Add((ch.bed != null ? "Rimling.Auto3.BedPreview" : "Rimling.Auto3.BedUnassignPreview").Translate(Label(ch.pawn), ch.bed != null ? Label(ch.bed) : "").Resolve());
            }
            foreach (var g in plan.groups) parts.Add(Tx("PreviewDefaultCare", Tx("CareGroup_" + g.group), CareLabel(g.care)));
            return parts.Count == 0 ? Tx("PreviewNothingToChange") : string.Join("; ", parts);
        }

        static ToolResult Report(OptionsPlan plan)
        {
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var p in plan.pawns)
            {
                if (p.playerSettings == null) continue;
                var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p));
                if (CanHost(p)) o.Set("hostility", HostName(p.playerSettings.hostilityResponse));
                if (CanCare(p)) o.Set("medical_care", CareName(p.playerSettings.medCare));
                if (CanSelfTend(p)) o.Set("self_tend", p.playerSettings.selfTend);
                var bed = p.ownership?.OwnedBed;
                if (bed != null) o.Set("bed", bed.thingIDNumber).Set("bedName", Label(bed));
                if (!AddWithBudget(arr, o, ref used, DataBudget - 800)) break;
            }
            var defs = JsonValue.NewObject();
            foreach (var g in Groups) if (GroupAccess(g, out var get, out _)) defs.Set(g, CareName(get()));
            var data = JsonValue.NewObject();
            data["pawns"] = arr;
            data["default_care"] = defs;
            return ToolResult.Success("Current options of " + arr.Count + " pawn(s) and the default care per group. Nothing changed.", data);
        }

        static ToolResult Apply(JsonValue a)
        {
            var err = Plan(a, out var plan);
            if (err != null) return err;
            if (plan.reportOnly) return Report(plan);
            var r = ToolResult.Success("");
            var oldPawn = new List<(Pawn p, PawnChange ch, HostilityResponseMode h, MedicalCareCategory c, bool st, Building_Bed bed)>();
            var lines = new List<string>();
            foreach (var ch in plan.changes)
            {
                var ps = ch.pawn.playerSettings;
                var oldBed = ch.pawn.ownership?.OwnedBed;
                oldPawn.Add((ch.pawn, ch, ps.hostilityResponse, ps.medCare, ps.selfTend, oldBed));
                if (ch.bedSet)
                {
                    if (ch.bed == null) oldBed?.CompAssignableToPawn?.TryUnassignPawn(ch.pawn);
                    else ch.bed.CompAssignableToPawn.TryAssignPawn(ch.pawn);
                    if (ch.pawn.ownership?.OwnedBed != ch.bed)
                    {
                        if (oldBed != null) oldBed.CompAssignableToPawn?.TryAssignPawn(ch.pawn);
                        return ToolResult.Fail("failed", "The native bed assignment was refused; previous ownership was restored.");
                    }
                    r.WithChange((ch.bed != null ? "Rimling.Auto3.BedChanged" : "Rimling.Auto3.BedUnassigned").Translate(Label(ch.pawn), ch.bed != null ? Label(ch.bed) : "").Resolve());
                }
                if (ch.host.HasValue) { r.WithChange(Tx("ChangeHostility", Label(ch.pawn), HostLabel(ps.hostilityResponse), HostLabel(ch.host.Value))); ps.hostilityResponse = ch.host.Value; }
                if (ch.care.HasValue) { r.WithChange(Tx("ChangeMedCare", Label(ch.pawn), CareLabel(ps.medCare), CareLabel(ch.care.Value))); ps.medCare = ch.care.Value; }
                if (ch.selfTend.HasValue)
                {
                    r.WithChange(Tx(ch.selfTend.Value ? "ChangeSelfTendOn" : "ChangeSelfTendOff", Label(ch.pawn)));
                    ps.selfTend = ch.selfTend.Value;
                    if (ch.selfTend.Value && ch.pawn.workSettings != null && ch.pawn.workSettings.EverWork && ch.pawn.workSettings.GetPriority(WorkTypeDefOf.Doctor) == 0)
                        lines.Add(Label(ch.pawn) + " has Doctor work off, so self-tend only happens once it is enabled");
                }
            }
            var oldGroups = new List<(string g, MedicalCareCategory c)>();
            foreach (var g in plan.groups)
            {
                if (!GroupAccess(g.group, out var get, out var set)) continue;
                var prev = get();
                if (prev == g.care) continue;
                oldGroups.Add((g.group, prev));
                set(g.care);
                r.WithChange(Tx("ChangeDefaultCare", Tx("CareGroup_" + g.group), CareLabel(prev), CareLabel(g.care)));
            }
            var text = new List<string>();
            if (oldPawn.Count > 0) text.Add("Changed options for " + string.Join(", ", oldPawn.Select(x => Label(x.p))) + ".");
            if (oldGroups.Count > 0) text.Add("Default care changed for " + string.Join(", ", oldGroups.Select(x => x.g)) + " (applies to pawns arriving later).");
            if (text.Count == 0) text.Add("Everything was already set that way; nothing changed.");
            if (plan.skipped.Count > 0) text.Add("Skipped: " + string.Join("; ", plan.skipped) + ".");
            if (lines.Count > 0) text.Add("Note: " + string.Join("; ", lines) + ".");
            r.Text = string.Join(" ", text);
            if (oldPawn.Count > 0 || oldGroups.Count > 0)
                r.WithUndo(() =>
                {
                    foreach (var (p, ch, h, c, st, bed) in oldPawn)
                    {
                        if (p == null || p.Destroyed || p.playerSettings == null) continue;
                        if (ch.host.HasValue) p.playerSettings.hostilityResponse = h;
                        if (ch.care.HasValue) p.playerSettings.medCare = c;
                        if (ch.selfTend.HasValue) p.playerSettings.selfTend = st;
                        if (ch.bedSet && p.ownership != null)
                        {
                            p.ownership.OwnedBed?.CompAssignableToPawn?.TryUnassignPawn(p);
                            if (bed != null && !bed.Destroyed) bed.CompAssignableToPawn?.TryAssignPawn(p);
                        }
                    }
                    foreach (var (g, c) in oldGroups)
                        if (GroupAccess(g, out _, out var set)) set(c);
                }, Tx("UndoRestore"));
            return r;
        }
    
        // ---------- ideoligion roles ----------
        static string RoleName(Precept_Role r) { string n = r?.LabelCap; return n ?? "?"; }
        static ToolResult PlanRole(JsonValue a, out Pawn pawn, out Precept_Role role, out Precept_Role current)
        {
            pawn = null; role = null; current = null;
            if (!ModsConfig.IdeologyActive) return ToolResult.Fail("unavailable", "Ideology is not active.");
            if (!RequireMap(out var map, out var fail)) return fail;
            var names = a.GetStringList("pawns");
            if (names == null || names.Count != 1) return Invalid("ideo_role needs exactly one colonist in pawns.");
            string q = names[0].Trim();
            pawn = map.mapPawns.FreeColonists.FirstOrDefault(p => p.ThingID == q || string.Equals(p.LabelShort, q, StringComparison.OrdinalIgnoreCase)
                || (p.Name != null && string.Equals(p.Name.ToStringFull, q, StringComparison.OrdinalIgnoreCase)));
            if (pawn == null) return Invalid("No colonist called '" + q + "' on this map.");
            var ideo = pawn.Ideo;
            if (ideo == null) return Invalid(Label(pawn) + " has no ideoligion.");
            var p0 = pawn;
            var roles = ideo.PreceptsListForReading.OfType<Precept_Role>().ToList();
            current = roles.FirstOrDefault(r => r.IsAssigned(p0));
            string want = (a.GetString("ideo_role") ?? "").Trim();
            if (want.Equals("none", StringComparison.OrdinalIgnoreCase)) { if (current == null) return Invalid(Label(pawn) + " has no role."); return null; }
            role = roles.FirstOrDefault(r => string.Equals(RoleName(r), want, StringComparison.OrdinalIgnoreCase) || string.Equals(r.def.defName, want, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.def.label, want, StringComparison.OrdinalIgnoreCase));
            if (role == null) return Invalid("Unknown role '" + want + "'. Roles of " + ideo.name + ": " + string.Join(", ", roles.Select(r => RoleName(r) + (r.ChosenPawnSingle() != null ? " (" + Label(r.ChosenPawnSingle()) + ")" : " (free)"))) + ".");
            if (!role.RequirementsMet(pawn)) return Invalid(Label(pawn) + " does not meet the requirements of " + RoleName(role) + ".");
            if (role == current) return Invalid(Label(pawn) + " already has that role.");
            return null;
        }

        static ToolResult AssignRole(JsonValue a)
        {
            var err = PlanRole(a, out var pawn, out var role, out var current);
            if (err != null) return err;
            Pawn previousHolder = role?.ChosenPawnSingle();
            if (current != null) current.Unassign(pawn, true);
            if (role != null)
            {
                if (previousHolder != null && previousHolder != pawn) role.Unassign(previousHolder, true);
                role.Assign(pawn, true);
            }
            var r = ToolResult.Success(role != null
                ? Label(pawn) + " is now " + RoleName(role) + (previousHolder != null && previousHolder != pawn ? " (replacing " + Label(previousHolder) + ")" : "") + "."
                : Label(pawn) + " no longer has the role " + RoleName(current) + ".");
            r.WithChange(Tx("ChangeIdeoRole", Label(pawn), current != null ? RoleName(current) : "-", role != null ? RoleName(role) : "-"));
            var cur = current; var rl = role; var prev = previousHolder; var pw = pawn;
            r.WithUndo(() =>
            {
                if (pw == null || pw.Destroyed) return;
                if (rl != null && rl.IsAssigned(pw)) rl.Unassign(pw, false);
                if (cur != null && !cur.IsAssigned(pw)) cur.Assign(pw, false);
                if (rl != null && prev != null && prev != pw && !prev.Destroyed) rl.Assign(prev, false);
            }, Tx("UndoRestore"));
            return r;
        }
    }
}
